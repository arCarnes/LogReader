namespace LogReader.Core.Tests.UncPerformance;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal static partial class McpWorkflowMeasurements
{
    internal static string Stage { get; private set; } = "setup";
    private sealed record Scope(string Label, FixtureFile[] Files, string Query = "needle");
    private const string VerificationQuery = "MCP_EVALUATION_ABSENT_1ca183";
    private sealed record Expected(long Matches, long Occurrences, string[] Hits, string[] FirstLines, long ScanBytes);
    private sealed record Sample(string Fixture, string Operation, int Files, long SourceBytes,
        double Milliseconds, long Units, string ExactResultSha256, int Calls, long ResponseBytes,
        int? PeakConcurrentDiskOperations, int? PeakConcurrentUncOperations, long WorkingSetBytes, long PrivateBytes,
        Progress[] SweepProgress, long? BytesEvaluated = null, double? ReleaseMilliseconds = null,
        double? FirstPageMilliseconds = null);
    private sealed record Progress(int CheckedFiles, int UncheckedFiles, int BacklogFiles,
        bool IsScopeChecked, bool IsIdle, long BytesEvaluated, int Events);

    internal static async Task RunAsync(string manifestPath, string output, string executable, CancellationToken ct,
        string? selectedCase = null)
    {
        manifestPath = FixtureStore.RequireLocalPath(manifestPath);
        output = FixtureStore.RequireLocalPath(output);
        executable = FixtureStore.RequireLocalPath(executable);
        if (File.Exists(output)) throw new InvalidOperationException("Measurement reports cannot overwrite evidence.");
        var manifest = JsonSerializer.Deserialize<FixtureManifest>(await File.ReadAllTextAsync(manifestPath, ct), FixtureStore.Json)
            ?? throw new InvalidOperationException("Missing fixture manifest.");
        if (manifest.SchemaVersion != 1) throw new InvalidOperationException("Unsupported fixture manifest.");
        var scopes = new List<Scope>();
        var unavailable = new List<string>();
        var uncLiteral = selectedCase == "unc/literal";
        foreach (var storage in new[] { "local", "unc" })
        {
            var available = manifest.Files.Where(f => storage == "local"
                    ? f.Label.Length == 9 && f.Label.StartsWith("local-", StringComparison.Ordinal) && char.IsAsciiDigit(f.Label[6])
                    : f.Label.StartsWith("unc-", StringComparison.Ordinal))
                .OrderBy(f => f.Label, StringComparer.Ordinal).ToArray();
            foreach (var count in new[] { 1, 2, 10, 100 })
            {
                var label = $"{storage}-{count}";
                var files = available.Take(count).ToArray();
                if (files.Length != count || files.Sum(f => f.Bytes) > FixtureStore.MaximumInvocationBytes || files.Any(f => f.Sha256.Length == 0))
                    unavailable.Add(label);
                else scopes.Add(new(label, files));
            }
        }
        foreach (var label in new[] { "local-large", "local-multi-quantum" })
            scopes.Add(new(label, [manifest.Files.Single(f => f.Label == label)]));
        if (manifest.Recipe == "mcp-evaluation-v1" &&
            manifest.Files.Where(f => f.Label.StartsWith("unc-", StringComparison.Ordinal) && f.Sha256.Length != 0)
                .OrderByDescending(f => f.Bytes).FirstOrDefault() is { } verificationFile)
            scopes.Add(new("unc-verification", [verificationFile]));
        var selectedParts = selectedCase?.Split('/');
        if (selectedParts != null && (selectedParts.Length != 2 || manifest.Recipe != "mcp-evaluation-v1"))
            throw new InvalidOperationException("Use fixture/operation to select a case in an MCP evaluation manifest.");
        if (uncLiteral)
        {
            scopes.Clear();
            unavailable.Clear();
            var files = manifest.Files.Where(f => f.Label.StartsWith("unc-", StringComparison.Ordinal) &&
                    f.Sha256.Length != 0 && f.Path.StartsWith(@"\\", StringComparison.Ordinal))
                .OrderBy(f => f.Label, StringComparer.Ordinal).ToArray();
            var total = 0L;
            var bounded = files.TakeWhile(file => (total += file.Bytes) <= FixtureStore.MaximumInvocationBytes).ToArray();
            foreach (var count in new[] { 1, 2, bounded.Length }.Distinct().Where(count => count > 0 && count <= bounded.Length))
            {
                var target = bounded.Take(count).ToArray();
                scopes.Add(new($"unc-{count}", target));
                scopes.Add(new($"unc-{count}-hit", target, LargeLogFixtures.UnfinishedLine));
            }
        }
        else if (selectedParts != null)
            scopes.RemoveAll(scope => scope.Label != selectedParts[0]);
        var selected = scopes.SelectMany(s => s.Files).DistinctBy(f => f.Label).ToArray();
        var evaluationFiles = manifest.Recipe == "mcp-evaluation-v1"
            ? EvaluationFixtures.Where(fixture => selectedParts == null || fixture.Label == selectedParts[0])
                .Select(fixture => manifest.Files.Single(file => file.Label == fixture.Label)).ToArray()
            : [];
        if (scopes.Count + evaluationFiles.Length == 0)
            throw new InvalidOperationException("No MCP scenarios available.");
        foreach (var file in selected.Concat(evaluationFiles))
        {
            if (!Path.GetFullPath(file.Path).StartsWith(@"\\", StringComparison.Ordinal))
                FixtureStore.RequireDescendant(Path.GetDirectoryName(manifestPath)!, file.Path);
            await FixtureStore.VerifyAsync(file, true, ct);
        }

        Stage = "independent-reference";
        // Reference reads are outside timing, independent of the child's backend and protocol mapping.
        var referenceRoot = Path.Combine(Path.GetDirectoryName(output)!, "Reference-" + Guid.NewGuid().ToString("N"));
        using var state = AppPaths.BeginTestScope(rootPath: referenceRoot, localCacheDirectory: Path.Combine(referenceRoot, "Cache"));
        var expected = new Dictionary<(string File, string Query), Expected>();
        var reader = new ChunkedLogReaderService();
        var search = new SearchService();
        var verificationFileId = scopes.SingleOrDefault(scope => scope.Label == "unc-verification")?.Files[0].Label;
        foreach (var file in selected)
        {
            var result = await search.SearchFileAsync(file.Path, new SearchRequest { Query = "needle" }, file.Encoding, ct);
            if (result.Error != null || result.WasCancelled || result.HitLimitExceeded)
                throw new IOException("Independent search reference was incomplete.");
            string[] lines = [];
            if (!uncLiteral)
            {
                using var index = await reader.BuildIndexAsync(file.Path, file.Encoding, ct);
                lines = (await reader.ReadLinesAsync(file.Path, index, 0, 100, file.Encoding, ct)).ToArray();
            }
            var preamble = EncodingHelper.GetEncoding(file.Encoding).GetPreamble();
            var contentOffset = 0;
            if (preamble.Length > 0)
            {
                using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var probe = new byte[preamble.Length];
                var read = await input.ReadAtLeastAsync(probe, probe.Length, throwOnEndOfStream: false, ct);
                if (read == preamble.Length && probe.AsSpan().SequenceEqual(preamble)) contentOffset = preamble.Length;
            }
            if (file.Label == verificationFileId)
            {
                var absent = await search.SearchFileAsync(file.Path, new SearchRequest { Query = VerificationQuery }, file.Encoding, ct);
                if (absent.Error != null || absent.WasCancelled || absent.MatchingLineCount != 0)
                    throw new InvalidOperationException("UNC verification benchmark term was not independently verified absent.");
            }
            var extent = file.Encoding is FileEncoding.Utf16 or FileEncoding.Utf16Be ? file.Bytes & ~1L : file.Bytes;
            AddReference("needle", result);
            if (uncLiteral)
            {
                if (result.MatchingLineCount != 0)
                    throw new InvalidOperationException("UNC literal miss fixture contained the search term.");
                var hit = await search.SearchFileAsync(file.Path,
                    new SearchRequest { Query = LargeLogFixtures.UnfinishedLine }, file.Encoding, ct);
                if (hit.Error != null || hit.WasCancelled || hit.HitLimitExceeded ||
                    hit.MatchingLineCount != 1 || hit.MatchOccurrenceCount != 1)
                    throw new InvalidOperationException("UNC literal hit fixture must contain one independently verified match.");
                AddReference(LargeLogFixtures.UnfinishedLine, hit);
            }

            void AddReference(string query, SearchResult reference)
                => expected.Add((file.Label, query), new(reference.MatchingLineCount, reference.MatchOccurrenceCount,
                    reference.Hits.Select(h => $"{file.Label}:{h.LineNumber}:{h.MatchStart}:{h.MatchLength}").ToArray(),
                    lines, extent - contentOffset));
        }

        var deployment = Path.Combine(Path.GetDirectoryName(output)!, "Mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(deployment);
        foreach (var source in Directory.EnumerateFiles(Path.GetDirectoryName(executable)!))
        {
            FixtureStore.RejectReparsePoint(source);
            if (source.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || source.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ||
                source.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase) || string.Equals(source, executable, StringComparison.OrdinalIgnoreCase))
                File.Copy(source, Path.Combine(deployment, Path.GetFileName(source)));
        }
        var childExecutable = Path.Combine(deployment, Path.GetFileName(executable));
        var data = Path.Combine(deployment, "Data");
        Directory.CreateDirectory(data);
        var activeDirectory = Path.Combine(deployment, "Active");
        Directory.CreateDirectory(activeDirectory);
        var activeFiles = Enumerable.Range(0, 100).Select(i =>
            (Id: $"active-{i:D3}", Path: Path.Combine(activeDirectory, $"active-{i:D3}.log"))).ToArray();
        foreach (var file in activeFiles) await File.WriteAllTextAsync(file.Path, "old\n", ct);
        await WriteAsync(Path.Combine(deployment, "WeezTail.install.json"), new { installMode = "Portable", storageMode = "ExeDirectory" });
        await WriteAsync(Path.Combine(data, "logfiles.json"), new
        {
            schemaVersion = 1, data = selected.Concat(evaluationFiles).Select(file => new { id = file.Label, filePath = file.Path })
                .Concat(activeFiles.Select(file => new { id = file.Id, filePath = file.Path })).ToArray()
        });
        await WriteAsync(Path.Combine(data, "loggroups.json"), new
        {
            schemaVersion = 1, data = scopes.Select((scope, i) => new
            {
                id = scope.Label, name = scope.Label, sortOrder = i, parentGroupId = (string?)null,
                kind = "dashboard", fileIds = scope.Files.Select(file => file.Label).ToArray()
            }).Concat(new[] { 1, 10, 100 }.Select(count => new
            {
                id = $"local-active-{count}", name = $"local-active-{count}", sortOrder = 100 + count, parentGroupId = (string?)null,
                kind = "dashboard", fileIds = activeFiles.Take(count).Select(file => file.Id).ToArray()
            })).Concat(evaluationFiles.Select((file, i) => new
            {
                id = file.Label, name = file.Label, sortOrder = 110 + i, parentGroupId = (string?)null,
                kind = "dashboard", fileIds = new[] { file.Label }
            })).ToArray()
        });
        await WriteAsync(Path.Combine(data, "settings.json"), new { schemaVersion = 1, data = new { dateRollingPatterns = Array.Empty<object>() } });

        var samples = new List<Sample>();
        Stage = "initialize-child";
        await using var client = McpMeasurementClient.Start(childExecutable);
        var startupMilliseconds = await client.InitializeAsync(ct);
        var tools = await client.ListToolsAsync(ct);
        var toolNames = tools.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).Order().ToArray();
        if (!toolNames.SequenceEqual(new[] { "continue_disk_count", "continue_disk_search", "count_disk_logs", "list_log_tree", "poll_log_monitor", "read_log_lines", "read_recent_logs", "search_disk_logs", "server_status", "start_log_monitor", "start_log_monitor_from_snapshot", "stop_log_monitor" }))
            throw new InvalidOperationException("MCP tool surface changed.");
        var status = await client.CallAsync("server_status", new { }, ct);
        var limits = status.Result.GetProperty("queryBackend").GetProperty("limits").Clone();
        var maximumDiskOperations = limits.GetProperty("maximumConcurrentDiskOperations").GetInt32();
        if (maximumDiskOperations is < 1 or > 8)
            throw new InvalidOperationException("Unsupported MCP disk cap for this measurement recipe.");

        foreach (var scope in scopes)
        {
            if (!uncLiteral)
                foreach (var file in scope.Files) await FixtureStore.VerifyAsync(file, true, ct);
            string[] operations = uncLiteral ? ["search-snapshot", "count"] : scope.Label == "unc-verification" ? ["count"] :
                ["search-snapshot", "count", "read-100", "monitor-initialize", "monitor-idle-sweep"];
            foreach (var operation in operations)
            {
                Stage = scope.Label + "/" + operation;
                if (selectedCase != null && !uncLiteral && Stage != selectedCase)
                    continue;
                if (manifest.Recipe == "mcp-evaluation-v1" && scope.Label.StartsWith("unc-", StringComparison.Ordinal) &&
                    operation == "read-100" && scope.Files.Any(file =>
                        expected[(file.Label, scope.Query)].FirstLines.Any(line => line.Length > limits.GetProperty("maximumCharactersPerLine").GetInt32())))
                {
                    unavailable.Add(Stage + "/line-truncation");
                    continue;
                }
                var warm = await ExecuteAsync(scope, operation);
                var measured = await ExecuteAsync(scope, operation);
                if (warm.Units != measured.Units || warm.ExactResultSha256 != measured.ExactResultSha256)
                    throw new InvalidOperationException("MCP warm/timed exact results differ.");
                samples.Add(measured);
            }
            if (!uncLiteral)
                foreach (var file in scope.Files) await FixtureStore.VerifyAsync(file, true, ct);
        }
        if (uncLiteral)
            foreach (var file in selected) await FixtureStore.VerifyAsync(file, true, ct);
        foreach (var count in selectedCase == null ? new[] { 1, 10, 100 } : [])
            foreach (var matching in new[] { false, true })
            {
                Stage = $"local-active-{count}/monitor-{(matching ? "match" : "nonmatch")}";
                var warm = await MeasureActiveAsync(client, activeFiles.Take(count).ToArray(), matching, ct);
                var measured = await MeasureActiveAsync(client, activeFiles.Take(count).ToArray(), matching, ct);
                if (warm.Units != measured.Units || warm.ExactResultSha256 != measured.ExactResultSha256)
                    throw new InvalidOperationException("Active monitor warm/timed results differ.");
                samples.Add(measured);
            }
        foreach (var scenario in selectedCase == null ? LifecycleScenarios() : [])
        {
            Stage = "local-lifecycle/" + scenario;
            var warm = await MeasureLifecycleAsync(client, activeFiles.Take(2).ToArray(), scenario, ct);
            var measured = await MeasureLifecycleAsync(client, activeFiles.Take(2).ToArray(), scenario, ct);
            if (warm.Units != measured.Units || warm.ExactResultSha256 != measured.ExactResultSha256)
                throw new InvalidOperationException("Lifecycle warm/timed results differ.");
            samples.Add(measured);
        }
        foreach (var file in evaluationFiles)
            await MeasureEvaluationAsync(client, file, samples, ct, selectedParts?[1]);
        if (samples.Count == 0)
            throw new InvalidOperationException("No MCP scenarios executed.");
        Stage = "shutdown-and-report";
        status = await client.CallAsync("server_status", new { }, ct);
        if (status.Result.GetProperty("queryBackend").GetProperty("activeIndexedSessions").GetInt32() != 0)
            throw new InvalidOperationException("MCP indexed leases remained active after requests.");
        var retainedIndexedSessions = status.Result.GetProperty("queryBackend").GetProperty("retainedIndexedSessions").GetInt32();
        var shutdownMilliseconds = await client.StopAsync(ct);
        await WriteAsync(output, new
        {
            schemaVersion = 1, utc = DateTime.UtcNow, cache = "warm/cache-uncontrolled", manifest.Recipe, manifest.RemoteStatus,
            manifestHash = Hash(await File.ReadAllBytesAsync(manifestPath, ct)),
            artifacts = new[] { executable, Path.Combine(Path.GetDirectoryName(executable)!, "LogReader.Infrastructure.dll"), Path.Combine(Path.GetDirectoryName(executable)!, "WeezTail.Mcp.dll") }
                .Where(File.Exists).Select(path => new { name = Path.GetFileName(path), sha256 = Hash(File.ReadAllBytes(path)) }).ToArray(),
            toolSchemaSha256 = Hash(Encoding.UTF8.GetBytes(tools.GetRawText())), limits, startupMilliseconds, shutdownMilliseconds,
            retainedIndexedSessions, activeIndexedSessions = 0, protocolParity = true, exitCode = 0, stderrCharacters = 0,
            activeRecipe = "old-LF then other-LF or needle-number-LF; 1/10/100 fresh owned local files per scenario",
            lifecycleRecipe = "v1: split UTF-8 with/without BOM; UTF-16 half-unit; ANSI; unfinished rematch; CRLF; replacement/truncation/encoding/missing-reappearance; search/count frozen-boundary handoff",
            coverage = "Real stdio snapshot/search/count/read and monitor initialization/full idle and active sweeps. Fixture/reference/mutation setup excluded from timing. Live scanner/buffer ownership requires gated backend tests; absent protocol metrics are null. Retained indexed cache entries are intentional and end at verified process exit.",
            unavailable, selectedCase, samples
        });
        Console.WriteLine(JsonSerializer.Serialize(new { workflow = "mcp", samples = samples.Count, unavailable, exitCode = 0 }));

        async Task WriteAsync(string path, object value)
            => await File.WriteAllTextAsync(path, JsonSerializer.Serialize(value, FixtureStore.Json), ct);

        async Task<Sample> ExecuteAsync(Scope scope, string operation)
        {
            var calls = 0;
            long responseBytes = 0, working = 0, privateBytes = 0;
            var peakDisk = 0;
            var peakUnc = 0;
            var hasStatistics = false;
            var evaluatedBytes = 0L;
            var reference = scope.Files.Select(file => expected[(file.Label, scope.Query)]).ToArray();
            var units = 0L;
            double? releaseMilliseconds = null;
            var identities = new List<string>();
            var progress = new List<Progress>();
            async Task<McpMeasurementResponse> CallAsync(string tool, object arguments)
            {
                var response = await client.CallAsync(tool, arguments, ct);
                calls++;
                responseBytes += response.WireBytes;
                working = Math.Max(working, response.WorkingSetBytes);
                privateBytes = Math.Max(privateBytes, response.PrivateBytes);
                if (tool == "poll_log_monitor") progress.Add(GetProgress(response.Result));
                if (response.Result.TryGetProperty("statistics", out var stats))
                {
                    hasStatistics = true;
                    evaluatedBytes += stats.GetProperty("bytesEvaluated").GetInt64();
                    peakDisk = Math.Max(peakDisk, stats.GetProperty("peakConcurrentDiskOperations").GetInt32());
                    peakUnc = Math.Max(peakUnc, stats.GetProperty("peakConcurrentUncOperations").GetInt32());
                }
                if (peakDisk > maximumDiskOperations || peakUnc > maximumDiskOperations) throw new InvalidOperationException("MCP disk budget exceeded.");
                return response;
            }
            object[] Targets() => [new { kind = "dashboard", id = scope.Label }];
            var watch = Stopwatch.StartNew();
            if (operation is "search-snapshot" or "count")
            {
                string? cursor = null;
                JsonElement result;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                do
                {
                    var arguments = new Dictionary<string, object?>
                    {
                        ["targets"] = Targets(), ["query"] = scope.Label == "unc-verification" ? VerificationQuery : scope.Query,
                        ["includeStatistics"] = true,
                        ["timeoutMilliseconds"] = 30000, ["cursor"] = cursor
                    };
                    var tool = operation == "count" ? "count_disk_logs" : "search_disk_logs";
                    if (cursor == null && operation == "search-snapshot")
                        arguments["maxExcerptCharacters"] = 4096;
                    if (cursor != null)
                    {
                        tool = operation == "count" ? "continue_disk_count" : "continue_disk_search";
                        arguments.Remove("targets"); arguments.Remove("query");
                    }
                    else arguments.Remove("cursor");
                    var response = await CallAsync(tool, arguments);
                    result = response.Result;
                    RejectFileErrors(response);
                    if (operation == "search-snapshot")
                        foreach (var file in result.GetProperty("files").EnumerateArray())
                            foreach (var hit in file.GetProperty("hits").EnumerateArray())
                            {
                                var identity = $"{file.GetProperty("fileId").GetString()}:{hit.GetProperty("lineNumber").GetInt64()}:{hit.GetProperty("matchStart").GetInt32()}:{hit.GetProperty("matchLength").GetInt32()}";
                                if (!seen.Add(identity)) throw new InvalidOperationException("Snapshot returned duplicate hit identities.");
                                identities.Add(identity);
                            }
                    cursor = response.Cursor;
                    if (calls > 1024) throw new InvalidOperationException("Snapshot did not converge.");
                } while (cursor != null);
                if (!result.GetProperty("countExact").GetBoolean() ||
                    !result.GetProperty("searchFinished").GetBoolean() || result.GetProperty("failedFileCount").GetInt32() != 0 ||
                    result.GetProperty("searchedFileCount").GetInt32() != scope.Files.Length ||
                    result.GetProperty("matchingLineCount").GetInt64() != (scope.Label == "unc-verification" ? 0 : reference.Sum(r => r.Matches)) ||
                    result.GetProperty("matchOccurrenceCount").GetInt64() != (scope.Label == "unc-verification" ? 0 : reference.Sum(r => r.Occurrences)) ||
                    !hasStatistics || evaluatedBytes != reference.Sum(r => r.ScanBytes))
                    throw new InvalidOperationException("Snapshot/count was incomplete or differs from its independent reference.");
                units = result.GetProperty("matchingLineCount").GetInt64();
                if (operation == "search-snapshot" && !identities.SequenceEqual(reference.SelectMany(r => r.Hits)))
                    throw new InvalidOperationException("Snapshot exact hit identities differ.");
                if (operation == "count") identities.Add($"{units}:{result.GetProperty("matchOccurrenceCount").GetInt64()}");
            }
            else if (operation == "read-100")
            {
                for (var i = 0; i < scope.Files.Length; i++)
                {
                    var response = await CallAsync("read_log_lines", new { fileId = scope.Files[i].Label, anchor = "start", offset = 0, count = 100 });
                    RejectIncompleteEnvelope(response);
                    RejectFileErrors(response);
                    var lines = response.Result.GetProperty("file").GetProperty("lines").EnumerateArray().ToArray();
                    if (lines.Any(line => line.TryGetProperty("isTruncated", out var truncated) && truncated.GetBoolean()) ||
                        !lines.Select(line => line.GetProperty("text").GetString()).SequenceEqual(reference[i].FirstLines) ||
                        !lines.Select(line => line.GetProperty("lineNumber").GetInt32()).SequenceEqual(Enumerable.Range(1, lines.Length)))
                        throw new InvalidOperationException("Indexed read differs from the independent reference.");
                    units += lines.Length;
                    identities.Add(scope.Files[i].Label);
                    identities.AddRange(reference[i].FirstLines);
                }
            }
            else
            {
                string? cursor = null;
                try
                {
                    var initial = await CallAsync("start_log_monitor", new { targets = Targets(), query = "needle", timeoutMilliseconds = 30000 });
                    cursor = initial.Cursor;
                    RejectIncompleteEnvelope(initial);
                    RejectFileErrors(initial);
                    if (cursor == null || initial.Result.GetProperty("selectedFileCount").GetInt32() != scope.Files.Length ||
                        initial.Result.GetProperty("stoppedFileCount").GetInt32() != 0 ||
                        !initial.Result.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("fileId").GetString())
                            .SequenceEqual(scope.Files.Select(f => f.Label)) ||
                        initial.Result.GetProperty("files").EnumerateArray().Any(f => f.GetProperty("events").GetArrayLength() != 0))
                        throw new InvalidOperationException("Monitor initialization did not establish every baseline.");
                    if (operation == "monitor-idle-sweep")
                    {
                        // Initialization is measured separately. Warm and time a COMPLETE sweep, not one page.
                        watch.Restart(); calls = 0; responseBytes = 0; working = 0; privateBytes = 0; progress.Clear();
                        var checkedFiles = new HashSet<string>(StringComparer.Ordinal);
                        while (true)
                        {
                            var submitted = cursor;
                            var poll = await CallAsync("poll_log_monitor", new { cursor, maxFiles = 10, timeoutMilliseconds = 30000 });
                            var result = poll.Result;
                            cursor = poll.Cursor;
                            RejectIncompleteEnvelope(poll);
                            RejectFileErrors(poll);
                            var files = result.GetProperty("files").EnumerateArray().ToArray();
                            if (files.Length != result.GetProperty("checkedFileCount").GetInt32() ||
                                files.Any(f => f.GetProperty("events").GetArrayLength() != 0) ||
                                result.GetProperty("backlogFileCount").GetInt32() != 0 ||
                                result.GetProperty("bytesEvaluated").GetInt64() != 0 || cursor == null)
                                throw new InvalidOperationException("Idle sweep had activity, missing slots or backlog.");
                            foreach (var file in files)
                                if (!checkedFiles.Add(file.GetProperty("fileId").GetString()!))
                                    throw new InvalidOperationException("Idle sweep checked a file twice.");
                            var complete = result.GetProperty("isScopeChecked").GetBoolean();
                            if (result.GetProperty("uncheckedFileCount").GetInt32() != scope.Files.Length - checkedFiles.Count ||
                                result.GetProperty("isIdle").GetBoolean() != complete || result.GetProperty("isCaughtUp").GetBoolean() != complete)
                                throw new InvalidOperationException("Idle sweep progress fields were not truthful.");
                            if (complete)
                            {
                                watch.Stop();
                                if (!checkedFiles.SetEquals(scope.Files.Select(f => f.Label)))
                                    throw new InvalidOperationException("Idle scope incomplete.");
                                units = checkedFiles.Count;
                                identities.AddRange(checkedFiles.Order(StringComparer.Ordinal));
                                // Replay validation is outside timing and the forward-call counters.
                                var replay = await client.CallAsync("poll_log_monitor", new { cursor = submitted, maxFiles = 10, timeoutMilliseconds = 30000 }, ct);
                                if (replay.Envelope.GetRawText() != poll.Envelope.GetRawText())
                                    throw new InvalidOperationException("Monitor replay changed the committed envelope.");
                                break;
                            }
                            if (calls > scope.Files.Length + 1) throw new InvalidOperationException("Idle sweep did not converge.");
                        }
                    }
                    else
                    {
                        watch.Stop();
                        units = scope.Files.Length;
                        identities.AddRange(initial.Result.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("fileId").GetString()!));
                    }
                }
                finally
                {
                    if (cursor != null)
                    {
                        var released = await client.CallAsync("stop_log_monitor", new { cursor }, ct);
                        releaseMilliseconds = released.Milliseconds;
                        if (released.Result.GetProperty("state").GetString() != "released")
                            throw new InvalidOperationException("Monitor release was not terminal.");
                    }
                }
            }
            watch.Stop();
            return new(scope.Label, operation, scope.Files.Length, scope.Files.Sum(f => f.Bytes), watch.Elapsed.TotalMilliseconds,
                units, Hash(Encoding.UTF8.GetBytes(string.Join('\n', identities))), calls, responseBytes,
                hasStatistics ? peakDisk : null, hasStatistics ? peakUnc : null, working, privateBytes, progress.ToArray(),
                hasStatistics ? evaluatedBytes : null, releaseMilliseconds);
        }
    }

    private static void RejectFileErrors(McpMeasurementResponse response)
    {
        if (response.Envelope.GetProperty("issues").EnumerateArray().Any(issue =>
                issue.GetProperty("scope").GetString() == "file" ||
                issue.GetProperty("code").GetString() == "file_issues_truncated"))
            throw new InvalidOperationException("A partial per-file error cannot count as a speedup.");
    }

    private static void RejectIncompleteEnvelope(McpMeasurementResponse response)
    {
        if (response.Envelope.GetProperty("status").GetString() == "partial" ||
            response.Result.TryGetProperty("isTruncated", out var truncated) && truncated.GetBoolean())
            throw new InvalidOperationException("Incomplete monitor/read work cannot count as a speedup.");
    }

    private static string? OptionalString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static Progress GetProgress(JsonElement result) => new(
        result.GetProperty("checkedFileCount").GetInt32(), result.GetProperty("uncheckedFileCount").GetInt32(),
        result.GetProperty("backlogFileCount").GetInt32(), result.GetProperty("isScopeChecked").GetBoolean(),
        result.GetProperty("isIdle").GetBoolean(), result.GetProperty("bytesEvaluated").GetInt64(),
        result.GetProperty("files").EnumerateArray().Sum(f => f.GetProperty("events").GetArrayLength()));
}
