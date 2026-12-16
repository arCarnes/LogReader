namespace LogReader.App.Services;

using System.IO;
using LogReader.App.Helpers;
using LogReader.App.ViewModels;
using LogReader.Core;
using LogReader.Core.Models;

internal sealed class LogViewportService
{
    internal enum TailAppendOutcome
    {
        Applied,
        NeedsReload,
        Superseded
    }
    internal readonly record struct TailAppendResult(TailAppendOutcome Outcome, long RequestVersion);
    internal const int InPlaceScrollShiftThreshold = 8;
    private readonly record struct FilteredViewportReadBatch(int StartLineNumber, int Count);
    private readonly record struct VisibleLineSnapshot(int LineNumber, string Text, string? HighlightColor, string? TextColor);
    private sealed record PreparedViewport(int StartLine, int LineCount, IReadOnlyList<LogLineViewModel> VisibleLines,
        int DisplayShift = 0);
    private readonly record struct ViewportRequestSnapshot(
        int ClampedStartLine,
        int Count,
        int CurrentViewportStartLine,
        long RequestVersion,
        bool IsFilterActive,
        LogFilterSession.FilterDisplaySnapshot? FilterDisplaySnapshot,
        IReadOnlyList<VisibleLineSnapshot> VisibleLines,
        bool ForceFullRead);
    private readonly record struct TailAppendRequestSnapshot(
        int PreviousTotalLines,
        int UpdatedLineCount,
        int ViewportLineCount,
        int CurrentViewportStartLine,
        long RequestVersion,
        IReadOnlyList<VisibleLineSnapshot> VisibleLines);

    private readonly LogTabViewModel _owner;
    private readonly LogFilterSession _filterSession;
    private readonly LogViewportCapacity _capacity;
    private readonly object _navigationGate = new();

    private int _viewportStartLine;
    private int _appliedViewportLineCount;
    private int _requestedViewportLineCount;
    private CancellationTokenSource? _navigationCts;
    private TaskCompletionSource? _navigationCompletion;
    private long _viewportRequestVersion;

    public LogViewportService(LogTabViewModel owner, LogFilterSession filterSession, LogViewportCapacity capacity)
    {
        _owner = owner;
        _filterSession = filterSession;
        _capacity = capacity;
        _appliedViewportLineCount = capacity.LineCount;
        _capacity.Changed += Capacity_Changed;
    }

    public int ViewportLineCount => _capacity.LineCount;

    public int ViewportStartLine => _viewportStartLine;

    public void UpdateViewportLineCount(int count)
    {
        if (_owner.IsShutdownOrDisposed || count <= 0)
            return;

        _capacity.UpdateLineCount(count);
        _ = SynchronizeViewportCapacityAsync();
    }

    public Task<bool> SynchronizeViewportCapacityAsync()
        => _owner.InvokeOnUiAsync<Task<bool>>(SynchronizeViewportCapacityOnUi).Unwrap();

    private Task<bool> SynchronizeViewportCapacityOnUi()
    {
        if (_owner.IsShutdownOrDisposed || !_owner.IsVisible)
            return Task.FromResult(false);

        // Layout during a tab switch must not supersede an explicit navigation
        // read. Reconcile the latest capacity after that navigation settles.
        Task? navigationCompletion;
        lock (_navigationGate)
            navigationCompletion = _navigationCompletion?.Task;
        if (navigationCompletion != null)
            return SynchronizeViewportCapacityAfterNavigationAsync(navigationCompletion);

        var viewportLineCount = ViewportLineCount;
        var requestedViewportLineCount = Volatile.Read(ref _requestedViewportLineCount);
        if (Volatile.Read(ref _appliedViewportLineCount) == viewportLineCount)
        {
            if (requestedViewportLineCount != 0 && requestedViewportLineCount != viewportLineCount)
            {
                BeginViewportRequest();
                Interlocked.CompareExchange(ref _requestedViewportLineCount, 0, requestedViewportLineCount);
            }

            return Task.FromResult(false);
        }

        if (requestedViewportLineCount == viewportLineCount)
        {
            return Task.FromResult(false);
        }

        var targetStartLine = _owner.AutoScrollEnabled
            ? Math.Max(0, _owner.DisplayLineCount - viewportLineCount)
            : _viewportStartLine;
        var automaticGuard = _owner.CaptureAutomaticViewportGuard();
        var snapshot = CaptureViewportRequest(targetStartLine, viewportLineCount, automaticGuard);
        if (snapshot == null)
            return Task.FromResult(false);

        TrimVisibleLinesForViewportShrink(targetStartLine, viewportLineCount);
        Interlocked.Exchange(ref _requestedViewportLineCount, viewportLineCount);
        return SynchronizeViewportCapacityCoreAsync(snapshot.Value, automaticGuard);
    }

