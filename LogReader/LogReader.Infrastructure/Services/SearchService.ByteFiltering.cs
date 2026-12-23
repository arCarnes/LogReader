namespace LogReader.Infrastructure.Services;

using LogReader.Core;
using LogReader.Core.Models;

public partial class SearchService
{
    private const int FilterMapMaximumBytes = 8 * 1024 * 1024;

    private static async Task ScanByteFilterFileAsync(FilterResult result, string filePath, SearchRequest request, FileEncoding encoding,
        TimestampRange timestampRange, LineScopeMatcher? lineScope, PreparedMatcher? matcher, CancellationToken ct)
    {
        var diagnostics = BaselineIoDiagnostics.Current;
        using var work = diagnostics?.StartWork("byteFilterScan");
        await using var file = await ByteLogFile.OpenAsync(filePath, encoding, revision: 0, ct, sequential: true).ConfigureAwait(false);
        await EvaluateByteFilterMapAsync(file, result, request, timestampRange, lineScope, matcher, previous: null, ct)
            .ConfigureAwait(false);
        diagnostics?.Record("byteFilterScanCompleted", filePath);
    }

    async Task<FilterResult> IByteSearchService.AdvanceByteFilterAsync(IByteLogSource file, string filePath, SearchRequest request,
        ByteFilterMap previous, CancellationToken ct)
    {
        var result = new FilterResult { FilePath = filePath };
        if (!TimestampParser.TryBuildRange(request.FromTimestamp, request.ToTimestamp, out var timestampRange, out var error))
        {
            result.Error = error;
            return result;
        }
        var matcher = IsTimeOnlyFilterApply(request) ? null : GetPreparedMatcher(request, ct);
        if (matcher?.Error is { } matcherError)
        {
            result.Error = matcherError;
            return result;
        }
        await EvaluateByteFilterMapAsync(file, result, request, timestampRange, GetLineScope(filePath, request), matcher, previous, ct)
            .ConfigureAwait(false);
        return result;
    }

    private static async Task EvaluateByteFilterMapAsync(IByteLogSource file, FilterResult result, SearchRequest request,
        TimestampRange timestampRange, LineScopeMatcher? lineScope, PreparedMatcher? matcher, ByteFilterMap? previous, CancellationToken ct)
    {
        var snapshot = file.Snapshot;
        var map = new ByteFilterMap.Builder(snapshot, FilterMapMaximumBytes, previous);
        await ByteSequentialTextScan.ReadAsync(file, map.Start, map.FirstOrdinal, long.MaxValue, Evaluate, shouldPause: null,
            pause: null, ct).ConfigureAwait(false);
        result.ByteMap = map.Build();
        result.GenerationEvidence = snapshot.Generation.IsKnown
            ? new(snapshot.Generation, FileGenerationCorrelation.Current)
            : FileScanGenerationEvidence.Unknown;
        bool Evaluate(ByteLineBounds bounds, long? ordinal, ReadOnlySpan<char> text)
        {
            var number = ordinal!.Value;
            var matches = InScope(request, lineScope, number) && number <= request.EndLineNumber.GetValueOrDefault(long.MaxValue);
            if (matches && timestampRange.HasBounds)
            {
                matches = TimestampParser.TryParseFromLogLine(text.ToString(), out var timestamp);
                if (matches)
                {
                    result.HasParseableTimestamps = true;
                    matches = timestampRange.Contains(timestamp);
                }
            }
            if (matches && matcher != null)
                matches = matcher.IsMatch(text);
            map.Add(bounds, request.ByteFilterExcludeMatches ? !matches : matches);
            return true;
        }
    }
}
