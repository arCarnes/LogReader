namespace LogReader.App.ViewModels;

using LogReader.App.Services;
using LogReader.Core.Models;

public partial class LogTabViewModel
{
    private bool _byteViewportSelected;
    private Task? _openingByteViewport;
    private DeferredBytePosition? _pendingBytePosition;
    private bool _publishedByteOpenReady;
    private bool _publishedByteEncodingAvailable;
    private bool _publishedByteViewportVisible;
    private bool _publishedByteViewportCurrent;
    private bool _publishedByteWaiting = true;

    internal bool UsesByteNavigation => _session.UsesByteNavigation;
    internal bool HasReadableFile => _session.HasReadableFile;
    internal bool IsAwaitingByteFilter => UsesByteNavigation && _waitForRestoredFilter;

    internal bool CanReadByteViewport => UsesByteNavigation && _byteViewportSelected && IsVisible && !IsShutdownOrDisposed &&
        !_waitForRestoredFilter && IsOpenReady;

    public bool IsOpenReady => UsesByteNavigation ? _session.HasReadableFile && _session.LoadPhase == FileLoadPhase.Readable &&
        !HasLoadError : IsIndexReady;

    private ByteLogWindow? DisplayableByteWindow => CanReadByteViewport &&
        ReferenceEquals(_viewportService.AppliedByteMap, ActiveByteFilterMap) ? _viewportService.ByteWindow : null;

    public bool ShowViewportContent => UsesByteNavigation
        ? DisplayableByteWindow is { } window && window.Snapshot == _session.ReadableSnapshot
        : ShowIndexedContent;

    public bool IsViewportVisible => ShowViewportContent ||
        (_session.PendingByteAppend is { } append && append.Previous == DisplayableByteWindow?.Snapshot &&
            append.Current == _session.ReadableSnapshot);

    internal void NotifyByteViewportChanged()
    {
        if (_selectingFragmentRow is { } fragment && (!CanReadByteViewport || !_visibleLines.Contains(fragment)))
            CancelFragmentSelection();
        var current = ShowViewportContent;
        if (current && FileSizeBytes is { } size)
        {
            var offset = _viewportService.ByteViewportOffset;
            var fraction = size == 0 ? 0 : (decimal)offset / size;
            StatusText = ActiveByteFilterMap is { } map ? _filterSession.ActiveFilterStatusText ?? $"Filter active: {map.VisibleRows:N0} matching lines." :
                $"Byte {offset:N0} of {size:N0} ({fraction:P1})";
        }
        if (_publishedByteViewportCurrent != current)
        {
            _publishedByteViewportCurrent = current;
            OnPropertyChanged(nameof(ShowViewportContent));
            JumpToTopCommand.NotifyCanExecuteChanged();
            JumpToBottomCommand.NotifyCanExecuteChanged();
        }

        var visible = IsViewportVisible;
        if (_publishedByteViewportVisible != visible)
        {
            _publishedByteViewportVisible = visible;
            OnPropertyChanged(nameof(IsViewportVisible));
        }

        var waiting = IsWaitingForContent;
        if (_publishedByteWaiting != waiting)
        {
            _publishedByteWaiting = waiting;
            OnPropertyChanged(nameof(IsWaitingForContent));
        }
    }

    private void NotifyByteReadinessChanged()
    {
        var ready = IsOpenReady;
        if (_publishedByteOpenReady != ready)
        {
            _publishedByteOpenReady = ready;
            OnPropertyChanged(nameof(IsOpenReady));
        }

        var encodingAvailable = CanChangeEncoding;
        if (_publishedByteEncodingAvailable != encodingAvailable)
        {
            _publishedByteEncodingAvailable = encodingAvailable;
            OnPropertyChanged(nameof(CanChangeEncoding));
        }

        NotifyByteViewportChanged();
    }

    private void SetByteViewportSelected(bool selected)
    {
        if (_byteViewportSelected == selected)
            return;
        _byteViewportSelected = selected;
        if (!selected)
            _viewportService.CancelPendingNavigation();
        NotifyByteViewportChanged();
        if (selected && CanReadByteViewport && (_viewportRefreshPending || !ShowViewportContent))
            ObserveBackgroundTask(RefreshVisibleByteViewportAsync());
    }

