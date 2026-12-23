namespace LogReader.App.Services;

using System.IO;
using LogReader.App.Helpers;
using LogReader.App.ViewModels;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal sealed partial class LogViewportService
{
    internal const int ByteScrollMaximum = 1_000_000;
    private ByteLogWindow? _byteWindow;
    private ByteFilterMap? _appliedByteMap;
    private long _byteDisplayRank;

    internal ByteLogWindow? ByteWindow => _byteWindow;
    internal ByteFilterMap? AppliedByteMap => _appliedByteMap;
    internal long ByteDisplayRank => _byteDisplayRank;

    internal long ByteViewportOffset => _byteWindow?.Rows.FirstOrDefault()?.Bounds.Start ??
        _byteWindow?.Fragment?.Start ?? _owner.ActiveSession.ReadableSnapshot?.PreambleLength ?? 0;

    internal bool AdvanceStableByteWindow(ByteSnapshotAdvance update)
    {
        if (_byteWindow is not { } window)
            return false;
        if (window.Snapshot == update.Current)
            return true;
        if (update.IsGenerationReset)
        {
            ResetByteViewport();
            return false;
        }
        if (window.Snapshot != update.Previous || window.Rows.LastOrDefault()?.Bounds.NextStart >= update.Previous.DecodableEnd ||
            window.Fragment is { ContinuesAfter: false } || window.Fragment?.End >= update.Previous.DecodableEnd ||
            window.Rows.Count == 0 && window.Fragment == null)
            return false;

        _byteWindow = window with { Snapshot = update.Current };
        SetByteScrollPosition(_byteWindow);
        return true;
    }

    internal void ResetByteViewport()
    {
        DeferViewportUpdates();
        _byteWindow = null;
        _appliedByteMap = null;
        _byteDisplayRank = 0;
        _owner.ApplyVisibleLines(Array.Empty<LogLineViewModel>());
    }

    internal Task<bool> RefreshByteViewportAsync(RecentByteAnchor? anchor = null, CancellationToken ct = default,
        long? manualOffset = null, bool tailUpdate = false, long? displayRank = null)
    {
        var refresh = new ByteRefresh(anchor, manualOffset, tailUpdate);
        return NavigateBytesAsync((request, token) => ReadByteRefreshAsync(request, refresh, token), ct,
            (map, current) => _owner.AutoScrollEnabled ? LastDisplayRank(map) : displayRank ?? current, refresh: refresh);
    }

    private static async Task<ByteLogWindow> ReadByteRefreshAsync(ByteNavigationRequest request, ByteRefresh refresh, CancellationToken ct)
    {
        var (session, snapshot, prior, count) = (request.Session, request.Snapshot, request.Previous, request.RowCount);
        if (request.RefreshFollow == true)
            return await session.ReadByteWindowAsync(new(ByteWindowDirection.End, 0, count), ct).ConfigureAwait(false);

        if (refresh.Anchor is { } saved && saved.Generation == snapshot.Generation && saved.Encoding == snapshot.Encoding &&
            saved.Row.Bounds.NextStart <= snapshot.DecodableEnd)
        {
            var restored = await session.ReadByteWindowAsync(new(ByteWindowDirection.Forward, saved.Row.Bounds.Start, count), ct)
                .ConfigureAwait(false);
            if (restored.Rows.FirstOrDefault() is { } first && first.Bounds == saved.Row.Bounds &&
                string.Equals(first.Text, saved.Row.Text, StringComparison.Ordinal))
                return restored;
        }

        var start = refresh.ManualOffset ?? prior?.Rows.FirstOrDefault()?.Bounds.Start ?? prior?.Fragment?.Start ?? snapshot.PreambleLength;
        return await session.ReadByteWindowAsync(new(ByteWindowDirection.Forward, start, count), ct).ConfigureAwait(false);
    }

    internal Task<bool> JumpToByteBoundaryAsync(bool end, CancellationToken ct = default,
        LogTabViewModel.AutomaticViewportGuard? automaticGuard = null)
        => NavigateBytesAsync((request, token) => request.Session.ReadByteWindowAsync(new(
            end ? ByteWindowDirection.End : ByteWindowDirection.Forward, 0, request.RowCount), token), ct,
            filteredRank: (map, _) => end ? LastDisplayRank(map) : 0, automaticGuard: automaticGuard);

    internal Task<bool> SeekByteFractionAsync(int position, CancellationToken ct = default)
        => NavigateBytesAsync(async (request, token) =>
        {
            var (session, snapshot, count) = (request.Session, request.Snapshot, request.RowCount);
            var clamped = Math.Clamp(position, 0, ByteScrollMaximum);
            var span = snapshot.DecodableEnd - snapshot.PreambleLength;
            var offset = checked(snapshot.PreambleLength +
                (long)Math.Floor((decimal)span * clamped / ByteScrollMaximum));
            var window = await session.ReadByteWindowAsync(new(ByteWindowDirection.Forward, offset, count), token);
            if (window.Fragment == null && window.Rows.Count < count &&
                window.Rows.LastOrDefault()?.Bounds.NextStart == snapshot.DecodableEnd &&
                window.Rows[0].Bounds.Start != snapshot.PreambleLength)
                return await session.ReadByteWindowAsync(new(ByteWindowDirection.End, 0, count), token);
            return window;
        }, ct, filteredRank: (map, _) => (long)((decimal)LastDisplayRank(map) * Math.Clamp(position, 0, ByteScrollMaximum) / ByteScrollMaximum));

    internal Task<bool> NavigateToByteLineAsync(int lineNumber, CancellationToken ct = default)
        => lineNumber <= 0 ? Task.FromResult(false) : NavigateBytesAsync((request, token) =>
            request.Session.ReadByteWindowAtLineAsync(lineNumber, request.RowCount, token), ct,
            filteredRank: (map, _) => map.FindRank(lineNumber));

    internal Task<bool> NavigateToByteSearchHitAsync(SearchHit hit, FileGenerationToken generation, int searchContentVersion,
        Action<ByteLineBounds> select)
    {
        if (hit.SourceBounds is not { } bounds)
            throw new IOException("The search result no longer belongs to the current file.");

        return NavigateBytesAsync((request, token) =>
            request.Session.ReadByteWindowAsync(new(ByteWindowDirection.Forward, bounds.Start, request.RowCount), token),
            default, filteredRank: (map, _) => map.FindRank(hit.LineNumber),
            search: new(hit, generation, searchContentVersion, select));
    }

    private static async Task<(ByteLogWindow Window, ByteLineBounds Bounds)> ResolveSearchHitAsync(
        ByteNavigationRequest request, ByteLogWindow window, ByteSearchDestination destination, CancellationToken ct)
    {
        var session = request.Session;
        var hit = destination.Hit;
        if (window.Snapshot.Generation != destination.Generation || session.SearchContentVersion != destination.ContentVersion ||
            hit.SourceBounds is not { } captured)
            throw new IOException("The search result no longer belongs to the current file.");

        if (window.Rows.FirstOrDefault() is { } leading && leading.Bounds.PreservesContentExtent(captured) &&
            MatchesSearchHit(leading.Text, hit))
        {
            if (request.FilterMap == null && hit.LineNumber > 0)
                window = window with { Rows = window.Rows.Select((row, i) => row with { PhysicalLineNumber = checked(hit.LineNumber + i) }).ToArray() };
            return (window, leading.Bounds);
        }

        if (window.Fragment is { ContinuesBefore: false } fragment && fragment.PreviousOffset == captured.Start &&
            captured.ContainsFragment(fragment) && window.Rows.Count == 0)
        {
            return await session.ReadByteSourceAsync(async (source, token) =>
            {
                if (source.Snapshot != window.Snapshot)
                    throw new IOException("The search result no longer belongs to the current file.");
                var (bounds, text) = await ByteLogContentReader.ReadCapturedSearchLineAsync(source, captured,
                    hit.FullLineLength ?? hit.LineText.Length, token).ConfigureAwait(false);
                if (!MatchesSearchHit(text, hit) || request.FilterMap is { } map && bounds.NextStart > map.EvaluatedEnd)
                    throw new IOException("The search result no longer matches the original log row.");

                var start = hit.OriginalMatchStart ?? hit.MatchStart;
                var length = hit.OriginalMatchLength ?? hit.MatchLength;
                if (start >= 0 && length >= 0 && (long)start + length <= fragment.Text.Length)
                    return (window, bounds);
                var positioned = await ByteLogContentReader.CreateSearchFragmentAsync(source, bounds, text, start, length, token)
                    .ConfigureAwait(false);
                return (window with { Fragment = positioned }, bounds);
            }, ct).ConfigureAwait(false);
        }

        throw new IOException("The search result no longer matches the original log row.");
    }

    internal Task<bool> StepByteRowsAsync(int delta, CancellationToken ct = default)
    {
        if (delta == 0)
            return Task.FromResult(false);

        return NavigateBytesAsync(async (request, token) =>
        {
            var (session, prior, count) = (request.Session, request.Previous, request.RowCount);
            var first = prior?.Rows.FirstOrDefault();
            var last = prior?.Rows.LastOrDefault();
            if (prior?.Fragment is { } fragment &&
                (first == null || last == null || (delta < 0 ? fragment.Start < first.Bounds.Start : fragment.Start > last.Bounds.Start)))
            {
                if (delta < 0)
                    return fragment.PreviousOffset <= prior.Snapshot.PreambleLength ? prior :
                        await session.ReadByteWindowAsync(new(ByteWindowDirection.Backward, fragment.PreviousOffset, count), token)
                            .ConfigureAwait(false);
                if (fragment.NextOffset >= prior.Snapshot.DecodableEnd)
                    return prior;
                return await session.ContinueByteWindowAsync(fragment, count, token).ConfigureAwait(false);
            }

            if (prior == null || first == null || last == null)
                return await session.ReadByteWindowAsync(new(delta < 0 ? ByteWindowDirection.Backward : ByteWindowDirection.Forward,
                    request.PreviousOffset, count), token).ConfigureAwait(false);

            if (delta > 0 && last.Bounds.NextStart == prior.Snapshot.DecodableEnd ||
                delta < 0 && first.Bounds.Start == prior.Snapshot.PreambleLength)
                return prior;

            // Reuse the overlap. Only the rows crossing into the viewport need a source read.
            var step = (int)Math.Min(Math.Abs((long)delta), count);
            var edgeRequest = delta < 0
                ? new ByteWindowRequest(ByteWindowDirection.Backward, first.Bounds.Start, step)
                : new ByteWindowRequest(ByteWindowDirection.Forward, last.Bounds.NextStart, step);
            var edge = await session.ReadByteWindowAsync(edgeRequest, token).ConfigureAwait(false);
            if (edge.Fragment != null || edge.Snapshot != prior.Snapshot)
                return edge;

            var combined = delta < 0
                ? edge.Rows.Concat(prior.Rows).Take(count).ToArray()
                : prior.Rows.Concat(edge.Rows).TakeLast(count).ToArray();
            RetainOrdinals(combined);
            return edge with { Rows = combined };
        }, ct, filteredRank: (map, rank) =>
        {
            if (delta < 0)
                return ByteFilteredWindowReader.FindPrecedingRank(map, rank, -(long)delta);

            // After an exact jump the first row can be closer to EOF than the normal Bottom window.
            // Leave that window in place until the user moves back.
            var covered = _byteWindow is { } window && window.Snapshot == _owner.ActiveSession.ReadableSnapshot &&
                ReferenceEquals(map, _appliedByteMap)
                ? window.Rows.Count + (window.Fragment == null ? 0 : 1)
                : 0;
            if (rank + covered >= map.VisibleRows)
                return null;
            var step = covered > 0 && covered < ViewportLineCount ? Math.Min(delta, covered) : delta;
            return Math.Min(checked(rank + (long)step), LastDisplayRank(map));
        }, reuseFilteredCoverage: true);
    }

    private async Task<bool> NavigateBytesAsync(Func<ByteNavigationRequest, CancellationToken, Task<ByteLogWindow>> readUnfiltered,
        CancellationToken ct, Func<ByteFilterMap, long, long?> filteredRank, ByteSearchDestination? search = null,
        ByteRefresh? refresh = null, LogTabViewModel.AutomaticViewportGuard? automaticGuard = null,
        bool reuseFilteredCoverage = false)
    {
        var request = await _owner.InvokeOnUiAsync(() =>
        {
            var session = _owner.ActiveSession;
            if (ct.IsCancellationRequested || !_owner.CanReadByteViewport || session.ReadableSnapshot is not { } snapshot ||
                !_owner.IsAutomaticViewportGuardValid(automaticGuard))
                return default(ByteNavigationRequest?);

            if (search is { } destination && (session.CurrentGenerationToken != destination.Generation ||
                session.SearchContentVersion != destination.ContentVersion))
                throw new IOException("The search result no longer belongs to the current file.");

            var map = _owner.ActiveByteFilterMap;
            var sameMap = ReferenceEquals(map, _appliedByteMap);
            var rank = map == null ? 0 : filteredRank(map, sameMap ? _byteDisplayRank : 0);
            if (map != null && !rank.HasValue)
                return null;

            var follow = _owner.AutoScrollEnabled;
            var savedRow = map != null && !follow && refresh?.Anchor is { } saved &&
                saved.Generation == snapshot.Generation && saved.Encoding == snapshot.Encoding &&
                saved.Row.Bounds.Start >= snapshot.PreambleLength && saved.Row.Bounds.NextStart <= map.EvaluatedEnd &&
                saved.Row.PhysicalLineNumber.HasValue ? saved.Row : null;
            var savedRank = savedRow?.PhysicalLineNumber is { } ordinal ? map!.FindRank(ordinal) : null;
            var previous = _byteWindow?.Snapshot == snapshot && sameMap ? _byteWindow : null;
            return new ByteNavigationRequest(session, snapshot, previous, BeginNavigation(), BeginViewportRequest(),
                automaticGuard ?? (refresh != null ? _owner.CaptureAutomaticViewportGuard() : null), map,
                map == null ? 0 : Math.Clamp(rank!.Value, 0, Math.Max(0, map.VisibleRows - 1)),
                savedRank, savedRow, ViewportLineCount, _byteDisplayRank, ByteViewportOffset, reuseFilteredCoverage,
                IsExplicit: refresh == null && automaticGuard == null, RefreshFollow: refresh == null ? null : follow);
        }).ConfigureAwait(false);
        if (request == null)
            return false;

        var current = request.Value;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, current.Cancellation.Token);
        try
        {
            ByteLogWindow window;
            var displayRank = current.DisplayRank;
            if (refresh is { Anchor: null, ManualOffset: null } && current.RefreshFollow == false &&
                current.Previous is { Rows.Count: 0, Fragment: not null } fragmentWindow && displayRank == current.PreviousRank)
            {
                // A single oversized row already fills its byte window at any viewport height.
                // Keep its exact visible interval, including a match spanning two pages.
                window = await current.Session.ReadByteSourceAsync(async (source, token) =>
                {
                    if (source.Snapshot != fragmentWindow.Snapshot)
                        throw new IOException("The displayed fragment belongs to an earlier file snapshot.");
                    await source.ValidateAsync(token).ConfigureAwait(false);
                    return fragmentWindow with { ManagedBytesRead = 0 };
                }, linked.Token).ConfigureAwait(false);
            }
            else if (current.FilterMap is { } map)
                (window, displayRank) = await ReadFilteredNavigationAsync(current, map, linked.Token).ConfigureAwait(false);
            else
                window = await readUnfiltered(current, linked.Token).ConfigureAwait(false);
            ByteLineBounds verified = default;
            if (search is { } destination)
                (window, verified) = await ResolveSearchHitAsync(current, window, destination, linked.Token).ConfigureAwait(false);
            var rows = CreateByteDisplayRows(window, current.FilterMap == null ? null : displayRank);
            return await _owner.InvokeOnUiAsync(() =>
            {
                if (!PublishByteNavigation(current, window, displayRank, rows, linked.Token))
                    return false;
                if (!linked.IsCancellationRequested && IsCurrentViewportRequest(current.Version))
                    search?.Select(verified);
                return true;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (refresh?.TailUpdate != true && search == null && ex is (IOException or UnauthorizedAccessException))
        {
            await _owner.InvokeOnUiAsync(() =>
            {
                if (IsCurrentViewportRequest(current.Version) && ReferenceEquals(_owner.ActiveSession, current.Session))
                    _owner.StatusText = ex.Message;
            }).ConfigureAwait(false);
            return false;
        }
        finally
        {
            CompleteNavigation(current.Cancellation);
        }
    }

    private static async Task<(ByteLogWindow Window, long Rank)> ReadFilteredNavigationAsync(ByteNavigationRequest request,
        ByteFilterMap map, CancellationToken ct)
    {
        var rank = request.SavedRank ?? request.DisplayRank;
        var window = await request.Session.ReadFilteredByteWindowAsync(map, rank, request.RowCount, ct,
            request.ReuseFilteredCoverage ? request.Previous : null, request.PreviousRank, request.ReuseFilteredCoverage).ConfigureAwait(false);
        if (rank != request.DisplayRank && window.Rows.FirstOrDefault() != request.SavedRow)
        {
            rank = request.DisplayRank;
            window = await request.Session.ReadFilteredByteWindowAsync(map, rank, request.RowCount, ct).ConfigureAwait(false);
        }
        return (window, rank);
    }

    private List<LogLineViewModel> CreateByteDisplayRows(ByteLogWindow window, long? displayRank)
    {
        var rows = window.Rows.Select((row, index) => ToByteRow(row, displayRank + index)).ToList();
        if (window.Fragment is not { } fragment)
            return rows;
        var continuation = new LogLineViewModel
        {
            Text = (fragment.ContinuesBefore ? "… " : string.Empty) + fragment.Text +
                (fragment.ContinuesAfter ? " …" : string.Empty),
            SourceFragment = fragment,
            FilteredRank = displayRank + rows.Count
        };
        if (window.Rows.FirstOrDefault()?.Bounds.Start > fragment.Start)
            rows.Insert(0, continuation);
        else
            rows.Add(continuation);
        return rows;
    }

    private bool PublishByteNavigation(ByteNavigationRequest request, ByteLogWindow window, long rank,
        List<LogLineViewModel> rows, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !_owner.CanReadByteViewport || !IsCurrentViewportRequest(request.Version) ||
            !_owner.IsAutomaticViewportGuardValid(request.FollowGuard) ||
            request.RefreshFollow is { } follow && _owner.AutoScrollEnabled != follow ||
            !ReferenceEquals(_owner.ActiveByteFilterMap, request.FilterMap) ||
            !ReferenceEquals(_owner.ActiveSession, request.Session) || request.Snapshot != window.Snapshot ||
            request.Session.ReadableSnapshot != window.Snapshot)
            return false;

        _byteWindow = window;
        _appliedByteMap = request.FilterMap;
        _byteDisplayRank = rank;
        if (request.IsExplicit)
            _owner.CommitExplicitBytePosition();
        Volatile.Write(ref _appliedViewportLineCount, request.RowCount);
        _owner.ApplyVisibleLines(rows, GetDisplayShift(request.Previous, window));
        SetByteScrollPosition(window);
        _owner.NotifyByteViewportChanged();
        return true;
    }

    internal static bool MatchesSearchHit(string text, SearchHit hit)
        => hit.LineTextTruncated
            ? text.Length == hit.FullLineLength && text.GetHashCode(StringComparison.Ordinal) == hit.FullLineHashCode
            : string.Equals(text, hit.LineText, StringComparison.Ordinal);

    private void SetByteScrollPosition(ByteLogWindow window)
    {
        if (_appliedByteMap is { } map)
        {
            var last = LastDisplayRank(map);
            SetScrollPosition(last == 0 ? 0 : (int)((decimal)Math.Min(_byteDisplayRank, last) * ByteScrollMaximum / last));
            return;
        }
        var span = window.Snapshot.DecodableEnd - window.Snapshot.PreambleLength;
        var position = span > 0 && window.Rows.LastOrDefault()?.Bounds.NextStart == window.Snapshot.DecodableEnd
            ? ByteScrollMaximum : span > 0 ? (int)((decimal)(ByteViewportOffset - window.Snapshot.PreambleLength) * ByteScrollMaximum / span) : 0;
        SetScrollPosition(position);
    }

    private long LastDisplayRank(ByteFilterMap map) => ByteFilteredWindowReader.FindEndRank(map, ViewportLineCount);

    private LogLineViewModel ToByteRow(ByteWindowRow row, long? filteredRank)
    {
        var colors = LineHighlighter.GetHighlightColors(_owner.CurrentSettings.HighlightRules, row.Text);
        return new()
        {
            Text = row.Text,
            PhysicalLineNumber = row.PhysicalLineNumber,
            FilteredRank = filteredRank,
            SourceBounds = row.Bounds,
            HighlightColor = colors?.BackgroundColor,
            TextColor = colors?.TextColor
        };
    }

    private static void RetainOrdinals(ByteWindowRow[] rows)
    {
        var known = Array.FindIndex(rows, row => row.PhysicalLineNumber.HasValue);
        if (known < 0)
            return;

        var first = checked(rows[known].PhysicalLineNumber!.Value - known);
        if (first <= 0)
            return;

        for (var i = 0; i < rows.Length; i++)
            rows[i] = rows[i] with { PhysicalLineNumber = checked(first + i) };
    }

    private static int GetDisplayShift(ByteLogWindow? previous, ByteLogWindow current)
    {
        if (previous == null || previous.Fragment != null || current.Fragment != null ||
            previous.Rows.Count == 0 || current.Rows.Count == 0)
            return 0;

        var start = current.Rows[0].Bounds.Start;
        for (var i = 0; i < previous.Rows.Count; i++)
            if (previous.Rows[i].Bounds.Start == start)
                return i;

        start = previous.Rows[0].Bounds.Start;
        for (var i = 0; i < current.Rows.Count; i++)
            if (current.Rows[i].Bounds.Start == start)
                return -i;
        return 0;
    }

    private sealed record ByteRefresh(RecentByteAnchor? Anchor, long? ManualOffset, bool TailUpdate);

    private sealed record ByteSearchDestination(SearchHit Hit, FileGenerationToken Generation, int ContentVersion,
        Action<ByteLineBounds> Select);

    private readonly record struct ByteNavigationRequest(FileSession Session, ByteLogSnapshot Snapshot,
        ByteLogWindow? Previous, CancellationTokenSource Cancellation, long Version, LogTabViewModel.AutomaticViewportGuard? FollowGuard,
        ByteFilterMap? FilterMap, long DisplayRank, long? SavedRank, ByteWindowRow? SavedRow, int RowCount, long PreviousRank,
        long PreviousOffset, bool ReuseFilteredCoverage, bool IsExplicit, bool? RefreshFollow);
}