    private async Task<bool> SynchronizeViewportCapacityAfterNavigationAsync(Task navigationCompletion)
    {
        await navigationCompletion.ConfigureAwait(false);
        return await SynchronizeViewportCapacityAsync().ConfigureAwait(false);
    }

    public Task<bool> RefreshViewportAsync()
        => _owner.IsShutdownOrDisposed
            ? Task.FromResult(false)
            : LoadViewportAsync(_viewportStartLine, ViewportLineCount);

    public void Dispose()
    {
        _capacity.Changed -= Capacity_Changed;
        CancelPendingNavigation();
    }

    public void CancelPendingNavigation()
    {
        lock (_navigationGate)
        {
            var navigationCts = _navigationCts;
            _navigationCts = null;
            _navigationCompletion?.TrySetResult();
            _navigationCompletion = null;
            navigationCts?.Cancel();
        }
    }

    internal void DeferViewportUpdates()
    {
        BeginViewportRequest();
        CancelPendingNavigation();
    }

    internal void DeferViewportPosition(int startLine)
    {
        if (_owner.IsShutdownOrDisposed)
            return;

        DeferViewportUpdates();
        _viewportStartLine = Math.Clamp(startLine, 0, Math.Max(0, _owner.DisplayLineCount - ViewportLineCount));
        SetScrollPosition(_viewportStartLine);
    }

    internal async Task WaitForPendingNavigationAsync()
    {
        while (true)
        {
            Task? completion;
            lock (_navigationGate)
                completion = _navigationCompletion?.Task;
            if (completion == null)
                return;
            await completion.ConfigureAwait(false);
        }
    }

    public async Task<bool> LoadViewportAsync(int startLine, int count, CancellationToken ct = default,
        LogTabViewModel.AutomaticViewportGuard? automaticGuard = null, long? expectedRequestVersion = null,
        bool forceFullRead = false, bool preserveOverlap = false)
    {
        if (_owner.IsShutdownOrDisposed)
            return false;

        var snapshot = await _owner.InvokeOnUiAsync(() => CaptureViewportRequest(startLine, count, automaticGuard,
            expectedRequestVersion, forceFullRead)).ConfigureAwait(false);
        if (snapshot == null)
            return false;

        return await LoadViewportRequestAsync(snapshot.Value, ct, automaticGuard, preserveOverlap).ConfigureAwait(false);
    }

    private async Task<bool> LoadViewportRequestAsync(ViewportRequestSnapshot snapshot, CancellationToken ct,
        LogTabViewModel.AutomaticViewportGuard? automaticGuard, bool preserveOverlap = false)
    {
        try
        {
            var preparedViewport = await PrepareViewportAsync(snapshot, ct).ConfigureAwait(false);
            if (preparedViewport == null)
                return false;

            ct.ThrowIfCancellationRequested();
            var applyResult = await _owner.InvokeOnUiAsync(() =>
            {
                if (ct.IsCancellationRequested)
                    return (Canceled: true, Applied: false);

                return (
                    Canceled: false,
                    Applied: ApplyPreparedViewport(snapshot.RequestVersion, preparedViewport, automaticGuard, preserveOverlap));
            }).ConfigureAwait(false);

            if (applyResult.Canceled)
                ct.ThrowIfCancellationRequested();

            return applyResult.Applied;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            if (IsCurrentViewportRequest(snapshot.RequestVersion))
                await _owner.InvokeOnUiAsync(() => _owner.StatusText = $"Read error: {ex.Message}").ConfigureAwait(false);

            return false;
        }
    }

    public async Task<TailAppendResult> TryAppendTailLinesToViewportAsync(int previousTotalLines, int updatedLineCount,
        LogTabViewModel.AutomaticViewportGuard automaticGuard, CancellationToken ct)
    {
        var snapshot = await _owner.InvokeOnUiAsync(() => CaptureTailAppendRequest(previousTotalLines, updatedLineCount, automaticGuard)).ConfigureAwait(false);
        if (snapshot == null)
            return new(TailAppendOutcome.Superseded, 0);

        var preparedViewport = await PrepareTailAppendAsync(snapshot.Value, ct).ConfigureAwait(false);
        return await _owner.InvokeOnUiAsync(() =>
        {
            if (!_owner.IsAutomaticViewportGuardValid(automaticGuard) || !IsCurrentViewportRequest(snapshot.Value.RequestVersion))
                return new TailAppendResult(TailAppendOutcome.Superseded, snapshot.Value.RequestVersion);

            var outcome = preparedViewport == null ? TailAppendOutcome.NeedsReload :
                ApplyPreparedViewport(snapshot.Value.RequestVersion, preparedViewport, automaticGuard)
                    ? TailAppendOutcome.Applied : TailAppendOutcome.Superseded;
            return new TailAppendResult(outcome, snapshot.Value.RequestVersion);
        }).ConfigureAwait(false);
    }

