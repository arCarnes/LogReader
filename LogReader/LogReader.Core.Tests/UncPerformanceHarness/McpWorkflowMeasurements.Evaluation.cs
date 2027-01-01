namespace LogReader.Core.Tests.UncPerformance;

using System.Text;
using System.Text.Json;
using LogReader.Core.Models;

internal static partial class McpWorkflowMeasurements
{
    private const string LogPrefix = "2026-12-16 10:10:10 INFO normal message ";
    private const string LowerBound = "2026-12-16 00:00:00";
    private const int MiB = 1024 * 1024;

    private sealed record EvaluationFixture(string Label, int Size, int Width, int HitInterval = 0)
    {
        public int Lines => Size / Width;
        public string Line(int number) => (HitInterval > 0 && number % HitInterval == 0
            ? LogPrefix + "needle" : LogPrefix).PadRight(Width - 1, 'x');

        public async Task WriteAsync(string path, CancellationToken ct)
        {
            var blockLines = HitInterval == 0 ? MiB / Width : HitInterval;
            var block = Encoding.ASCII.GetBytes(string.Concat(
                Enumerable.Range(1, blockLines).Select(number => Line(number) + '\n')));
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            for (var offset = 0; offset < Size; offset += block.Length)
                await stream.WriteAsync(block, ct);
        }
    }

    private static IReadOnlyList<EvaluationFixture> EvaluationFixtures { get; } =
    [
        new("evaluation-short", 16 * MiB, 128),
        new("evaluation-wide", 16 * MiB, 2048),
        new("evaluation-large", 128 * MiB, 128, 16_384),
        new("evaluation-context", 32 * MiB, 1024, 8)
    ];

    internal static async Task<FixtureManifest> AddEvaluationFixturesAsync(string root, FixtureManifest manifest,
        CancellationToken ct)
    {
        var files = manifest.Files.ToList();
        foreach (var fixture in EvaluationFixtures)
        {
            var path = FixtureStore.RequireDescendant(root, Path.Combine(root, "Data", fixture.Label + ".log"));
            await fixture.WriteAsync(path, ct);
            files.Add(await FixtureStore.CaptureAsync(fixture.Label, path, FileEncoding.Utf8, true, ct));
        }
        var result = manifest with { Recipe = "mcp-evaluation-v1", Files = files };
        await File.WriteAllTextAsync(Path.Combine(root, "manifest.private.json"),
            JsonSerializer.Serialize(result, FixtureStore.Json), ct);
        return result;
    }

