namespace LogReader.App.ViewModels;

using System.IO;
using System.Text.RegularExpressions;
using LogReader.App.Services;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

public partial class LogTabViewModel
{
    private (ByteLogSnapshot Snapshot, long Offset)? _unfilteredBytePosition;
    private readonly ISearchService? _searchService;

    internal ByteFilterMap? ActiveByteFilterMap => _filterSession.ByteMap;
    internal SemaphoreSlim DebugFilterMutationGate => _filterMutationGate;

    private bool IsByteFilterSnapshotCompatible(LogFilterSession.FilterSnapshot snapshot)
        => snapshot.ByteMap is { } map && _session.ReadableSnapshot is { } current &&
            map.Snapshot.Generation.IsKnown && current.HasSameSourceAs(map.Snapshot) &&
            map.Snapshot.RawLength <= current.RawLength && map.EvaluatedEnd <= current.DecodableEnd &&
            snapshot.GenerationEvidence.Correlation == FileGenerationCorrelation.Current &&
            string.Equals(snapshot.CorrelatedTabInstanceId, TabInstanceId, StringComparison.Ordinal) &&
            snapshot.CorrelatedSearchContentVersion == SearchContentVersion;

    private async Task<bool> TryCommitByteFilterSnapshotAsync(LogFilterSession.FilterSnapshot snapshot, CancellationToken ct,
        long? restoreVersion = null, RecentByteAnchor? restoreAnchor = null)
    {
        if (snapshot is { ByteMap: { } map, FilterRequest: { } predicate, IsTailEvaluationPaused: false } &&
            _session.ReadableSnapshot is { } current && map.EvaluatedEnd < current.DecodableEnd && IsByteFilterSnapshotCompatible(snapshot))
        {
            if (_searchService is not IByteSearchService evaluator)
                return false;
            try
            {
                var advanced = await _session.ReadByteSourceAsync((source, token) =>
                    evaluator.AdvanceByteFilterAsync(source, FilePath, predicate, map, token), ct).ConfigureAwait(false);
                if (advanced.ByteMap is not { } next || advanced.Error != null)
                    return false;
                snapshot = LogFilterSession.CloneSnapshot(snapshot, next, advanced.HasParseableTimestamps);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
            {
                return false;
            }
        }

        await _filterMutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var committed = await InvokeOnUiAsync(() =>
            {
                if (ct.IsCancellationRequested || !IsByteFilterSnapshotCompatible(snapshot) || IsShutdownOrDisposed ||
                    !snapshot.IsTailEvaluationPaused && snapshot.ByteMap!.EvaluatedEnd != _session.ReadableSnapshot?.DecodableEnd ||
                    restoreVersion is { } version && Volatile.Read(ref _filterMutationVersion) != version)
                    return false;

                if (!IsFilterActive && _viewportService.ByteWindow is { } viewport && viewport.Snapshot == _session.ReadableSnapshot)
                    _unfilteredBytePosition = (viewport.Snapshot, _viewportService.ByteViewportOffset);
                _viewportService.DeferViewportUpdates();
                _filterSession.RestoreSnapshot(snapshot, TotalLines);
                Interlocked.Increment(ref _filterMutationVersion);
                _pendingBytePosition = restoreAnchor is { } anchor ? new(Anchor: anchor) : null;
                ResetHorizontalContentMinWidth();
                ResetSelection();
                RaiseFilterPropertiesChanged();
                SetFilterRestoreWait(false);
                NotifyByteViewportChanged();
                OnPropertyChanged(nameof(LoadingProgressText));
                OnPropertyChanged(nameof(PreviewStatusText));
                return true;
            }).ConfigureAwait(false);
            if (!committed)
                ct.ThrowIfCancellationRequested();
            return committed;
        }
        finally
        {
            _filterMutationGate.Release();
        }
    }

    private async Task<bool> AdvanceActiveByteFilterAsync(ByteSnapshotAdvance update, CancellationToken ct)
    {
        if (_filterSession.CaptureSnapshot() is not { ByteMap: { } previous, FilterRequest: { } predicate, IsTailEvaluationPaused: false } ||
            previous.EvaluatedEnd >= update.Current.DecodableEnd || !_session.HasReadableFile ||
            _searchService is not IByteSearchService evaluator)
            return false;

        var session = _session;
        try
        {
            var result = await session.ReadByteSourceAsync((source, token) =>
                evaluator.AdvanceByteFilterAsync(source, FilePath, predicate, previous, token), ct);
            if (result.ByteMap is not { } next || result.Error != null)
                throw new IOException(result.Error ?? "The filtered display map could not advance.");
            if (!ReferenceEquals(session, _session) || IsShutdownOrDisposed || _session.ReadableSnapshot != update.Current ||
                !_filterSession.ReplaceByteMap(previous, next, result.HasParseableTimestamps))
                return false;

            if (ReferenceEquals(_viewportService.AppliedByteMap, previous))
                _pendingBytePosition ??= new(DisplayRank: _viewportService.ByteDisplayRank);
            Interlocked.Increment(ref _filterMutationVersion);
            ResetSelection();
            RaiseFilterPropertiesChanged();
            return true;
        }
        catch (Exception ex) when (ex is IOException or RegexMatchTimeoutException or UnauthorizedAccessException)
        {
            if (ReferenceEquals(session, _session) && _session.ReadableSnapshot == update.Current)
            {
                var status = ex is RegexMatchTimeoutException ? LogFilterSession.TailRegexTimeoutStatusText : $"Filter paused: {ex.Message}";
                if (_filterSession.PauseByteMap(previous, status))
                {
                    StatusText = status;
                    RaiseFilterPropertiesChanged();
                }
            }
            return false;
        }
    }

    private async Task<LogFilterSession.FilterSnapshot?> RebuildSavedByteFilterAsync(LogFilterSession.FilterSnapshot saved, CancellationToken ct)
    {
        if (saved.FilterRequest is not { } predicate || !IsOpenReady || IsShutdownOrDisposed || _searchService is not { } searchService)
            return null;
        var generation = SearchContentVersion;
        var request = predicate.Clone();
        request.UseByteLocations = true;
        request.ByteFilterExcludeMatches = saved.LineSetMode == FilterLineSetMode.ExcludeMatching;
        var result = await searchService.FilterFileAsync(FilePath, request, EffectiveEncoding, ct).ConfigureAwait(false);
        if (result.ByteMap is not { } map || result.Error != null || SearchContentVersion != generation)
            return null;
        return new LogFilterSession.FilterSnapshot
        {
            ByteMap = map,
            LineSetMode = saved.LineSetMode,
            FilterRequest = request,
            StatusText = $"Filter active: {map.VisibleRows:N0} matching lines.",
            HasSeenParseableTimestamp = result.HasParseableTimestamps,
            GenerationEvidence = result.GenerationEvidence,
            CorrelatedTabInstanceId = TabInstanceId,
            CorrelatedSearchContentVersion = generation,
            EvaluatedEncoding = map.Snapshot.Encoding
        };
    }
}