    public async Task<bool> ScrollToLineAsync(int startLine)
    {
        var navigationCts = BeginNavigation();
        try
        {
            if (_viewportStartLine == startLine && _owner.VisibleLines.Count > 0)
            {
                SetScrollPosition(_viewportStartLine);
                return true;
            }

            try
            {
                var viewportApplied = await LoadViewportAsync(
                    startLine,
                    ViewportLineCount,
                    navigationCts.Token,
                    preserveOverlap: true).ConfigureAwait(false);
                if (!viewportApplied)
                    return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            return true;
        }
        finally
        {
            CompleteNavigation(navigationCts);
        }
    }

    public Task<bool> JumpToTopAsync()
        => ScrollToLineAsync(0);

    public Task<bool> JumpToBottomAsync()
        => ScrollToLineAsync(Math.Max(0, _owner.DisplayLineCount - ViewportLineCount));

    public Task<bool> MoveAutomaticallyToBottomAsync(LogTabViewModel.AutomaticViewportGuard guard)
    {
        var targetStart = Math.Max(0, _owner.DisplayLineCount - ViewportLineCount);
        var snapshot = CaptureViewportRequest(targetStart, ViewportLineCount, guard);
        if (snapshot == null)
            return Task.FromResult(false);

        if (_viewportStartLine == targetStart && _appliedViewportLineCount == ViewportLineCount &&
            _owner.VisibleLines.Count == Math.Min(ViewportLineCount, _owner.DisplayLineCount))
        {
            SetScrollPosition(targetStart);
            return Task.FromResult(true);
        }

        return LoadViewportRequestAsync(snapshot.Value, CancellationToken.None, guard);
    }

    public async Task NavigateToLineAsync(int lineNumber)
    {
        var navigationCts = BeginNavigation();
        try
        {
            var ct = navigationCts.Token;
            while (!ct.IsCancellationRequested)
            {
                var navigationTarget = await _owner.InvokeOnUiAsync(() =>
                {
                    var viewportLineCount = ViewportLineCount;
                    var navigateTargetLine = lineNumber;
                    int startLine;
                    if (_filterSession.IsActive)
                    {
                        var displayIndex = _filterSession.GetFirstDisplayIndexAtOrAfterLineNumber(lineNumber);
                        if (displayIndex == null && _filterSession.DisplayLineCount > 0)
                            displayIndex = _filterSession.DisplayLineCount - 1;

                        if (displayIndex == null)
                        {
                            startLine = 0;
                            navigateTargetLine = -1;
                        }
                        else
                        {
                            navigateTargetLine = _filterSession.GetDisplayLineNumberAt(displayIndex.Value) ?? -1;
                            startLine = Math.Max(0, displayIndex.Value - viewportLineCount / 2);
                        }
                    }
                    else
                    {
                        startLine = Math.Max(0, lineNumber - viewportLineCount / 2);
                    }

                    return (StartLine: startLine, NavigateTargetLine: navigateTargetLine, Count: viewportLineCount);
                }).ConfigureAwait(false);

                try
                {
                    var viewportApplied = await LoadViewportAsync(navigationTarget.StartLine, navigationTarget.Count, ct).ConfigureAwait(false);
                    if (!viewportApplied || ct.IsCancellationRequested)
                        return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var settled = await _owner.InvokeOnUiAsync(() =>
                {
                    if (ct.IsCancellationRequested)
                        return true;
                    if (ViewportLineCount != navigationTarget.Count)
                        return false;

                    _owner.SetNavigateTargetLine(navigationTarget.NavigateTargetLine);
                    return true;
                }).ConfigureAwait(false);
                if (settled)
                    return;
            }
        }
        finally
        {
            CompleteNavigation(navigationCts);
        }
    }

    public bool TryAppendFilteredTailLinesToViewportInPlace(
        int previousDisplayCount,
        IReadOnlyList<LogFilterSession.FilterTailMatch> addedMatchingLines)
    {
        var viewportLineCount = ViewportLineCount;
        if (!_filterSession.IsActive || addedMatchingLines.Count == 0 || viewportLineCount <= 0)
            return false;

        if (_filterSession.DisplayLineCount < previousDisplayCount + addedMatchingLines.Count)
            return false;

        for (var i = 0; i < addedMatchingLines.Count; i++)
        {
            var expectedLineNumber = _filterSession.GetDisplayLineNumberAt(previousDisplayCount + i);
            if (expectedLineNumber != addedMatchingLines[i].LineNumber)
                return false;
        }

        var maxLines = Math.Max(1, viewportLineCount);
        var previousBottomStart = Math.Max(0, previousDisplayCount - maxLines);
        var newBottomStart = Math.Max(0, _filterSession.DisplayLineCount - viewportLineCount);

        if (!MatchesVisibleLines(previousBottomStart, previousDisplayCount))
            return false;

        BeginViewportRequest();
        var appendedStartOffset = Math.Max(0, addedMatchingLines.Count - maxLines);
        var appendedToShowCount = addedMatchingLines.Count - appendedStartOffset;
        var retainedCount = Math.Max(0, Math.Min(_owner.VisibleLines.Count, maxLines - appendedToShowCount));

        _owner.MutateVisibleLines(() =>
        {
            while (_owner.VisibleLines.Count > retainedCount)
                _owner.VisibleLines.RemoveAt(0);

            for (var i = appendedStartOffset; i < addedMatchingLines.Count; i++)
            {
                var added = addedMatchingLines[i];
                _owner.VisibleLines.Add(CreateVisibleLine(added.LineNumber, added.LineText));
            }
        });

        _viewportStartLine = newBottomStart;
        Volatile.Write(ref _appliedViewportLineCount, viewportLineCount);
        SetScrollPosition(_viewportStartLine);
        return true;
    }

    private ViewportRequestSnapshot? CaptureViewportRequest(int startLine, int count,
        LogTabViewModel.AutomaticViewportGuard? automaticGuard, long? expectedRequestVersion = null,
        bool forceFullRead = false)
    {
        if (!_owner.IsAutomaticViewportGuardValid(automaticGuard) ||
            expectedRequestVersion is { } expected && !IsCurrentViewportRequest(expected))
            return null;

        var maxStart = Math.Max(0, _owner.DisplayLineCount - Math.Max(1, count));
        var clampedStartLine = Math.Max(0, Math.Min(startLine, maxStart));
        var requestVersion = BeginViewportRequest();

        return new ViewportRequestSnapshot(
            clampedStartLine,
            count,
            _viewportStartLine,
            requestVersion,
            _filterSession.IsActive,
            _filterSession.CaptureDisplaySnapshot(),
            SnapshotVisibleLines(),
            forceFullRead);
    }

    private TailAppendRequestSnapshot? CaptureTailAppendRequest(int previousTotalLines, int updatedLineCount,
        LogTabViewModel.AutomaticViewportGuard automaticGuard)
    {
        if (_owner.IsShutdownOrDisposed ||
            _filterSession.IsActive ||
            !_owner.IsAutomaticViewportGuardValid(automaticGuard) ||
            updatedLineCount <= previousTotalLines ||
            ViewportLineCount <= 0)
        {
            return null;
        }

        var requestVersion = BeginViewportRequest();
        return new TailAppendRequestSnapshot(
            previousTotalLines,
            updatedLineCount,
            ViewportLineCount,
            _viewportStartLine,
            requestVersion,
            SnapshotVisibleLines());
    }

    private async Task<PreparedViewport?> PrepareViewportAsync(ViewportRequestSnapshot snapshot, CancellationToken ct)
    {
        return await _owner.WithLineIndexLeaseAsync(
            async (lineIndexSnapshot, effectiveEncoding, innerCt) =>
            {
                if (_owner.IsShutdownOrDisposed || !IsCurrentViewportRequest(snapshot.RequestVersion))
                    return null;

                if (!snapshot.ForceFullRead)
                {
                    var shiftedViewport = await TryPrepareShiftViewportInPlaceAsync(
                        snapshot,
                        lineIndexSnapshot,
                        effectiveEncoding,
                        snapshot.RequestVersion,
                        innerCt).ConfigureAwait(false);
                    if (shiftedViewport != null)
                        return shiftedViewport;
                }

                var nextVisibleLines = new List<LogLineViewModel>(Math.Max(0, snapshot.Count));
                if (snapshot.IsFilterActive)
                {
                    var filterDisplay = snapshot.FilterDisplaySnapshot;
                    if (filterDisplay != null && filterDisplay.DisplayLineCount > 0)
                    {
                        var visibleLineNumbers = filterDisplay.GetDisplayLineNumbers(snapshot.ClampedStartLine, snapshot.Count);
                        var lineTextByNumber = new Dictionary<int, string>(visibleLineNumbers.Count);
                        foreach (var readBatch in BuildFilteredViewportReadBatches(visibleLineNumbers))
                        {
                            var lines = await _owner.ReadLinesOffUiAsync(
                                lineIndexSnapshot,
                                readBatch.StartLineNumber - 1,
                                readBatch.Count,
                                effectiveEncoding,
                                innerCt).ConfigureAwait(false);

                            if (_owner.IsShutdownOrDisposed || !IsCurrentViewportRequest(snapshot.RequestVersion))
                                return null;

                            for (var offset = 0; offset < lines.Count; offset++)
                                lineTextByNumber[readBatch.StartLineNumber + offset] = lines[offset];
                        }

                        foreach (var actualLineNumber in visibleLineNumbers)
                        {
                            lineTextByNumber.TryGetValue(actualLineNumber, out var lineText);
                            nextVisibleLines.Add(CreateVisibleLine(actualLineNumber, lineText ?? string.Empty));
                        }
                    }
                }
                else
                {
                    var lines = await _owner.ReadLinesOffUiAsync(
                        lineIndexSnapshot,
                        snapshot.ClampedStartLine,
                        snapshot.Count,
                        effectiveEncoding,
                        innerCt).ConfigureAwait(false);

                    if (_owner.IsShutdownOrDisposed || !IsCurrentViewportRequest(snapshot.RequestVersion))
                        return null;

                    for (var i = 0; i < lines.Count; i++)
                        nextVisibleLines.Add(CreateVisibleLine(snapshot.ClampedStartLine + i + 1, lines[i]));
                }

                if (_owner.IsShutdownOrDisposed || !IsCurrentViewportRequest(snapshot.RequestVersion))
                    return null;

                return new PreparedViewport(snapshot.ClampedStartLine, snapshot.Count, nextVisibleLines);
            },
            ct).ConfigureAwait(false);
    }

    private async Task<PreparedViewport?> PrepareTailAppendAsync(TailAppendRequestSnapshot snapshot, CancellationToken ct)
    {
        var expectedPreviousStart = Math.Max(0, snapshot.PreviousTotalLines - snapshot.ViewportLineCount);
        if (snapshot.CurrentViewportStartLine != expectedPreviousStart)
            return null;

        if (snapshot.PreviousTotalLines > 0 &&
            snapshot.VisibleLines.Count > 0 &&
            snapshot.VisibleLines[^1].LineNumber != snapshot.PreviousTotalLines)
        {
            return null;
        }

        return await _owner.WithLineIndexLeaseAsync(
            async (lineIndexSnapshot, effectiveEncoding, innerCt) =>
            {
                if (_owner.IsShutdownOrDisposed || !IsCurrentViewportRequest(snapshot.RequestVersion))
                    return null;

                var maxLines = Math.Max(1, snapshot.ViewportLineCount);
                var appendedCount = snapshot.UpdatedLineCount - snapshot.PreviousTotalLines;
                var appendedStartOffset = Math.Max(0, appendedCount - maxLines);
                var appendedToShowCount = appendedCount - appendedStartOffset;
                var appendedLines = await _owner.ReadLinesOffUiAsync(
                    lineIndexSnapshot,
                    snapshot.PreviousTotalLines + appendedStartOffset,
                    appendedToShowCount,
                    effectiveEncoding,
                    innerCt).ConfigureAwait(false);
                if (appendedLines.Count <= 0 || _owner.IsShutdownOrDisposed || !IsCurrentViewportRequest(snapshot.RequestVersion))
                    return null;

                var nextVisibleLines = new List<LogLineViewModel>(maxLines);
                var retainedCount = Math.Max(0, Math.Min(snapshot.VisibleLines.Count, maxLines - appendedToShowCount));

                for (var i = snapshot.VisibleLines.Count - retainedCount; i < snapshot.VisibleLines.Count; i++)
                    nextVisibleLines.Add(ToViewModel(snapshot.VisibleLines[i]));

                for (var i = 0; i < appendedLines.Count; i++)
                    nextVisibleLines.Add(CreateVisibleLine(snapshot.PreviousTotalLines + appendedStartOffset + i + 1, appendedLines[i]));

                var nextViewportStart = Math.Max(0, snapshot.UpdatedLineCount - maxLines);
                return new PreparedViewport(nextViewportStart, snapshot.ViewportLineCount, nextVisibleLines);
            },
            ct).ConfigureAwait(false);
    }

    private async Task<PreparedViewport?> TryPrepareShiftViewportInPlaceAsync(
        ViewportRequestSnapshot snapshot,
        LineIndex lineIndexSnapshot,
        FileEncoding effectiveEncoding,
        long requestVersion,
        CancellationToken ct)
    {
        if (snapshot.IsFilterActive)
        {
            return await TryPrepareFilteredShiftViewportInPlaceAsync(
                snapshot,
                lineIndexSnapshot,
                effectiveEncoding,
                requestVersion,
                ct).ConfigureAwait(false);
        }

        if (countIsInvalid(snapshot))
            return null;

        var delta = snapshot.ClampedStartLine - snapshot.CurrentViewportStartLine;
        if (delta == 0 || Math.Abs(delta) > InPlaceScrollShiftThreshold || Math.Abs(delta) >= snapshot.Count)
            return null;

        var nextVisibleLines = new List<LogLineViewModel>(snapshot.Count);
        if (delta > 0)
        {
            var appendedLines = await _owner.ReadLinesOffUiAsync(
                lineIndexSnapshot,
                snapshot.CurrentViewportStartLine + snapshot.Count,
                delta,
                effectiveEncoding,
                ct).ConfigureAwait(false);

            if (_owner.IsShutdownOrDisposed || !IsCurrentViewportRequest(requestVersion) || appendedLines.Count != delta)
                return null;

            for (var i = delta; i < snapshot.VisibleLines.Count; i++)
                nextVisibleLines.Add(ToViewModel(snapshot.VisibleLines[i]));

            for (var i = 0; i < appendedLines.Count; i++)
                nextVisibleLines.Add(CreateVisibleLine(snapshot.ClampedStartLine + snapshot.Count - delta + i + 1, appendedLines[i]));
        }
        else
        {
            var prependCount = -delta;
            var prependedLines = await _owner.ReadLinesOffUiAsync(
                lineIndexSnapshot,
                snapshot.ClampedStartLine,
                prependCount,
                effectiveEncoding,
                ct).ConfigureAwait(false);

            if (_owner.IsShutdownOrDisposed || !IsCurrentViewportRequest(requestVersion) || prependedLines.Count != prependCount)
                return null;

            for (var i = 0; i < prependedLines.Count; i++)
                nextVisibleLines.Add(CreateVisibleLine(snapshot.ClampedStartLine + i + 1, prependedLines[i]));

            for (var i = 0; i < snapshot.Count - prependCount; i++)
                nextVisibleLines.Add(ToViewModel(snapshot.VisibleLines[i]));
        }

        return new PreparedViewport(snapshot.ClampedStartLine, snapshot.Count, nextVisibleLines, delta);

        static bool countIsInvalid(ViewportRequestSnapshot localSnapshot)
            => localSnapshot.Count <= 0 || localSnapshot.VisibleLines.Count != localSnapshot.Count;
    }

    private async Task<PreparedViewport?> TryPrepareFilteredShiftViewportInPlaceAsync(
        ViewportRequestSnapshot snapshot,
        LineIndex lineIndexSnapshot,
        FileEncoding effectiveEncoding,
        long requestVersion,
        CancellationToken ct)
    {
        var filterDisplay = snapshot.FilterDisplaySnapshot;
        if (snapshot.Count <= 0 || filterDisplay == null || filterDisplay.DisplayLineCount == 0)
            return null;

        var delta = snapshot.ClampedStartLine - snapshot.CurrentViewportStartLine;
        if (delta == 0 || Math.Abs(delta) > InPlaceScrollShiftThreshold)
            return null;

        var currentVisibleCount = GetVisibleCount(filterDisplay.DisplayLineCount, snapshot.CurrentViewportStartLine, snapshot.Count);
        var targetVisibleCount = GetVisibleCount(filterDisplay.DisplayLineCount, snapshot.ClampedStartLine, snapshot.Count);
        if (currentVisibleCount <= 0 ||
            targetVisibleCount <= 0 ||
            snapshot.VisibleLines.Count != currentVisibleCount)
        {
            return null;
        }

        var nextVisibleLines = new List<LogLineViewModel>(targetVisibleCount);
        var targetLineNumbers = filterDisplay.GetDisplayLineNumbers(snapshot.ClampedStartLine, snapshot.Count);

        if (delta > 0)
        {
            var overlapCount = Math.Min(Math.Max(0, currentVisibleCount - delta), targetVisibleCount);
            var appendedLineNumbers = targetLineNumbers.Skip(overlapCount).ToList();
            var appendedLines = await ReadFilteredVisibleLinesAsync(
                appendedLineNumbers,
                lineIndexSnapshot,
                effectiveEncoding,
                requestVersion,
                ct).ConfigureAwait(false);
            if (appendedLines == null)
                return null;

            for (var i = delta; i < delta + overlapCount; i++)
                nextVisibleLines.Add(ToViewModel(snapshot.VisibleLines[i]));

            nextVisibleLines.AddRange(appendedLines);
        }
        else
        {
            var prependCount = Math.Min(-delta, targetVisibleCount);
            var prependedLineNumbers = targetLineNumbers.Take(prependCount).ToList();
            var prependedLines = await ReadFilteredVisibleLinesAsync(
                prependedLineNumbers,
                lineIndexSnapshot,
                effectiveEncoding,
                requestVersion,
                ct).ConfigureAwait(false);
            if (prependedLines == null)
                return null;

            nextVisibleLines.AddRange(prependedLines);

            var overlapCount = Math.Min(currentVisibleCount, targetVisibleCount - prependCount);
            for (var i = 0; i < overlapCount; i++)
                nextVisibleLines.Add(ToViewModel(snapshot.VisibleLines[i]));
        }

        return nextVisibleLines.Count == targetVisibleCount &&
            nextVisibleLines.Select(line => line.LineNumber).SequenceEqual(targetLineNumbers)
            ? new PreparedViewport(snapshot.ClampedStartLine, snapshot.Count, nextVisibleLines, delta)
            : null;
    }

    private bool MatchesVisibleLines(int viewportStart, int filteredLineCount)
    {
        if (_viewportStartLine != viewportStart)
            return false;

        var expectedVisibleCount = Math.Max(0, Math.Min(ViewportLineCount, filteredLineCount - viewportStart));
        if (_owner.VisibleLines.Count != expectedVisibleCount)
            return false;

        for (var i = 0; i < expectedVisibleCount; i++)
        {
            if (_owner.VisibleLines[i].LineNumber != _filterSession.GetDisplayLineNumberAt(viewportStart + i))
                return false;
        }

        return true;
    }

    private IReadOnlyList<VisibleLineSnapshot> SnapshotVisibleLines()
        => _owner.VisibleLines
            .Select(line => new VisibleLineSnapshot(line.LineNumber, line.Text, line.HighlightColor, line.TextColor))
            .ToList();

    private bool ApplyPreparedViewport(long requestVersion, PreparedViewport preparedViewport,
        LogTabViewModel.AutomaticViewportGuard? automaticGuard = null, bool preserveOverlap = false)
    {
        if (!_owner.IsAutomaticViewportGuardValid(automaticGuard) || !IsCurrentViewportRequest(requestVersion))
            return false;

        _viewportStartLine = preparedViewport.StartLine;
        Volatile.Write(ref _appliedViewportLineCount, preparedViewport.LineCount);
        Interlocked.CompareExchange(ref _requestedViewportLineCount, 0, preparedViewport.LineCount);
        _owner.ApplyVisibleLines(preparedViewport.VisibleLines, preserveOverlap ? preparedViewport.DisplayShift : 0);
        SetScrollPosition(preparedViewport.StartLine);
        return true;
    }

    private LogLineViewModel CreateVisibleLine(int lineNumber, string lineText)
    {
        var colors = LineHighlighter.GetHighlightColors(_owner.CurrentSettings.HighlightRules, lineText);
        return new()
        {
            LineNumber = lineNumber,
            Text = lineText,
            HighlightColor = colors?.BackgroundColor,
            TextColor = colors?.TextColor
        };
    }

    private static LogLineViewModel ToViewModel(VisibleLineSnapshot line)
        => new()
        {
            LineNumber = line.LineNumber,
            Text = line.Text,
            HighlightColor = line.HighlightColor,
            TextColor = line.TextColor
        };

    private void SetScrollPosition(int value)
        => _owner.ScrollPosition = value;

    private long BeginViewportRequest()
        => Interlocked.Increment(ref _viewportRequestVersion);

    private CancellationTokenSource BeginNavigation()
    {
        var navigationCts = new CancellationTokenSource();
        lock (_navigationGate)
        {
            var previousNavigationCts = _navigationCts;
            _navigationCts = navigationCts;
            _navigationCompletion?.TrySetResult();
            _navigationCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previousNavigationCts?.Cancel();
        }

        return navigationCts;
    }

    private void CompleteNavigation(CancellationTokenSource navigationCts)
    {
        lock (_navigationGate)
        {
            if (ReferenceEquals(_navigationCts, navigationCts))
            {
                _navigationCts = null;
                _navigationCompletion?.TrySetResult();
                _navigationCompletion = null;
            }
        }

        navigationCts.Dispose();
    }

    private async Task<bool> SynchronizeViewportCapacityCoreAsync(ViewportRequestSnapshot snapshot,
        LogTabViewModel.AutomaticViewportGuard? automaticGuard)
    {
        var viewportLineCount = snapshot.Count;
        try
        {
            var applied = await LoadViewportRequestAsync(snapshot, CancellationToken.None, automaticGuard).ConfigureAwait(false);
            if (!applied && automaticGuard != null)
            {
                Task<bool>? reconciliation = null;
                await _owner.InvokeOnUiAsync(() =>
                {
                    if (!_owner.IsShutdownOrDisposed && ViewportLineCount == viewportLineCount &&
                        _appliedViewportLineCount != viewportLineCount &&
                        IsCurrentViewportRequest(snapshot.RequestVersion) &&
                        !_owner.IsAutomaticViewportGuardValid(automaticGuard))
                    {
                        reconciliation = LoadViewportAsync(_viewportStartLine, viewportLineCount);
                    }
                }).ConfigureAwait(false);
                if (reconciliation != null)
                    return await reconciliation.ConfigureAwait(false);
            }

            return applied;
        }
        finally
        {
            Interlocked.CompareExchange(ref _requestedViewportLineCount, 0, viewportLineCount);
        }
    }

    private void TrimVisibleLinesForViewportShrink(int targetStartLine, int viewportLineCount)
    {
        if (_owner.VisibleLines.Count <= viewportLineCount)
            return;

        var skipCount = Math.Max(0, targetStartLine - _viewportStartLine);
        var retainedLines = _owner.VisibleLines
            .Skip(skipCount)
            .Take(viewportLineCount)
            .ToList();
        _viewportStartLine = targetStartLine;
        _owner.ApplyVisibleLines(retainedLines);
        SetScrollPosition(targetStartLine);
    }

    private void Capacity_Changed(object? sender, EventArgs e)
        => _owner.RaiseViewportPropertiesChanged();

    private async Task<List<LogLineViewModel>?> ReadFilteredVisibleLinesAsync(
        IReadOnlyList<int> lineNumbers,
        LineIndex lineIndexSnapshot,
        FileEncoding effectiveEncoding,
        long requestVersion,
        CancellationToken ct)
    {
        if (lineNumbers.Count == 0)
            return new List<LogLineViewModel>();

        var lineTextByNumber = new Dictionary<int, string>(lineNumbers.Count);
        foreach (var readBatch in BuildFilteredViewportReadBatches(lineNumbers))
        {
            var lines = await _owner.ReadLinesOffUiAsync(
                lineIndexSnapshot,
                readBatch.StartLineNumber - 1,
                readBatch.Count,
                effectiveEncoding,
                ct).ConfigureAwait(false);

            if (_owner.IsShutdownOrDisposed || !IsCurrentViewportRequest(requestVersion))
                return null;

            for (var offset = 0; offset < lines.Count; offset++)
                lineTextByNumber[readBatch.StartLineNumber + offset] = lines[offset];
        }

        var visibleLines = new List<LogLineViewModel>(lineNumbers.Count);
        foreach (var lineNumber in lineNumbers)
        {
            lineTextByNumber.TryGetValue(lineNumber, out var lineText);
            visibleLines.Add(CreateVisibleLine(lineNumber, lineText ?? string.Empty));
        }

        return visibleLines;
    }

    private static int GetVisibleCount(int filteredLineCount, int startLine, int count)
        => Math.Max(0, Math.Min(filteredLineCount, startLine + count) - startLine);

    private static List<FilteredViewportReadBatch> BuildFilteredViewportReadBatches(IReadOnlyList<int> lineNumbers)
    {
        var batches = new List<FilteredViewportReadBatch>();
        if (lineNumbers.Count == 0)
            return batches;

        var batchStart = lineNumbers[0];
        var batchCount = 1;
        for (var i = 1; i < lineNumbers.Count; i++)
        {
            if (lineNumbers[i] == lineNumbers[i - 1] + 1)
            {
                batchCount++;
                continue;
            }

            batches.Add(new FilteredViewportReadBatch(batchStart, batchCount));
            batchStart = lineNumbers[i];
            batchCount = 1;
        }

        batches.Add(new FilteredViewportReadBatch(batchStart, batchCount));
        return batches;
    }

    private bool IsCurrentViewportRequest(long requestVersion)
        => Volatile.Read(ref _viewportRequestVersion) == requestVersion;
}
