namespace LogReader.App.ViewModels;

using LogReader.App.Services;
using LogReader.Core.Models;

public partial class LogTabViewModel
{
    private bool _byteViewportSelected;
    private Task? _openingByteViewport;
    private RecentByteAnchor? _pendingByteAnchor;
    private long? _pendingByteViewportOffset;

    internal bool UsesByteNavigation => _session.UsesByteNavigation;
    internal bool HasReadableFile => _session.HasReadableFile;
    internal bool IsAwaitingByteFilter => UsesByteNavigation && _waitForRestoredFilter;

    internal bool CanReadByteViewport => UsesByteNavigation && _byteViewportSelected && IsVisible && !IsShutdownOrDisposed &&
        !_waitForRestoredFilter && IsOpenReady;

    public bool IsOpenReady => UsesByteNavigation ? _session.HasReadableFile && _session.LoadPhase == FileLoadPhase.Readable &&
        !HasLoadError : IsIndexReady;

    public bool ShowViewportContent => UsesByteNavigation
        ? CanReadByteViewport && _viewportService.ByteWindow is { } window && window.Snapshot == _session.ReadableSnapshot &&
            ReferenceEquals(_viewportService.AppliedByteMap, ActiveByteFilterMap)
        : ShowIndexedContent;

    public int GutterLineNumberHint => UsesByteNavigation ? 1_000_000_000 : TotalLines;

    internal void NotifyByteViewportChanged()
    {
        if (_selectingFragmentRow is { } fragment && (!CanReadByteViewport || !_visibleLines.Contains(fragment)))
            CancelFragmentSelection();
        if (ShowViewportContent && FileSizeBytes is { } size)
        {
            var offset = _viewportService.ByteViewportOffset;
            var fraction = size == 0 ? 0 : (decimal)offset / size;
            StatusText = ActiveByteFilterMap is { } map ? _filterSession.ActiveFilterStatusText ?? $"Filter active: {map.VisibleRows:N0} matching lines." :
                $"Byte {offset:N0} of {size:N0} ({fraction:P1})";
        }
        OnPropertyChanged(nameof(IsOpenReady));
        OnPropertyChanged(nameof(ShowViewportContent));
        OnPropertyChanged(nameof(IsWaitingForContent));
        OnPropertyChanged(nameof(GutterLineNumberHint));
        RaiseScrollBarPropertiesChanged();
        NotifyIndexNavigationChanged();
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
        if (_pendingByteAnchor is { } pending)
            return pending;
        return _viewportService.ByteWindow is { } window && window.Snapshot.Generation.IsKnown &&
            window.Rows.FirstOrDefault() is { } row
            ? new(window.Snapshot.Generation, window.Snapshot.Encoding, row)
            : null;
    }

    private async Task RefreshVisibleByteViewportAsync(CancellationToken ct = default, bool tailUpdate = false)
    {
        _viewportRefreshPending = true;
        var visibility = _visibilityRevision;
        if (!CanReadByteViewport)
            return;

        var anchor = _pendingByteAnchor;
        var manualOffset = _pendingByteViewportOffset;
        var displayRank = _pendingByteFilterRank;
        var updated = await _viewportService.RefreshByteViewportAsync(anchor, ct, manualOffset, tailUpdate, displayRank);
        if (updated && visibility == _visibilityRevision)
        {
            _viewportRefreshPending = false;
            if (_pendingByteAnchor == anchor)
                _pendingByteAnchor = null;
            if (_pendingByteViewportOffset == manualOffset)
                _pendingByteViewportOffset = null;
            if (_pendingByteFilterRank == displayRank)
                _pendingByteFilterRank = null;
        }
    }

    internal async Task NavigateToByteSearchHitAsync(SearchHit hit, FileGenerationToken generation, int searchContentVersion)
    {
        if (await _viewportService.NavigateToByteSearchHitAsync(hit, generation, searchContentVersion) &&
            (_visibleLines.FirstOrDefault(line => line.SourceBounds?.Start == hit.SourceBounds?.Start) ??
             _visibleLines.FirstOrDefault(line => line.SourceFragment != null)) is { } row)
        {
            if (row.SourceFragment is { } fragment && hit.SourceBounds is { } bounds &&
                _viewportService.ByteWindow?.Snapshot is { } snapshot && snapshot == _session.ReadableSnapshot)
            {
                CancelFragmentSelection();
                CommitByteSelection(row, new(bounds, null, fragment), snapshot, extend: false, toggle: false);
            }
            else
                SelectByteRow(row, extend: false, toggle: false);
        }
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
                _pendingByteAnchor = null;
                _pendingByteViewportOffset = null;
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
                if (_viewportService.ByteWindow?.Snapshot == update.Previous)
                    _pendingByteViewportOffset = _viewportService.ByteViewportOffset;
            }

            var stable = _viewportService.AdvanceStableByteWindow(update);
            if (stable && !AutoScrollEnabled && !mapChanged)
            {
                _pendingByteViewportOffset = null;
                NotifyByteViewportChanged();
                return;
            }

            await RefreshVisibleByteViewportAsync(ct, tailUpdate: true);
        });
}
