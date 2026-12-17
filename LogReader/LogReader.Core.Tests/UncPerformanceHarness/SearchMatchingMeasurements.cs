namespace LogReader.Core.Tests.UncPerformance;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal static class SearchMatchingMeasurements
{
    internal sealed record Workload(string Label, int Lines, int Width, int HitInterval = 0,
        bool MixedWidths = false, bool Timed = false, bool MixedTimes = false, bool Regex = false,
        bool Repeated = false);

    internal static readonly Workload[] Workloads =
    [
        new("short-miss", 2_097_152, 64),
        new("long-miss", 131_072, 1024),
        new("mixed-sparse", 468_942, 132, 137, MixedWidths: true),
        new("dense-repeated", 131_072, 64, 1, Repeated: true),
        new("regex", 131_072, 64, 137, Regex: true),
        new("time-miss", 524_288, 64, Timed: true),
        new("time-sparse", 524_288, 64, 256, Timed: true),
        new("time-mixed", 131_072, 64, 137, Timed: true, MixedTimes: true),
        new("time-dense", 65_536, 64, 1, Timed: true)
    ];

    internal sealed record Sample(string Label, long Bytes, string FixtureSha256, double Milliseconds,
        long AllocatedBytes, long MatchingLines, long Occurrences, string ExactResultSha256);

    internal static async Task RunAsync(string output, CancellationToken ct)
    {
        output = FixtureStore.RequireLocalPath(output);
        var root = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(root);
        await using var report = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        // Exercise every matcher before timing any workload. The baseline also warms the
        // regex iterator on literal misses, whereas the literal fast path bypasses it.
        const int warmupPasses = 3;
        for (var pass = 0; pass < warmupPasses; pass++)
            foreach (var workload in Workloads)
                await MeasureAsync(root, workload, ct);

        var samples = new List<Sample>();
        foreach (var workload in Workloads)
        {
            await MeasureAsync(root, workload with { Lines = 16_384 }, ct);
            samples.Add(await MeasureAsync(root, workload, ct, collectBeforeTiming: true));
        }

        await JsonSerializer.SerializeAsync(report, new
        {
            recipe = "search-matching-v4", warmupPasses, utc = DateTime.UtcNow,
            artifacts = new[] { typeof(SearchRequest), typeof(SearchService), typeof(SearchMatchingMeasurements) }
                .Select(type => new
                {
                    name = type.Assembly.GetName().Name,
                    sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(type.Assembly.Location)))
                }),
            samples
        }, FixtureStore.Json, ct);
    }

    internal static async Task<Sample> MeasureAsync(string root, Workload workload, CancellationToken ct,
        bool collectBeforeTiming = false)
    {
        var path = Path.Combine(root, $"search-{Guid.NewGuid():N}.log");
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete,
            1024 * 1024, FileOptions.DeleteOnClose);
        var expected = Generate(file, workload, ct);
        file.Flush();
        var fixture = await FixtureStore.CaptureAsync(workload.Label, path, FileEncoding.Utf8, true, ct);
        var request = new SearchRequest
        {
            Query = workload.Regex ? "w.rn" : "warn",
            IsRegex = workload.Regex,
            FromTimestamp = workload.MixedTimes ? "12:00" : workload.Timed ? "2026-12-15T12:00:00Z" : null,
            MaxHitsPerFile = SampleLimit,
            ContinueEvaluatingAfterHitLimit = true
        };
        var service = new SearchService();
        if (collectBeforeTiming)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        var before = GC.GetTotalAllocatedBytes(true);
        var start = Stopwatch.GetTimestamp();
        var result = await service.SearchFileAsync(path, request, fixture.Encoding, ct);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var allocated = GC.GetTotalAllocatedBytes(true) - before;

        var digest = Digest(result);
        if (digest != Digest(expected) || result.FilePath != path || result.EvaluatedThroughLine != workload.Lines ||
            result.FileChangedDuringOrAfterScan || result.ScannedFileSize != fixture.Bytes ||
            result.ScannedLastWriteTimeUtc.Ticks != fixture.WriteTicks ||
            result.GenerationEvidence != new FileScanGenerationEvidence(fixture.Identity, FileGenerationCorrelation.Current))
            throw new InvalidDataException($"Unexpected search results for {workload.Label}.");

        return new(workload.Label, fixture.Bytes, fixture.Sha256, elapsed.TotalMilliseconds, allocated,
            result.MatchingLineCount, result.MatchOccurrenceCount, digest);
    }

    // Bound dense samples while still counting every occurrence through EOF.
    private const int SampleLimit = 4096;

    private static string Digest(SearchResult result)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            result.Hits, result.Error, result.HasParseableTimestamps, result.HitLimitExceeded,
            result.MatchingLineCount, result.MatchOccurrenceCount, result.TimestampBucketCounts,
            result.UnbucketedMatchingLineCount, result.UnbucketedMatchOccurrenceCount,
            result.IsEvaluationComplete, result.WasCancelled, result.EvaluatedThroughLine
        })));

    private static SearchResult Generate(Stream stream, Workload workload, CancellationToken ct)
    {
        var expected = new SearchResult { IsEvaluationComplete = true, EvaluatedThroughLine = workload.Lines };
        var rows = new Dictionary<(int Width, string Prefix, bool Hit), (string Text, byte[] Bytes)>();
        for (var i = 0; i < workload.Lines; i++)
        {
            ct.ThrowIfCancellationRequested();
            var width = workload.MixedWidths && i % 64 == 0 ? 10_002 : workload.Width;
            var hit = workload.HitInterval > 0 && i % workload.HitInterval == 0;
            var missing = workload.MixedTimes && i % 3 == 0;
            var early = workload.MixedTimes && i % 5 == 0;
            var prefix = !workload.Timed ? "" : missing ? "invalid " :
                early ? "11:59:59 " : "2026-12-15T12:00:00Z ";
            if (!rows.TryGetValue((width, prefix, hit), out var row))
            {
                var text = (prefix + (hit ? workload.Repeated ? "WARN WARN" : "WARN" : "INFO")).PadRight(width - 2);
                rows.Add((width, prefix, hit), row = (text, Encoding.UTF8.GetBytes(text + "\r\n")));
            }
            stream.Write(row.Bytes);
            if (workload.Timed && !missing)
                expected.HasParseableTimestamps = true;
            if (!hit || missing || early)
                continue;

            expected.MatchingLineCount++;
            expected.MatchOccurrenceCount += workload.Repeated ? 2 : 1;
            if (expected.Hits.Count >= SampleLimit)
            {
                expected.HitLimitExceeded = true;
                continue;
            }
            var start = prefix.Length;
            var sample = new SearchHit
            {
                LineNumber = i + 1, LineText = row.Text,
                MatchStart = start, OriginalMatchStart = start, MatchLength = 4, OriginalMatchLength = 4,
                Matches = [SpanAt(start)]
            };
            if (workload.Repeated)
                sample.Matches.Add(SpanAt(start + 5));
            expected.Hits.Add(sample);
        }
        return expected;

        static SearchMatchSpan SpanAt(int start) => new()
        {
            MatchStart = start, OriginalMatchStart = start, MatchLength = 4, OriginalMatchLength = 4
        };
    }
}
