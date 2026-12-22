namespace LogReader.Infrastructure.Services;

using LogReader.Core;
using LogReader.Core.Models;

public partial class SearchService
{
    private static async Task ScanByteSearchFileAsync(SearchResult result, string filePath, SearchRequest request, FileEncoding encoding,
        TimestampRange timestampRange, LineScopeMatcher? lineScope, PreparedMatcher? matcher, CancellationToken ct)
    {
        var diagnostics = BaselineIoDiagnostics.Current;
        using var work = diagnostics?.StartWork("byteSearchScan");
        diagnostics?.Record("byteSearchScanAttempt", filePath);
        await using var file = await ByteLogFile.OpenAsync(filePath, encoding, revision: 0, ct, sequential: true).ConfigureAwait(false);
        await EvaluateByteSearchAsync(file, result, request, timestampRange, lineScope, matcher, file.Snapshot.PreambleLength,
            firstOrdinal: 1, request.EndLineNumber.GetValueOrDefault(long.MaxValue), ct).ConfigureAwait(false);
        if (result.EvaluatedThroughByte == file.Snapshot.DecodableEnd && result.IsEvaluationComplete)
            diagnostics?.Record("byteSearchScanCompleted", filePath);
    }

    internal async Task<SearchResult> SearchByteRangeAsync(IByteLogSource file, string filePath, SearchRequest request,
        long start, long? firstOrdinal, int maximumRows, CancellationToken ct)
    {
        var result = new SearchResult { FilePath = filePath };
        if (!TimestampParser.TryBuildRange(request.FromTimestamp, request.ToTimestamp, out var timestampRange, out var rangeError))
        {
            result.Error = rangeError;
            return result;
        }
        var matcher = IsTimeOnlyFilterApply(request) ? null : GetPreparedMatcher(request, ct);
        if (matcher?.Error is { } matcherError)
        {
            result.Error = matcherError;
            return result;
        }
        await EvaluateByteSearchAsync(file, result, request, timestampRange, lineScope: null, matcher, start,
            firstOrdinal, maximumRows, ct).ConfigureAwait(false);
        return result;
    }

    private static async Task EvaluateByteSearchAsync(IByteLogSource file, SearchResult result, SearchRequest request,
        TimestampRange timestampRange, LineScopeMatcher? lineScope, PreparedMatcher? matcher, long start, long? firstOrdinal,
        long maximumRows, CancellationToken ct)
    {
        var snapshot = file.Snapshot;
        var progress = request.ResultCheckpoint is { } checkpoint ? new ScanProgress(checkpoint, result) : null;
        var literalOnly = matcher is { IsLiteral: true } && !timestampRange.HasBounds && request.TimestampAggregation == null;
        result.EvaluatedThroughLine = firstOrdinal - 1;
        var evaluated = maximumRows > 0
            ? request.ByteFilterMaps.TryGetValue(result.FilePath, out var map)
                ? await EvaluateFilteredByteSearchAsync(file, map, result, start, maximumRows, Evaluate, progress, ct).ConfigureAwait(false)
                : await ByteSequentialTextScan.ReadAsync(file, start, firstOrdinal, maximumRows, Evaluate,
                    progress == null ? null : () => progress.Due, progress == null ? null : progress.ReportAsync, ct).ConfigureAwait(false)
            : new ByteScanProgress(0, 0, start, 0, snapshot.DecodableEnd == start);

        result.IsEvaluationComplete = !result.HitLimitExceeded || request.ContinueEvaluatingAfterHitLimit;
        result.ByteSnapshot = request.ByteFilterMaps.TryGetValue(result.FilePath, out var filtered) ? filtered.Snapshot : snapshot;
        result.EvaluatedThroughByte = evaluated.LastCommittedPosition;
        result.ResolvedEncoding = snapshot.Encoding;
        result.ScannedFileSize = snapshot.RawLength;
        result.GenerationEvidence = snapshot.Generation.IsKnown
            ? new(snapshot.Generation, FileGenerationCorrelation.Current)
            : FileScanGenerationEvidence.Unknown;
        bool Evaluate(ByteLineBounds bounds, long? ordinal, ReadOnlySpan<char> text)
        {
            var number = ordinal ?? 0;
            result.EvaluatedThroughLine = ordinal;
            result.LastEvaluatedByteLine = bounds;
            if (ordinal.HasValue && !InScope(request, lineScope, number))
                return true;

            var before = result.Hits.Count;
            if (literalOnly)
            {
                var first = matcher!.FindLiteral(text);
                if (first >= 0)
                    AddLiteralHits(result, request, matcher, number, text.ToString(), first, null);
            }
            else
                EvaluateSearchLine(result, request, matcher, timestampRange, number, text.ToString());

            if (result.Hits.Count > before)
                result.Hits[^1].SourceBounds = bounds;
            return !result.HitLimitExceeded || request.ContinueEvaluatingAfterHitLimit;
        }
    }

    private static async Task<ByteScanProgress> EvaluateFilteredByteSearchAsync(IByteLogSource file, ByteFilterMap map,
        SearchResult result, long start, long maximumRows, ByteSequentialTextScan.RowHandler evaluate, ScanProgress? progress,
        CancellationToken ct)
    {
        var snapshot = file.Snapshot;
        if (snapshot.Generation != map.Snapshot.Generation || snapshot.Encoding != map.Snapshot.Encoding ||
            snapshot.PreambleLength != map.Snapshot.PreambleLength || snapshot.DecodableEnd < map.EvaluatedEnd || start > map.EvaluatedEnd)
            throw new IOException("The filtered search scope belongs to a different or incomplete file extent.");

        var bytesRead = 0L;
        var lastCommitted = start;
        var consumed = 0L;
        var keepReading = true;
        foreach (var block in map.Blocks)
        {
            if (block.End <= start)
                continue;
            ct.ThrowIfCancellationRequested();
            if (progress?.Due == true)
                await progress.ReportAsync(ct).ConfigureAwait(false);
            if (block.VisibleRows == 0)
            {
                lastCommitted = block.End;
                result.EvaluatedThroughLine = checked(block.FirstOrdinal + block.PhysicalRows - 1);
                result.LastEvaluatedByteLine = lastCommitted == map.EvaluatedEnd ? map.LastRow : null;
                continue;
            }

            var scanned = await ByteSequentialTextScan.ReadAsync(new StagedByteExtent(file, block.End), block.Start,
                block.FirstOrdinal, block.PhysicalRows, Visit, progress == null ? null : () => progress.Due,
                progress == null ? null : progress.ReportAsync, ct).ConfigureAwait(false);
            bytesRead = checked(bytesRead + scanned.BytesFetched);
            if (!keepReading)
                break;

            bool Visit(ByteLineBounds bounds, long? ordinal, ReadOnlySpan<char> text)
            {
                if (bounds.Start < start)
                    return true;
                var number = ordinal!.Value;
                lastCommitted = bounds.NextStart;
                result.EvaluatedThroughLine = number;
                result.LastEvaluatedByteLine = bounds;
                consumed++;
                keepReading = (!block.IncludesIndex(checked((int)(number - block.FirstOrdinal))) || evaluate(bounds, number, text)) &&
                    consumed < maximumRows;
                return keepReading;
            }
        }
        await file.ValidateAsync(ct).ConfigureAwait(false);
        return new(bytesRead, lastCommitted - start, lastCommitted, consumed, lastCommitted == map.EvaluatedEnd);
    }
}