    private RecentByteAnchor? CaptureByteAnchor()
    {
        if (_pendingBytePosition?.Anchor is { } pending)
            return pending;
        return ReferenceEquals(_viewportService.AppliedByteMap, ActiveByteFilterMap) &&
            _viewportService.ByteWindow is { } window && window.Snapshot.Generation.IsKnown &&
            window.Rows.FirstOrDefault() is { } row
            ? new(window.Snapshot.Generation, window.Snapshot.Encoding, row)
            : null;
    }

    internal async Task<bool> RefreshVisibleByteViewportAsync(CancellationToken ct = default, bool tailUpdate = false)
    {
        _viewportRefreshPending = true;
        var visibility = _visibilityRevision;
        if (!CanReadByteViewport)
            return false;

        var position = _pendingBytePosition;
        var updated = await _viewportService.RefreshByteViewportAsync(position?.Anchor, ct, position?.Offset, tailUpdate,
            position?.DisplayRank);
        if (updated && visibility == _visibilityRevision)
        {
            _viewportRefreshPending = false;
            if (ReferenceEquals(_pendingBytePosition, position))
                _pendingBytePosition = null;
        }
        return updated;
    }

    internal void CommitExplicitBytePosition() => _pendingBytePosition = null;

    private void ResetBytePositions()
    {
        _pendingBytePosition = null;
        _unfilteredBytePosition = null;
    }

    internal Task NavigateToByteSearchHitAsync(SearchHit hit, FileGenerationToken generation, int searchContentVersion)
    {
        CancelFragmentSelection();
        var selection = ++_byteSelectionRevision;
        return _viewportService.NavigateToByteSearchHitAsync(hit, generation, searchContentVersion, bounds =>
        {
            if (_byteSelectionRevision != selection || _viewportService.ByteWindow?.Snapshot is not { } snapshot ||
                snapshot != _session.ReadableSnapshot)
                return;
            var index = FindVisibleByteCaret(bounds);
            if (index < 0)
                return;

            var row = _visibleLines[index];
            CommitByteSelection(row, new(bounds, row.SourceFragment == null ? row.Text : null, row.SourceFragment),
                snapshot, extend: false, toggle: false);
        });
    }

    Task IFileSessionClient.HandleSessionByteContentChangedAsync(ByteSnapshotAdvance update, CancellationToken ct)
        => InvokeOnUiAsync(async () =>
        {
            if (IsShutdownOrDisposed || !UsesByteNavigation || _session.ReadableSnapshot != update.Current)
                return;

            var mapChanged = !update.IsGenerationReset && await AdvanceActiveByteFilterAsync(update, ct);
            if (IsShutdownOrDisposed || _session.ReadableSnapshot != update.Current)
                return;

            if (update.IsGenerationReset)
            {
                ResetBytePositions();
                ResetHorizontalContentMinWidth();
                ResetSelection();
            }
            else
            {
                if (_byteSelectionSnapshot == update.Previous)
                {
                    if (_selectedByteRanges.All(range => range.End < update.Previous.DecodableEnd))
                        _byteSelectionSnapshot = update.Current;
                    else
                        ResetSelection();
                }
            }

            var stable = _viewportService.AdvanceStableByteWindow(update);
            if (stable && !AutoScrollEnabled && !mapChanged)
            {
                NotifyByteViewportChanged();
                return;
            }
            if (!update.IsGenerationReset && _viewportService.ByteWindow?.Snapshot == update.Previous &&
                ActiveByteFilterMap == null)
                _pendingBytePosition ??= new(Offset: _viewportService.ByteViewportOffset);

            await RefreshVisibleByteViewportAsync(ct, tailUpdate: true);
        });

    // Follow overrides a deferred position. A saved anchor takes precedence over offsets or
    // ranks carried forward by tailing. An explicit navigation supersedes any deferred position.
    private sealed record DeferredBytePosition(RecentByteAnchor? Anchor = null, long? Offset = null, long? DisplayRank = null);
}
