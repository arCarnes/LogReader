namespace LogReader.App.ViewModels;

using System.IO;
using System.Text.RegularExpressions;
using LogReader.App.Services;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

public partial class LogTabViewModel
{
    private long? _unfilteredByteOffset;
    private long? _pendingByteFilterRank;
    private SearchService? _byteFilterEvaluator;

    internal ByteFilterMap? ActiveByteFilterMap => _filterSession.ByteMap;

    private bool IsByteFilterSnapshotCompatible(LogFilterSession.FilterSnapshot snapshot)
        => snapshot.ByteMap is { } map && _session.ReadableSnapshot is { } current &&
            map.Snapshot.Generation.IsKnown && map.Snapshot.Generation == current.Generation &&
            map.Snapshot.Encoding == current.Encoding && map.Snapshot.PreambleLength == current.PreambleLength &&
            map.Snapshot.RawLength <= current.RawLength && map.EvaluatedEnd <= current.DecodableEnd &&
            snapshot.GenerationEvidence.Correlation == FileGenerationCorrelation.Current &&
            string.Equals(snapshot.CorrelatedTabInstanceId, TabInstanceId, StringComparison.Ordinal) &&
            snapshot.CorrelatedSearchContentVersion == SearchContentVersion;

    private async Task<bool> TryCommitByteFilterSnapshotAsync(LogFilterSession.FilterSnapshot snapshot, CancellationToken ct,
        long? restoreVersion = null)
    {
        if (snapshot is { ByteMap: { } map, FilterRequest: { } predicate, IsTailEvaluationPaused: false } &&
            _session.ReadableSnapshot is { } current && map.EvaluatedEnd < current.DecodableEnd && IsByteFilterSnapshotCompatible(snapshot))
        {
            try
            {
                var evaluator = _byteFilterEvaluator ??= new SearchService();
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
            return await InvokeOnUiAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (!IsByteFilterSnapshotCompatible(snapshot) || IsShutdownOrDisposed ||
                    !snapshot.IsTailEvaluationPaused && snapshot.ByteMap!.EvaluatedEnd != _session.ReadableSnapshot?.DecodableEnd ||
                    restoreVersion is { } version && Volatile.Read(ref _filterMutationVersion) != version)
                    return false;

                if (!IsFilterActive && _viewportService.ByteWindow != null)
                    _unfilteredByteOffset = _viewportService.ByteViewportOffset;
                _viewportService.DeferViewportUpdates();
                _filterSession.RestoreSnapshot(snapshot, TotalLines);
                Interlocked.Increment(ref _filterMutationVersion);
                _waitForRestoredFilter = false;
                _pendingByteFilterRank = null;
                ResetHorizontalContentMinWidth();
                ResetSelection();
                RaiseFilterPropertiesChanged();
                NotifyByteViewportChanged();
                OnPropertyChanged(nameof(PreviewStatusText));
                return true;
            }).ConfigureAwait(false);
        }
        finally
        {
            _filterMutationGate.Release();
        }
    }

    private async Task<bool> AdvanceActiveByteFilterAsync(ByteSnapshotAdvance update, CancellationToken ct)
    {
        if (_filterSession.CaptureSnapshot() is not { ByteMap: { } previous, FilterRequest: { } predicate, IsTailEvaluationPaused: false } ||
            previous.EvaluatedEnd >= update.Current.DecodableEnd || !_session.HasReadableFile)
            return false;

        var session = _session;
        var evaluator = _byteFilterEvaluator ??= new SearchService();
        var priorRank = _viewportService.ByteDisplayRank;
        try
        {
            var result = await session.ReadByteSourceAsync((source, token) =>
                evaluator.AdvanceByteFilterAsync(source, FilePath, predicate, previous, token), ct);
            if (result.ByteMap is not { } next || result.Error != null)
                throw new IOException(result.Error ?? "The filtered display map could not advance.");
            if (!ReferenceEquals(session, _session) || IsShutdownOrDisposed || _session.ReadableSnapshot != update.Current ||
                !_filterSession.ReplaceByteMap(previous, next, result.HasParseableTimestamps))
                return false;

            _pendingByteFilterRank = priorRank;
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
        if (saved.FilterRequest is not { } predicate || !IsOpenReady || IsShutdownOrDisposed)
            return null;
        var generation = SearchContentVersion;
        var request = predicate.Clone();
        request.UseByteLocations = true;
        request.ByteFilterExcludeMatches = saved.LineSetMode == FilterLineSetMode.ExcludeMatching;
        var result = await new SearchService().FilterFileAsync(FilePath, request, EffectiveEncoding, ct).ConfigureAwait(false);
        if (result.ByteMap is not { } map || result.Error != null || SearchContentVersion != generation)
            return null;
        return new LogFilterSession.FilterSnapshot
        {
            ByteMap = map,
            MatchingLineNumbers = [],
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
