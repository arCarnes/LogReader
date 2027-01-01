namespace LogReader.Core.Tests;

using System.Text;
using System.Text.Json;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

public sealed partial class HeadlessLogQueryBackendTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SparseReadMatchesIndexedOracleAndAmortizesExactCount(bool utf16)
    {
        var path = Path.Combine(_testDirectory, "sparse-ranges.log");
        var codec = utf16 ? (Encoding)new UnicodeEncoding(true, true) : new UTF8Encoding(true);
        var body = "long 😀 " + new string('x', 20_000) + "\r\n" +
            string.Concat(Enumerable.Range(1, 8500).Select(i => $"{i:D5} field\n")) + "last\0field\r";
        await File.WriteAllTextAsync(path, body, codec);
        var snapshot = CreateSnapshot(("file", path));
        var fromStart = new LogReadLinesQuery { FileId = "file", StartLine = 1, Count = 2 };
        var fromEnd = new LogReadLinesQuery { FileId = "file", Anchor = "end", Count = 3, Offset = 1 };
        var outOfRange = new LogReadLinesQuery { FileId = "file", Anchor = "end", Count = 3, Offset = 99999 };
        LogReadLinesResult expectedStart, expectedEnd, expectedEmpty;
        using (var legacy = CreateBackend(snapshot))
        {
            expectedStart = (await legacy.ReadLogLinesAsync(fromStart)).Result!;
            expectedEnd = (await legacy.ReadLogLinesAsync(fromEnd)).Result!;
            expectedEmpty = (await legacy.ReadLogLinesAsync(outOfRange)).Result!;
        }

        var cache = CreateCache(maximumOffsets: 40);
        using var candidate = CreateBackend(snapshot, cache: cache, useSparseExactReads: true);
        using var reads = new BaselineIoDiagnostics([path]);
        var first = await candidate.ReadLogLinesAsync(fromStart);
        Assert.Equal(JsonSerializer.Serialize(expectedStart), JsonSerializer.Serialize(first.Result));
        var cold = reads.TakeInterval("cold", 0);
        Assert.Contains(cold.Events, entry => entry.Operation == "sparseCountCompleted" && entry.Count == 1);
        Assert.Equal(8_502, first.Result!.TotalLineCount);
        Assert.True(first.Result.File!.Lines[0].IsTruncated);

        var end = await candidate.ReadLogLinesAsync(fromEnd);
        Assert.Equal(JsonSerializer.Serialize(expectedEnd), JsonSerializer.Serialize(end.Result));
        var empty = await candidate.ReadLogLinesAsync(outOfRange);
        Assert.Equal(JsonSerializer.Serialize(expectedEmpty), JsonSerializer.Serialize(empty.Result));
        var warm = reads.TakeInterval("warm", 0);
        Assert.Equal(2, Assert.Single(warm.Events, entry => entry.Operation == "sparseCountReuse").Count);
        Assert.DoesNotContain(warm.Events, entry => entry.Operation.StartsWith("sparseCountCold", StringComparison.Ordinal));
        Assert.Empty(GetIndexFiles());
        Assert.Equal(0, cache.GetSnapshot().MappedLineOffsets);
        Assert.Equal(1, cache.GetSnapshot().RetainedSessions);

        await File.AppendAllTextAsync(path, "\npartial", codec);
        var appended = await candidate.ReadLogLinesAsync(new LogReadLinesQuery { FileId = "file", Anchor = "end", Count = 2 });
        Assert.Empty(appended.Errors);
        Assert.Equal(8_503, appended.Result!.TotalLineCount);
        Assert.Equal(new[] { "last�field", "partial" }, appended.Result.File!.Lines.Select(line => line.Text));
        Assert.Equal(first.Result.File.Generation, appended.Result.File.Generation);
        Assert.Contains(reads.TakeInterval("append", 0).Events, entry => entry.Operation == "sparseCountAppend");

        await File.AppendAllTextAsync(path, "-more\nnew", codec);
        var extended = await candidate.ReadLogLinesAsync(new LogReadLinesQuery { FileId = "file", Anchor = "end", Count = 2 });
        Assert.Equal(8_504, extended.Result!.TotalLineCount);
        Assert.Equal(new[] { "partial-more", "new" }, extended.Result.File!.Lines.Select(line => line.Text));
        File.Move(path, path + ".old");
        await File.WriteAllTextAsync(path, "replacement\none", codec);
        var replacement = await candidate.ReadLogLinesAsync(fromStart);
        Assert.Equal(2, replacement.Result!.TotalLineCount);
        Assert.NotEqual(first.Result.File.Generation, replacement.Result.File!.Generation);
        Assert.Empty(GetIndexFiles());
    }

    [Fact]
    public async Task SparseRangeUsesExactPhysicalEofForAnIncompleteCharacter()
    {
        foreach (var codec in new Encoding[] { new UTF8Encoding(true), new UnicodeEncoding(true, true) })
        {
            var path = Path.Combine(_testDirectory, $"partial-{codec.CodePage}.log");
            var encoded = codec.GetBytes("😀");
            await File.WriteAllBytesAsync(path, [.. codec.GetPreamble(), .. codec.GetBytes("complete\n"), .. encoded[..2]]);
            var snapshot = CreateSnapshot(("file", path));
            var request = new LogReadLinesQuery { FileId = "file", Anchor = "end", Count = 2 };
            using var oracle = CreateBackend(snapshot);
            using var candidate = CreateBackend(snapshot, useSparseExactReads: true);
            var expected = await oracle.ReadLogLinesAsync(request);
            var actual = await candidate.ReadLogLinesAsync(request);

            Assert.Equal(2, expected.Result!.TotalLineCount);
            Assert.Equal(JsonSerializer.Serialize(expected.Result), JsonSerializer.Serialize(actual.Result));

            await using (var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                await writer.WriteAsync(encoded.AsMemory(2));
            var appended = await candidate.ReadLogLinesAsync(request);
            Assert.Equal(2, appended.Result!.TotalLineCount);
            Assert.Equal("😀", appended.Result.File!.Lines[^1].Text);
        }
    }

    [Fact]
    public async Task SparseAndDenseReadsShareTheExistingCheckpointCapacity()
    {
        var first = await CreateFileAsync("first.log", "one\ntwo\nthree\nfour");
        var second = await CreateFileAsync("second.log", "five\nsix");
        var cache = CreateCache(maximumOffsets: 2);
        using var backend = CreateBackend(CreateSnapshot(("first", first), ("second", second)), cache: cache, useSparseExactReads: true);

        var opened = await backend.ReadLogLinesAsync(new LogReadLinesQuery { FileId = "first", Count = 1 });
        Assert.Empty(opened.Errors);
        Assert.Equal(4, opened.Result!.TotalLineCount);
        var rejected = await backend.ReadLogLinesAsync(new LogReadLinesQuery { FileId = "second", Count = 1 });
        Assert.Equal("index_capacity_exceeded", rejected.Result!.File!.Error!.Code);
        using var dense = cache.Acquire(second);
        await Assert.ThrowsAsync<IndexedLogSessionCapacityExceededException>(() =>
            dense.UseCurrentIndexAsync((index, _, _) => Task.FromResult(index.LineCount)));
        Assert.Empty(GetIndexFiles());
    }

    [Fact]
    public async Task AllPublishedToolsCompleteWithoutDenseIndexWork()
    {
        var small = await CreateFileAsync("sparse-public.log", "start\nneedle\nend\n");
        var large = await CreateFileAsync("sparse-continuation.log", string.Concat(Enumerable.Repeat("unmatched row\n", 100)));
        var cache = CreateCache(maximumOffsets: 30);
        using var backend = CreateBackend(CreateSnapshot(("small", small), ("large", large)), cache: cache,
            limits: LogQueryEffectiveLimits.Default with { SearchScanBytes = 1024 }, useSparseExactReads: true);
        using var measured = new BaselineIoDiagnostics([small, large]);

        await McpLogToolsTests.WithV2ClientAsync(backend, async client =>
        {
            var smallQuery = new Dictionary<string, object?>
            {
                ["targets"] = new[] { new { kind = "logFile", id = "small" } }, ["query"] = "needle"
            };
            var largeQuery = new Dictionary<string, object?>
            {
                ["targets"] = new[] { new { kind = "logFile", id = "large" } }, ["query"] = "needle"
            };
            await CallAsync("server_status");
            await CallAsync("list_log_tree");
            var recent = await CallAsync("read_recent_logs", new() { ["fileId"] = "small" });
            Assert.Equal(3, recent.GetProperty("data").GetProperty("file").GetProperty("lines").GetArrayLength());
            Assert.Equal(0, cache.GetSnapshot().RetainedSessions);

            smallQuery["enableHandoff"] = true;
            var search = await CallAsync("search_disk_logs", smallQuery);
            smallQuery.Remove("enableHandoff");
            var handoff = await CallAsync("start_log_monitor_from_snapshot", new()
            {
                ["handoffCursor"] = search.GetProperty("data").GetProperty("handoffCursor").GetString()
            });
            await CallAsync("stop_log_monitor", Cursor(handoff));
            var monitor = await CallAsync("start_log_monitor", smallQuery);
            var poll = await CallAsync("poll_log_monitor", Cursor(monitor));
            Assert.True(poll.GetProperty("data").GetProperty("isIdle").GetBoolean());
            await CallAsync("stop_log_monitor", Cursor(poll));

            foreach (var (start, resume) in new[] { ("search_disk_logs", "continue_disk_search"), ("count_disk_logs", "continue_disk_count") })
            {
                var first = await CallAsync(start, largeQuery);
                Assert.Equal(resume, first.GetProperty("continuation").GetProperty("tool").GetString());
                Assert.False(first.GetProperty("data").GetProperty("searchFinished").GetBoolean());
                Assert.False(first.GetProperty("data").GetProperty("countExact").GetBoolean());
                var completed = await CallAsync(resume, Cursor(first));
                Assert.True(completed.GetProperty("data").GetProperty("searchFinished").GetBoolean());
            }
            Assert.Equal(0, cache.GetSnapshot().RetainedSessions);

            for (var i = 0; i < 2; i++)
            {
                var read = await CallAsync("read_log_lines", new() { ["fileId"] = "small", ["count"] = 3 });
                Assert.Equal(3, read.GetProperty("data").GetProperty("totalLineCount").GetInt32());
            }
            var status = await CallAsync("server_status");
            Assert.Equal(0, status.GetProperty("data").GetProperty("queryBackend").GetProperty("mappedLineOffsets").GetInt32());

            async Task<JsonElement> CallAsync(string tool, Dictionary<string, object?>? arguments = null)
                => McpLogToolsTests.AssertV2(await client.CallToolAsync(tool, arguments ?? []), "success");

            static Dictionary<string, object?> Cursor(JsonElement body)
                => new() { ["cursor"] = body.GetProperty("continuation").GetProperty("cursor").GetString() };
        });

        var operations = measured.TakeInterval("tools", 0);
        Assert.Contains(operations.Events, entry => entry.Operation == "sparseCountCompleted" && entry.Count == 1);
        Assert.Contains(operations.Events, entry => entry.Operation == "sparseCountReuse" && entry.Count == 1);
        Assert.DoesNotContain(operations.Work, item => item.Operation is "plainIndexBuild" or "interactiveIndexBuild" or "indexUpdate");
        Assert.Equal(0, operations.Cache.Created);
        Assert.Empty(GetIndexFiles());
    }

    [Fact]
    public async Task ConcurrentSparseRangesShareOneCompleteCount()
    {
        var path = await CreateFileAsync("concurrent-sparse.log", string.Concat(Enumerable.Repeat("message\r\n", 20_001)));
        var cache = CreateCache(maximumOffsets: 40);
        using var backend = CreateBackend(CreateSnapshot(("file", path)), cache: cache, useSparseExactReads: true);
        using var measured = new BaselineIoDiagnostics([path]);
        var first = backend.ReadLogLinesAsync(new LogReadLinesQuery { FileId = "file", StartLine = 401, Count = 10 });
        var second = backend.ReadLogLinesAsync(new LogReadLinesQuery { FileId = "file", Anchor = "end", Count = 3 });
        var results = await Task.WhenAll(first, second);

        Assert.All(results, item =>
        {
            Assert.Empty(item.Errors);
            Assert.Equal(20_001, item.Result!.TotalLineCount);
        });
        Assert.Equal(401, results[0].Result!.ActualStartLine);
        Assert.Equal(20_001, results[1].Result!.ActualEndLine);
        var interval = measured.TakeInterval("concurrent", 0);
        Assert.Equal(1, Assert.Single(interval.Events, item => item.Operation == "sparseCountCompleted").Count);
        Assert.Equal(1, Assert.Single(interval.Events, item => item.Operation == "sparseCountReuse").Count);
        Assert.Empty(GetIndexFiles());
    }
}
