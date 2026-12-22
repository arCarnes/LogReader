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
            DeferViewportUpdates();
            _byteWindow = null;
            _appliedByteMap = null;
            _owner.ApplyVisibleLines(Array.Empty<LogLineViewModel>());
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

    internal Task<bool> RefreshByteViewportAsync(RecentByteAnchor? anchor = null, CancellationToken ct = default,
        long? manualOffset = null, bool tailUpdate = false, long? displayRank = null)
        => NavigateBytesAsync(async (session, prior, token) =>
        {
            if (_owner.AutoScrollEnabled)
                return await session.ReadByteWindowAsync(new(ByteWindowDirection.End, 0, ViewportLineCount), token);

            var snapshot = session.ReadableSnapshot!.Value;
            if (anchor is { } saved && saved.Generation == snapshot.Generation && saved.Encoding == snapshot.Encoding &&
                saved.Row.Bounds.NextStart <= snapshot.DecodableEnd)
            {
                var restored = await session.ReadByteWindowAsync(new(ByteWindowDirection.Forward, saved.Row.Bounds.Start, ViewportLineCount), token);
                if (restored.Rows.FirstOrDefault() is { } first && first.Bounds == saved.Row.Bounds &&
                    string.Equals(first.Text, saved.Row.Text, StringComparison.Ordinal))
                    return restored;
            }

            var start = manualOffset ?? prior?.Rows.FirstOrDefault()?.Bounds.Start ?? prior?.Fragment?.Start ?? snapshot.PreambleLength;
            return await session.ReadByteWindowAsync(new(ByteWindowDirection.Forward, start, ViewportLineCount), token);
        }, ct, tailUpdate, filteredRank: (map, current) => _owner.AutoScrollEnabled ? LastDisplayRank(map) : displayRank ?? current);

    internal Task<bool> JumpToByteBoundaryAsync(bool end, CancellationToken ct = default)
        => NavigateBytesAsync((session, _, token) => session.ReadByteWindowAsync(new(
            end ? ByteWindowDirection.End : ByteWindowDirection.Forward, 0, ViewportLineCount), token), ct,
            filteredRank: (map, _) => end ? LastDisplayRank(map) : 0);

    internal Task<bool> SeekByteFractionAsync(int position, CancellationToken ct = default)
        => NavigateBytesAsync(async (session, _, token) =>
        {
            var snapshot = session.ReadableSnapshot!.Value;
            var clamped = Math.Clamp(position, 0, ByteScrollMaximum);
            var span = snapshot.DecodableEnd - snapshot.PreambleLength;
            var offset = checked(snapshot.PreambleLength +
                (long)Math.Floor((decimal)span * clamped / ByteScrollMaximum));
            var window = await session.ReadByteWindowAsync(new(ByteWindowDirection.Forward, offset, ViewportLineCount), token);
            if (window.Fragment == null && window.Rows.Count < ViewportLineCount &&
                window.Rows.LastOrDefault()?.Bounds.NextStart == snapshot.DecodableEnd &&
                window.Rows[0].Bounds.Start != snapshot.PreambleLength)
                return await session.ReadByteWindowAsync(new(ByteWindowDirection.End, 0, ViewportLineCount), token);
            return window;
        }, ct, filteredRank: (map, _) => (long)((decimal)LastDisplayRank(map) * Math.Clamp(position, 0, ByteScrollMaximum) / ByteScrollMaximum));

    internal Task<bool> NavigateToByteLineAsync(int lineNumber, CancellationToken ct = default)
        => lineNumber <= 0 ? Task.FromResult(false) : NavigateBytesAsync((session, _, token) =>
            session.ReadByteWindowAtLineAsync(lineNumber, ViewportLineCount, token), ct,
            filteredRank: (map, _) => map.FindRank(lineNumber));

    internal Task<bool> NavigateToByteSearchHitAsync(SearchHit hit, FileGenerationToken generation, int searchContentVersion)
        => NavigateBytesAsync(async (session, _, token) =>
        {
            if (hit.SourceBounds is not { } bounds || session.CurrentGenerationToken != generation ||
                session.SearchContentVersion != searchContentVersion)
                throw new IOException("The search result no longer belongs to the current file.");

            var count = ViewportLineCount;
            var window = await session.ReadByteWindowAsync(new(ByteWindowDirection.Forward, bounds.Start, count), token).ConfigureAwait(false);
            var leading = window.Rows.FirstOrDefault();
            if (leading != null && leading.Bounds.Start == bounds.Start && leading.Bounds.ContentEnd == bounds.ContentEnd &&
                MatchesSearchHit(leading.Text, hit))
            {
                if (hit.LineNumber <= 0)
                    return window;
                var rows = window.Rows.Select((row, i) => row with { PhysicalLineNumber = checked(hit.LineNumber + i) }).ToArray();
                return window with { Rows = rows };
            }

            if (window.Fragment is { } fragment && fragment.PreviousOffset == bounds.Start)
            {
                var verified = await session.ReadByteSourceAsync(async (source, ct) =>
                    source.Snapshot == window.Snapshot && MatchesSearchHit(await ByteLogContentReader.ReadExactLineAsync(source, bounds,
                        hit.FullLineLength ?? hit.LineText.Length, ct).ConfigureAwait(false), hit), token).ConfigureAwait(false);
                if (verified)
                    return window;
            }

            throw new IOException("The search result no longer matches the original log row.");
        }, default, propagateIoFailure: true, filteredRank: (map, _) => map.FindRank(hit.LineNumber),
            validateFiltered: window =>
            {
                if (!window.Rows.Any(row => row.Bounds.Start == hit.SourceBounds?.Start && MatchesSearchHit(row.Text, hit)))
                    throw new IOException("The search result no longer matches a filtered row.");
            });

    internal Task<bool> StepByteRowsAsync(int delta, CancellationToken ct = default)
    {
        if (delta == 0)
            return Task.FromResult(false);

        return NavigateBytesAsync(async (session, prior, token) =>
        {
            var first = prior?.Rows.FirstOrDefault();
            var last = prior?.Rows.LastOrDefault();
            if (prior?.Fragment is { } fragment &&
                (first == null || last == null || (delta < 0 ? fragment.Start < first.Bounds.Start : fragment.Start > last.Bounds.Start)))
            {
                if (delta < 0)
                    return fragment.PreviousOffset <= prior.Snapshot.PreambleLength ? prior :
                        await session.ReadByteWindowAsync(new(ByteWindowDirection.Backward, fragment.PreviousOffset, ViewportLineCount), token)
                            .ConfigureAwait(false);
                if (fragment.NextOffset >= prior.Snapshot.DecodableEnd)
                    return prior;
                return await session.ContinueByteWindowAsync(fragment, ViewportLineCount, token).ConfigureAwait(false);
            }

            if (prior == null || first == null || last == null)
                return await session.ReadByteWindowAsync(new(delta < 0 ? ByteWindowDirection.Backward : ByteWindowDirection.Forward,
                    ByteViewportOffset, ViewportLineCount), token).ConfigureAwait(false);

            if (delta > 0 && last.Bounds.NextStart == prior.Snapshot.DecodableEnd ||
                delta < 0 && first.Bounds.Start == prior.Snapshot.PreambleLength)
                return prior;

            // Reuse the overlap. Only the rows crossing into the viewport need a source read.
            var step = (int)Math.Min(Math.Abs((long)delta), ViewportLineCount);
            var edgeRequest = delta < 0
                ? new ByteWindowRequest(ByteWindowDirection.Backward, first.Bounds.Start, step)
                : new ByteWindowRequest(ByteWindowDirection.Forward, last.Bounds.NextStart, step);
            var edge = await session.ReadByteWindowAsync(edgeRequest, token).ConfigureAwait(false);
            if (edge.Fragment != null || edge.Snapshot != prior.Snapshot)
                return edge;

            var combined = delta < 0
                ? edge.Rows.Concat(prior.Rows).Take(ViewportLineCount).ToArray()
                : prior.Rows.Concat(edge.Rows).TakeLast(ViewportLineCount).ToArray();
            RetainOrdinals(combined);
            return edge with { Rows = combined };
        }, ct, filteredRank: (map, rank) => (long)Math.Clamp((decimal)rank + delta, 0, LastDisplayRank(map)));
    }

    private async Task<bool> NavigateBytesAsync(Func<FileSession, ByteLogWindow?, CancellationToken, Task<ByteLogWindow>> read,
        CancellationToken ct, bool tailUpdate = false, bool propagateIoFailure = false,
        Func<ByteFilterMap, long, long?>? filteredRank = null, Action<ByteLogWindow>? validateFiltered = null)
    {
        var request = await _owner.InvokeOnUiAsync(() =>
        {
            var session = _owner.ActiveSession;
            if (!_owner.CanReadByteViewport || session.ReadableSnapshot is not { } snapshot)
                return default(ByteNavigationRequest?);

            var map = _owner.ActiveByteFilterMap;
            var sameMap = ReferenceEquals(map, _appliedByteMap);
            var rank = map == null ? 0 : filteredRank?.Invoke(map, sameMap ? _byteDisplayRank : 0);
            if (map != null && !rank.HasValue)
                return null;

            var previous = _byteWindow?.Snapshot == snapshot && sameMap ? _byteWindow : null;
            return new ByteNavigationRequest(session, snapshot, previous, BeginNavigation(), BeginViewportRequest(),
                tailUpdate ? _owner.CaptureAutomaticViewportGuard() : null, map,
                map == null ? 0 : Math.Clamp(rank!.Value, 0, LastDisplayRank(map)));
        }).ConfigureAwait(false);
        if (request == null)
            return false;

        var current = request.Value;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, current.Cancellation.Token);
        try
        {
            var window = current.FilterMap is { } map
                ? await current.Session.ReadFilteredByteWindowAsync(map, current.DisplayRank, ViewportLineCount, linked.Token).ConfigureAwait(false)
                : await _owner.InvokeOnUiAsync<Task<ByteLogWindow>>(() => read(current.Session, current.Previous, linked.Token))
                    .Unwrap().ConfigureAwait(false);
            if (current.FilterMap != null)
                validateFiltered?.Invoke(window);
            var rows = window.Rows.Select(ToByteRow).ToList();
            if (window.Fragment is { } fragment)
            {
                var continuation = new LogLineViewModel
                {
                    Text = (fragment.ContinuesBefore ? "… " : string.Empty) + fragment.Text +
                        (fragment.ContinuesAfter ? " …" : string.Empty),
                    SourceFragment = fragment
                };
                if (window.Rows.FirstOrDefault()?.Bounds.Start > fragment.Start)
                    rows.Insert(0, continuation);
                else
                    rows.Add(continuation);
            }

            return await _owner.InvokeOnUiAsync(() =>
            {
                if (linked.IsCancellationRequested || !_owner.CanReadByteViewport || !IsCurrentViewportRequest(current.Version) ||
                    !_owner.IsAutomaticViewportGuardValid(current.FollowGuard) ||
                    !ReferenceEquals(_owner.ActiveByteFilterMap, current.FilterMap) ||
                    !ReferenceEquals(_owner.ActiveSession, current.Session) || current.Snapshot != window.Snapshot ||
                    current.Session.ReadableSnapshot != window.Snapshot)
                    return false;

                var shift = GetDisplayShift(current.Previous, window);
                _byteWindow = window;
                _appliedByteMap = current.FilterMap;
                _byteDisplayRank = current.DisplayRank;
                Volatile.Write(ref _appliedViewportLineCount, ViewportLineCount);
                _owner.ApplyVisibleLines(rows, shift);
                SetByteScrollPosition(window);
                _owner.NotifyByteViewportChanged();
                return true;
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (!tailUpdate && !propagateIoFailure && ex is (IOException or UnauthorizedAccessException))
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

    internal static bool MatchesSearchHit(string text, SearchHit hit)
        => hit.LineTextTruncated
            ? text.Length == hit.FullLineLength && text.GetHashCode(StringComparison.Ordinal) == hit.FullLineHashCode
            : string.Equals(text, hit.LineText, StringComparison.Ordinal);

    private void SetByteScrollPosition(ByteLogWindow window)
    {
        if (_appliedByteMap is { } map)
        {
            var last = LastDisplayRank(map);
            SetScrollPosition(last == 0 ? 0 : (int)((decimal)_byteDisplayRank * ByteScrollMaximum / last));
            return;
        }
        var span = window.Snapshot.DecodableEnd - window.Snapshot.PreambleLength;
        var position = span > 0 && window.Rows.LastOrDefault()?.Bounds.NextStart == window.Snapshot.DecodableEnd
            ? ByteScrollMaximum : span > 0 ? (int)((decimal)(ByteViewportOffset - window.Snapshot.PreambleLength) * ByteScrollMaximum / span) : 0;
        SetScrollPosition(position);
    }

    private long LastDisplayRank(ByteFilterMap map) => Math.Max(0, map.VisibleRows - ViewportLineCount);

    private LogLineViewModel ToByteRow(ByteWindowRow row)
    {
        var colors = LineHighlighter.GetHighlightColors(_owner.CurrentSettings.HighlightRules, row.Text);
        return new()
        {
            Text = row.Text,
            PhysicalLineNumber = row.PhysicalLineNumber,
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

    private readonly record struct ByteNavigationRequest(FileSession Session, ByteLogSnapshot Snapshot,
        ByteLogWindow? Previous, CancellationTokenSource Cancellation, long Version, LogTabViewModel.AutomaticViewportGuard? FollowGuard,
        ByteFilterMap? FilterMap, long DisplayRank);
}
