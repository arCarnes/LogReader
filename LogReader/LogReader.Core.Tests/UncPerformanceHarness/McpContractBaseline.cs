namespace LogReader.Core.Tests.UncPerformance;

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogReader.Core.Models;

internal static class McpContractBaseline
{
    internal static string Stage { get; private set; } = "prepare";

    internal static async Task RunAsync(string executable, string output, CancellationToken ct)
    {
        executable = FixtureStore.RequireLocalPath(executable);
        output = FixtureStore.RequireLocalPath(output);
        if (File.Exists(output))
            throw new IOException("Reports cannot overwrite evidence.");

        var deployment = ByteBaselineMeasurements.NewStateDirectory(output);
        var data = Path.Combine(deployment, "Data");
        Directory.CreateDirectory(data);
        var binaries = CopyRuntime(executable, deployment);

        var small = Path.Combine(data, "sample.log");
        var large = Path.Combine(data, "continuation.log");
        await File.WriteAllTextAsync(small, "startup\r\nneedle café\r\n\r\nstopped", ct);
        const int chunkBytes = 1024 * 1024;
        var chunk = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(new string('x', 1023) + "\n", 1024)));
        await using (var stream = new FileStream(large, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            // Cross the default scan limit even if the time slice does not expire.
            for (var i = 0; i <= LogQueryEffectiveLimits.Default.SearchScanBytes / chunkBytes; i++)
                await stream.WriteAsync(chunk.AsMemory(0, chunkBytes), ct);
        }
        var fixtures = new[] { await DescribeFixtureAsync("small", small, ct), await DescribeFixtureAsync("large", large, ct) };

        await WriteAsync(Path.Combine(deployment, "WeezTail.install.json"), new { installMode = "Portable", storageMode = "ExeDirectory" }, ct);
        await WriteAsync(Path.Combine(data, "logfiles.json"), new
        {
            schemaVersion = 1, data = new[] { new { id = "small", filePath = small }, new { id = "large", filePath = large } }
        }, ct);
        await WriteAsync(Path.Combine(data, "loggroups.json"), new
        {
            schemaVersion = 1, data = new[] { new { id = "baseline", name = "Baseline", kind = "dashboard", sortOrder = 0,
                fileIds = new[] { "small", "large" } } }
        }, ct);
        await WriteAsync(Path.Combine(data, "settings.json"), new { schemaVersion = 1, data = new { } }, ct);

        Stage = "initialize";
        await using var client = McpMeasurementClient.Start(Path.Combine(deployment, Path.GetFileName(executable)));
        await client.InitializeAsync(ct);
        var schema = (await client.ListToolsAsync(ct)).GetProperty("tools").EnumerateArray()
            .OrderBy(ToolName, StringComparer.Ordinal).ToArray();
        string[] toolNames = ["continue_disk_count", "continue_disk_search", "count_disk_logs", "list_log_tree", "poll_log_monitor",
            "read_log_lines", "read_recent_logs", "search_disk_logs", "server_status", "start_log_monitor", "start_log_monitor_from_snapshot", "stop_log_monitor"];
        if (!schema.Select(ToolName).SequenceEqual(toolNames) || schema.Any(tool => !tool.TryGetProperty("outputSchema", out _)))
            throw new IOException("The public tools or advertised schemas differ from the baseline scope.");

        var cases = new List<Observation>();
        var targets = new[] { new { kind = "logFile", id = "small" } };
        var continuationTargets = new[] { new { kind = "logFile", id = "large" } };
        await ObserveAsync("status-cold", "server_status", new { });
        await ObserveAsync("catalog", "list_log_tree", new { maxDepth = 2 });
        var recent = await ObserveAsync("recent-end", "read_recent_logs", new { fileId = "small", count = 2 });
        if (recent.Result.GetProperty("file").GetProperty("lines").GetArrayLength() != 2 ||
            recent.Result.TryGetProperty("totalLineCount", out _))
            throw new IOException("The recent window did not return the expected rows.");
        var cold = await ObserveAsync("physical-start-cold", "read_log_lines", new { fileId = "small", anchor = "start", count = 3 });
        var warm = await ObserveAsync("physical-start-warm", "read_log_lines", new { fileId = "small", anchor = "start", count = 3 });
        if (cold.Result.GetProperty("totalLineCount").GetInt32() != 4 ||
            !JsonNode.DeepEquals(Normalize(cold.Result), Normalize(warm.Result)))
            throw new IOException("The cold and warm physical reads did not return the same fixture rows and count.");
        await ObserveAsync("physical-end-warm", "read_log_lines", new { fileId = "small", anchor = "end", offset = 1, count = 2 });
        await ObserveAsync("physical-out-of-range", "read_log_lines", new { fileId = "small", anchor = "start", offset = 100 });
        await ObserveAsync("status-warm", "server_status", new { });
        var snapshot = await ObserveAsync("search-with-context", "search_disk_logs", new { targets, query = "needle", includeContextBefore = 1,
            includeContextAfter = 1, enableHandoff = true });
        await ObserveAsync("count", "count_disk_logs", new { targets, query = "needle" });
        var monitor = await ObserveAsync("monitor-start", "start_log_monitor", new { targets, query = "needle" });
        var idle = await ObserveAsync("monitor-idle", "poll_log_monitor", new { cursor = RequiredCursor(monitor) });
        if (!idle.Result.GetProperty("isIdle").GetBoolean())
            throw new IOException("The unchanged observation was not idle.");
        await File.AppendAllTextAsync(small, "\nneedle appended\n", ct);
        var appended = await ObserveAsync("monitor-append", "poll_log_monitor", new { cursor = RequiredCursor(idle) });
        if (appended.Result.GetProperty("files").EnumerateArray().Sum(file => file.GetProperty("events").GetArrayLength()) != 1)
            throw new IOException("The observation did not emit one matching append.");
        await ObserveAsync("monitor-release", "stop_log_monitor", new { cursor = RequiredCursor(appended) });
        var handoff = snapshot.Result.GetProperty("handoffCursor").GetString() ?? throw new IOException("Missing handoff cursor.");
        var resumed = await ObserveAsync("monitor-handoff", "start_log_monitor_from_snapshot", new { handoffCursor = handoff });
        await ObserveAsync("handoff-release", "stop_log_monitor", new { cursor = RequiredCursor(resumed) });

        foreach (var (start, continuation) in new[] { ("search_disk_logs", "continue_disk_search"), ("count_disk_logs", "continue_disk_count") })
        {
            var page = await ObserveAsync(start + "-bounded", start, new { targets = continuationTargets, query = "needle",
                includeStatistics = true });
            var cursor = RequiredCursor(page);
            for (var i = 1; ; i++)
            {
                if (i > 16)
                    throw new IOException("The continuation did not drain the fixture.");
                page = await ObserveAsync($"{continuation}-{i}", continuation, new { cursor, includeStatistics = true });
                if (page.Cursor is not { } next)
                {
                    if (!page.Result.GetProperty("searchFinished").GetBoolean())
                        throw new IOException("The continuation stopped before completing its traversal.");
                    break;
                }
                cursor = next;
            }
        }

        Stage = "clean-exit";
        await client.StopAsync(ct);
        var versions = binaries.OrderBy(Path.GetFileName, StringComparer.Ordinal).Select(path =>
            new { file = Path.GetFileName(path), sha256 = Hash(File.ReadAllBytes(path)) }).ToArray();
        Stage = "write-report";
        await WriteAsync(output, new
        {
            schemaVersion = 1, recipe = "mcp-byte-offset-contract-v1", binaries = versions, fixtures, tools = schema, observations = cases
        }, ct);

        async Task<McpMeasurementResponse> ObserveAsync(string name, string tool, object arguments)
        {
            Stage = name;
            var result = await client.CallAsync(tool, arguments, ct);
            cases.Add(new(name, tool, Normalize(JsonSerializer.SerializeToElement(arguments)), Normalize(result.Envelope),
                result.Milliseconds, result.WireBytes, result.WorkingSetBytes, result.PrivateBytes));
            return result;
        }
    }

    private static string? ToolName(JsonElement tool) => tool.GetProperty("name").GetString();

    internal static string[] CopyRuntime(string executable, string deployment)
    {
        var binaries = Directory.EnumerateFiles(Path.GetDirectoryName(executable)!).Where(path =>
            path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path, executable, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var binary in binaries)
        {
            FixtureStore.RejectReparsePoint(binary);
            File.Copy(binary, Path.Combine(deployment, Path.GetFileName(binary)));
        }
        return binaries;
    }

    private static string RequiredCursor(McpMeasurementResponse response)
        => response.Cursor ?? throw new IOException("The baseline call did not return the expected cursor.");

    private static JsonNode? Normalize(JsonElement value, string? property = null)
    {
        if (value.ValueKind == JsonValueKind.Object)
            return new JsonObject(value.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal)
                .Select(item => KeyValuePair.Create(item.Name, Normalize(item.Value, item.Name))));
        if (value.ValueKind == JsonValueKind.Array)
            return new JsonArray(value.EnumerateArray().Select(item => Normalize(item, property)).ToArray());
        if (value.ValueKind != JsonValueKind.String)
            return JsonNode.Parse(value.GetRawText());

        var content = value.GetString()!;
        if (property is "text" or "lineText")
            return JsonValue.Create("sha256:" + Hash(Encoding.UTF8.GetBytes(content)));
        if (property is "requestId" or "cursor" or "handoffCursor" or "catalogRevision" or "generation" or "generationId" or "selectedDate" ||
            property?.EndsWith("Utc", StringComparison.OrdinalIgnoreCase) == true ||
            content.Contains(@":\", StringComparison.Ordinal) || content.Contains(@"\\", StringComparison.Ordinal))
            return JsonValue.Create("<normalized>");
        return JsonValue.Create(content);
    }

    internal static async Task WriteAsync<T>(string path, T value, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, value, FixtureStore.Json, ct);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static async Task<FixtureDescription> DescribeFixtureAsync(string id, string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return new(id, stream.Length, Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)));
    }

    private sealed record FixtureDescription(string Id, long Bytes, string Sha256);
    private sealed record Observation(string Case, string Tool, JsonNode? Arguments, JsonNode? Response,
        double Milliseconds, int WireBytes, long WorkingSetBytes, long PrivateBytes);
}