    private static async Task MeasureEvaluationAsync(McpMeasurementClient client, FixtureFile file,
        List<Sample> samples, CancellationToken ct, string? selectedOperation)
    {
        var fixture = EvaluationFixtures.Single(recipe => recipe.Label == file.Label);
        if (file.Bytes != fixture.Size)
            throw new InvalidOperationException("MCP evaluation fixture size differs from the recipe.");
        var operations = fixture.Label switch
        {
            "evaluation-large" => new[] { "sparse-count", "sparse-search", "dated-count" },
            "evaluation-context" => new[] { "context-search" },
            _ => new[] { "absent-search", "absent-count", "dated-count", "dense-count", "regex-count" }
        };

        await FixtureStore.VerifyAsync(file, true, ct);
        foreach (var operation in operations)
        {
            if (selectedOperation != null && operation != selectedOperation)
                continue;
            Stage = fixture.Label + "/" + operation;
            var warm = await QueryAsync(operation);
            var measured = await QueryAsync(operation);
            if (warm.ExactResultSha256 != measured.ExactResultSha256)
                throw new InvalidOperationException("MCP evaluation warm and measured results differ.");
            samples.Add(measured);
        }
        await FixtureStore.VerifyAsync(file, true, ct);

        async Task<Sample> QueryAsync(string operation)
        {
            var search = operation.EndsWith("-search", StringComparison.Ordinal);
            var context = operation == "context-search";
            var dated = operation == "dated-count";
            var regex = operation == "regex-count";
            var sparse = context || operation.StartsWith("sparse-", StringComparison.Ordinal);
            var all = regex || operation == "dense-count";
            var expected = sparse ? fixture.Lines / fixture.HitInterval : all ? fixture.Lines : 0;
            var query = sparse ? "needle" : regex ? "norm[a]l" : all ? "normal" : "absent";
            var calls = 0;
            var hits = 0;
            var elapsed = 0.0;
            var firstPage = 0.0;
            long bytes = 0, wireBytes = 0, working = 0, privateBytes = 0;
            string? cursor = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                var response = cursor == null
                    ? await client.CallAsync(search ? "search_disk_logs" : "count_disk_logs", new
                    {
                        targets = new[] { new { kind = "logFile", id = file.Label } },
                        query, useRegex = regex, startTimestamp = dated ? LowerBound : null,
                        includeContextBefore = context ? (int?)2 : null, includeContextAfter = context ? (int?)2 : null,
                        maxTotalHits = context ? (int?)32 : null, maxExcerptCharacters = search ? (int?)4096 : null,
                        includeStatistics = true
                    }, ct)
                    : await client.CallAsync(search ? "continue_disk_search" : "continue_disk_count",
                        new { cursor, includeStatistics = true }, ct);
                if (++calls == 1)
                    firstPage = response.Milliseconds;
                elapsed += response.Milliseconds;
                wireBytes += response.WireBytes;
                working = Math.Max(working, response.WorkingSetBytes);
                privateBytes = Math.Max(privateBytes, response.PrivateBytes);
                var result = response.Result;
                bytes += result.GetProperty("statistics").GetProperty("bytesEvaluated").GetInt64();
                if (response.Envelope.GetProperty("issues").GetArrayLength() != 0 ||
                    result.GetProperty("failedFileCount").GetInt32() != 0)
                    throw new InvalidOperationException("MCP evaluation returned file or request issues.");
                if (search)
                    foreach (var record in result.GetProperty("files").EnumerateArray())
                    {
                        var actualContext = record.GetProperty("excerpts").EnumerateArray()
                            .SelectMany(excerpt => excerpt.GetProperty("lines").EnumerateArray())
                            .ToDictionary(line => line.GetProperty("lineNumber").GetInt32());
                        var expectedContext = 0;
                        foreach (var hit in record.GetProperty("hits").EnumerateArray())
                        {
                            var number = sparse ? ++hits * fixture.HitInterval : 0;
                            if (number == 0 || number > fixture.Lines ||
                                hit.GetProperty("lineNumber").GetInt32() != number ||
                                hit.GetProperty("matchStart").GetInt32() != LogPrefix.Length ||
                                hit.GetProperty("matchLength").GetInt32() != query.Length)
                                throw new InvalidOperationException("MCP evaluation hit differs from the recipe.");
                            var radius = context ? 2 : 0;
                            for (var line = number - radius; line <= Math.Min(number + radius, fixture.Lines); line++)
                            {
                                expectedContext++;
                                if (!actualContext.TryGetValue(line, out var actual) ||
                                    actual.GetProperty("text").GetString() != fixture.Line(line))
                                    throw new InvalidOperationException("MCP evaluation excerpt differs from the recipe.");
                            }
                        }
                        if (actualContext.Count != expectedContext)
                            throw new InvalidOperationException("MCP evaluation returned extra excerpt lines.");
                    }
                cursor = response.Cursor;
                if (cursor != null && (!seen.Add(cursor) || calls >= 1024))
                    throw new InvalidOperationException("MCP evaluation did not converge.");
                if (cursor == null)
                {
                    var coverage = result.GetProperty("timestampCoverage");
                    if (!result.GetProperty("countExact").GetBoolean() ||
                        !result.GetProperty("searchFinished").GetBoolean() ||
                        result.GetProperty("matchingLineCount").GetInt64() != expected ||
                        result.GetProperty("matchOccurrenceCount").GetInt64() != expected ||
                        (search && hits != expected) || bytes != fixture.Size ||
                        coverage.GetProperty("evaluatedLineCount").GetInt64() != fixture.Lines ||
                        coverage.GetProperty("missingOrIncompatibleTimestampCount").GetInt64() != 0 ||
                        coverage.GetProperty("outsideTimeRangeCount").GetInt64() != 0 ||
                        coverage.GetProperty("timestampEvaluationPerformed").GetBoolean() != dated)
                        throw new InvalidOperationException("MCP evaluation totals or coverage differ from the recipe.");
                }
            } while (cursor != null);

            var exact = Hash(Encoding.UTF8.GetBytes(FormattableString.Invariant(
                $"{file.Sha256}:{operation}:{expected}:{hits}:{bytes}")));
            return new Sample(file.Label, operation, 1, file.Bytes, elapsed, expected, exact, calls, wireBytes,
                null, null, working, privateBytes, [], bytes, FirstPageMilliseconds: firstPage);
        }
    }
}
