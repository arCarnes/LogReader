namespace LogReader.Core.Tests.UncPerformance;

using System.Diagnostics;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal static class SparseReadMeasurements
{
    internal static async Task RunAsync(string manifest, string label, string output, CancellationToken ct)
    {
        var input = await ByteBaselineMeasurements.ReadInputsAsync(manifest, label, output, ct);
        if (input.Expected is not { WitnessLines.Length: > 0 } expected || !input.NumberedRows)
            throw new ByteBaselineValidationException("Use a numbered paired fixture from the byte-navigation matrix.");

        var file = input.File;
        var intervals = new List<BaselineIoDiagnostics.Interval>();
        using var diagnostics = new BaselineIoDiagnostics([file.Path]);
        using var cache = new IndexedLogSessionCache(new ChunkedLogReaderService(), new FileEncodingDetectionService());
        var witness = expected.WitnessLines[^1];
        var oracle = LargeLogFixtures.GetDump(witness);
        var range = new SparseExactLineRequest(false, witness + 1L, 0, 1);

        var cold = await MeasureAsync("cold-count-and-start-range", range);
        var warm = await MeasureAsync("warm-start-range", range);
        var end = await MeasureAsync("warm-end-range", new(true, 1, 0, 1));
        if (cold.Result.TotalLineCount != expected.Lines || !cold.Result.Lines.SequenceEqual(warm.Result.Lines) ||
            cold.Result.Lines is not [{ IsTruncated: false } line] || line.LineNumber != witness || line.Text != oracle ||
            end.Result.Lines is not [{ IsTruncated: false } final] || final.LineNumber != expected.Lines - 1 ||
            final.Text != LargeLogFixtures.UnfinishedLine)
            throw new ByteBaselineValidationException("An exact read disagreed with the generated fixture rows or total count.");

        if (!intervals[0].Events.Any(item => item.Operation == "sparseCountCompleted") ||
            intervals.Skip(1).Any(interval => interval.Reads.Any(read => read.Operation is "sparseCountRead" or "sparseRangeBounds")) ||
            cache.GetSnapshot().MappedLineOffsets != 0)
            throw new ByteBaselineValidationException("The cold count or warm row bounds did not follow the sparse reuse path.");

        await input.VerifyAsync(ct);
        await ByteBaselineMeasurements.WriteReportAsync(input.Report, file, "mcp-sparse-physical-read", manifest,
            typeof(SparseReadMeasurements).Assembly, new { coldMilliseconds = cold.Elapsed, warmMilliseconds = warm.Elapsed,
                warmEndMilliseconds = end.Elapsed, cold.Result.TotalLineCount }, intervals, ct, typeof(IndexedLogSessionCache).Assembly);

        async Task<(SparseExactLineResult Result, double Elapsed)> MeasureAsync(string milestone, SparseExactLineRequest query)
        {
            var clock = Stopwatch.StartNew();
            using var lease = cache.Acquire(file.Path);
            var result = await lease.ReadSparseExactAsync(query, maximumPerLine: 16_000, maximumTotal: 16_000, ct);
            var elapsed = clock.Elapsed.TotalMilliseconds;
            intervals.Add(diagnostics.TakeInterval(milestone, elapsed));
            return (result, elapsed);
        }
    }
}
