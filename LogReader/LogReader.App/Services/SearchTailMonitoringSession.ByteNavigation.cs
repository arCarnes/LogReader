namespace LogReader.App.Services;

using System.IO;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal readonly record struct ByteSearchCursor(ByteLogSnapshot Snapshot, long CommittedEnd, long? LastOrdinal,
    ByteLineBounds? LastRow, bool LastRowWasRetained)
{
    internal static ByteSearchCursor AtEnd(ByteLogSnapshot snapshot)
        => new(snapshot, snapshot.DecodableEnd, null, null, false);
}

internal sealed partial class SearchTailMonitoringSession
{
    private async Task<TailTrackerProcessOutcome> ProcessByteTrackerAsync(TailSearchTracker tracker)
    {
        var tab = tracker.Tab;
        var session = tab.ActiveSession;
        if (tab.IsLoading || session.ReadableSnapshot is not { } snapshot)
            return TailTrackerProcessOutcome.NoWork;

        if (HasTailTrackerContinuityChanged(tracker) || tracker.SearchContentVersion != tab.SearchContentVersion ||
            tracker.ByteCursor is { } older && snapshot.RawLength < older.Snapshot.RawLength)
        {
            if (tracker.IsMonitoringTracker)
            {
                await StopMonitoringForTrackerAsync(tracker,
                    $"Monitoring stopped for {Path.GetFileName(tracker.FilePath)} because continuity with the searched file was lost.");
                return TailTrackerProcessOutcome.NoWork;
            }

            await ResetTrackerAsync(tracker);
            tracker.ByteCursor = ByteSearchCursor.AtEnd(snapshot);
            return TailTrackerProcessOutcome.NoWork;
        }

        tracker.ByteCursor ??= ByteSearchCursor.AtEnd(snapshot);
        var cursor = tracker.ByteCursor.Value;
        if (cursor.CommittedEnd >= snapshot.DecodableEnd)
            return TailTrackerProcessOutcome.NoWork;
        if (_sink!.GetFilterSnapshot(tracker.FilePath) is { ByteMap: { } filter } filterState &&
            filter.EvaluatedEnd < snapshot.DecodableEnd)
            return filterState.IsTailEvaluationPaused ? TailTrackerProcessOutcome.NoWork : TailTrackerProcessOutcome.RetryPendingRange;
        if (_searchService is not SearchService byteSearcher)
            throw new InvalidOperationException("The search provider does not support byte tail ranges.");

        var request = _sink!.CreateRequest(tracker.FilePath, 1, long.MaxValue);
        var contentVersion = tracker.SearchContentVersion;
        ByteTailBatch batch;
        try
        {
            batch = await session.ReadByteSourceAsync(async (source, ct) =>
            {
                var current = source.Snapshot;
                if (current.Generation != cursor.Snapshot.Generation || current.Encoding != cursor.Snapshot.Encoding ||
                    current.PreambleLength != cursor.Snapshot.PreambleLength || current.RawLength < cursor.Snapshot.RawLength ||
                    session.SearchContentVersion != contentVersion)
                    throw new IOException("The log changed while preparing its appended search range.");

                var start = await ByteTailBoundaryReader.FindAsync(source, cursor.CommittedEnd, cursor.LastRow, ct).ConfigureAwait(false);
                var retainedBefore = tracker.RetainedHitCount - (start.ReplaysPreviousRow && cursor.LastRowWasRetained ? 1 : 0);
                var remaining = request.MaxHitsPerFile is { } maximum ? Math.Max(0, maximum - retainedBefore) : (int?)null;
                request.MaxHitsPerFile = remaining;
                request.ContinueEvaluatingAfterHitLimit = true;
                var firstOrdinal = cursor.LastOrdinal is { } lastOrdinal
                    ? checked(lastOrdinal + (start.ReplaysPreviousRow ? 0 : 1)) : (long?)null;
                var result = await byteSearcher.SearchByteRangeAsync(source, tracker.FilePath, request, start.Offset, firstOrdinal,
                    TailSearchRangeChunkLineCount, ct).ConfigureAwait(false);
                if (result.Error != null)
                    return new ByteTailBatch(result, cursor, tracker.RetainedHitCount);

                if (start.ReplaysPreviousRow)
                    result.ReplayedByteOffset = start.Offset;
                if (remaining.HasValue && result.Hits.Count >= remaining.Value)
                    result.HitLimitExceeded = true;
                var committed = result.EvaluatedThroughByte ?? cursor.CommittedEnd;
                var last = result.LastEvaluatedByteLine;
                var next = new ByteSearchCursor(current, committed, result.EvaluatedThroughLine ?? cursor.LastOrdinal,
                    last ?? cursor.LastRow, last is { } row ? result.Hits.Any(hit => hit.SourceBounds?.Start == row.Start) : cursor.LastRowWasRetained);
                return new(result, next, checked(retainedBefore + result.Hits.Count));
            }, Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            batch = new(new SearchResult { FilePath = tracker.FilePath, Error = ex.Message }, cursor, tracker.RetainedHitCount);
        }

        await WaitForPendingDecisionAsync();
        if (!IsActive || !ReferenceEquals(tab.ActiveSession, session) || tab.SearchContentVersion != contentVersion ||
            HasTailTrackerContinuityChanged(tracker))
            return TailTrackerProcessOutcome.NoWork;
        if (batch.Result.Error != null)
        {
            await ApplyResultAsync(batch.Result, tracker);
            return TailTrackerProcessOutcome.RetryPendingRange;
        }

        await ApplyResultAsync(batch.Result, tracker, batch.Cursor);
        tracker.ByteCursor = batch.Cursor;
        tracker.LastProcessedLine = batch.Cursor.LastOrdinal ?? 0;
        tracker.RetainedHitCount = batch.Retained;
        return tab.ActiveSession.ReadableSnapshot?.DecodableEnd > batch.Cursor.CommittedEnd
            ? TailTrackerProcessOutcome.ContinuePendingRange : TailTrackerProcessOutcome.Success;
    }

    private readonly record struct ByteTailBatch(SearchResult Result, ByteSearchCursor Cursor, int Retained);
}
