namespace LogReader.Core.Tests.UncPerformance;

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogReader.Core.Models;

internal static class McpExactReadTiming
{
    internal static string Stage { get; private set; } = "input";

    internal static async Task RunAsync(string baseline, string candidate, string manifest, string label, string output,
        CancellationToken ct)
    {
        var inputs = await ByteBaselineMeasurements.ReadInputsAsync(manifest, label, output, ct);
        if (inputs.Expected is not { WitnessLines.Length: > 0 } expected || !inputs.NumberedRows)
            throw new ByteBaselineValidationException("Use a numbered paired fixture from the byte-navigation matrix.");
        var baselineRuntime = await DeployAsync(baseline);
        var candidateRuntime = await DeployAsync(candidate);
        if (baselineRuntime.InfrastructureSha256 == candidateRuntime.InfrastructureSha256)
            throw new IOException("The baseline and candidate infrastructure binaries must differ.");

        var witness = expected.WitnessLines[^1];
        var start = new { fileId = "measured", anchor = "start", offset = witness, count = 1 };
        var end = new { fileId = "measured", anchor = "end", count = 1 };
        var sessions = new List<object>();
        for (var session = 1; session <= 2; session++)
        {
            if (session > 1)
                await inputs.VerifyAsync(ct);
            var pairs = new List<object>();
            var coldDelta = new List<double>();
            var warmStartDelta = new List<double>();
            var warmEndDelta = new List<double>();
            for (var pair = 1; pair <= 7; pair++)
            {
                var baselineFirst = (session + pair) % 2 == 0;
                var first = baselineFirst ? baselineRuntime : candidateRuntime;
                var second = baselineFirst ? candidateRuntime : baselineRuntime;
                var firstSample = await MeasureAsync(first.Executable, sparse: !baselineFirst);
                var secondSample = await MeasureAsync(second.Executable, sparse: baselineFirst);
                var original = baselineFirst ? firstSample : secondSample;
                var migrated = baselineFirst ? secondSample : firstSample;
                coldDelta.Add(original.Cold - migrated.Cold);
                warmStartDelta.Add(original.WarmStart - migrated.WarmStart);
                warmEndDelta.Add(original.WarmEnd - migrated.WarmEnd);
                pairs.Add(new { pair, baselineFirst, baseline = original, candidate = migrated });
            }
            await inputs.VerifyAsync(ct);
            sessions.Add(new { session, pairs, pairedMedianColdSavedMs = Median(coldDelta),
                pairedMedianWarmStartSavedMs = Median(warmStartDelta), pairedMedianWarmEndSavedMs = Median(warmEndDelta) });
        }

        await McpContractBaseline.WriteAsync(inputs.Report, new
        {
            fixture = label, fixtureBytes = inputs.File.Bytes, fixtureSha256 = inputs.File.Sha256, totalLines = expected.Lines,
            baselineInfrastructureSha256 = baselineRuntime.InfrastructureSha256,
            candidateInfrastructureSha256 = candidateRuntime.InfrastructureSha256,
            cacheCondition = "Uncontrolled OS and SMB caches. Each session starts after fixture verification. Fresh MCP processes.",
            sessions
        }, ct);

        async Task<Runtime> DeployAsync(string value)
        {
            var executable = FixtureStore.RequireLocalPath(value);
            var deployment = ByteBaselineMeasurements.NewStateDirectory(inputs.Report);
            var data = Path.Combine(deployment, "Data");
            Directory.CreateDirectory(data);
            McpContractBaseline.CopyRuntime(executable, deployment);
            await McpContractBaseline.WriteAsync(Path.Combine(deployment, "WeezTail.install.json"),
                new { installMode = "Portable", storageMode = "ExeDirectory" }, ct);
            await McpContractBaseline.WriteAsync(Path.Combine(data, "logfiles.json"), new
            {
                schemaVersion = 1, data = new[] { new { id = "measured", filePath = inputs.File.Path } }
            }, ct);
            await McpContractBaseline.WriteAsync(Path.Combine(data, "loggroups.json"),
                new { schemaVersion = 1, data = new[] { new { id = "measured-dashboard", name = "Measured", kind = "dashboard",
                    sortOrder = 0, fileIds = new[] { "measured" } } } }, ct);
            var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(deployment, "LogReader.Infrastructure.dll"), ct)));
            return new(Path.Combine(deployment, Path.GetFileName(executable)), hash);
        }

        async Task<Sample> MeasureAsync(string executable, bool sparse)
        {
            var variant = sparse ? "candidate" : "baseline";
            Stage = variant + "/initialize";
            await using var client = McpMeasurementClient.Start(executable);
            await client.InitializeAsync(ct);
            Stage = variant + "/cold";
            var cold = await client.CallAsync("read_log_lines", start, ct);
            Stage = variant + "/warm-start";
            var warm = await client.CallAsync("read_log_lines", start, ct);
            Stage = variant + "/warm-end";
            var last = await client.CallAsync("read_log_lines", end, ct);
            Stage = variant + "/range-verification";
            Verify(cold.Result, witness + 1, LargeLogFixtures.GetDump(witness));
            Verify(last.Result, expected.Lines, LargeLogFixtures.UnfinishedLine);
            if (!JsonNode.DeepEquals(JsonNode.Parse(cold.Result.GetRawText()), JsonNode.Parse(warm.Result.GetRawText())))
                throw new ByteBaselineValidationException("The warm range differed from its cold read.");
            Stage = variant + "/cache-status";
            var status = await client.CallAsync("server_status", new { }, ct);
            var mapped = status.Result.GetProperty("queryBackend").GetProperty("mappedLineOffsets").GetInt32();
            if (mapped != (sparse ? 0 : expected.Lines))
                throw new ByteBaselineValidationException("The cache did not report the expected offset count.");
            Stage = variant + "/shutdown";
            var exit = await client.StopAsync(ct);
            return new(cold.Milliseconds, warm.Milliseconds, last.Milliseconds, exit,
                Math.Max(cold.WorkingSetBytes, Math.Max(warm.WorkingSetBytes, last.WorkingSetBytes)),
                Math.Max(cold.PrivateBytes, Math.Max(warm.PrivateBytes, last.PrivateBytes)), mapped);
        }

        void Verify(JsonElement result, int ordinal, string text)
        {
            var line = result.GetProperty("file").GetProperty("lines").EnumerateArray().Single();
            var maximum = LogQueryEffectiveLimits.Default.MaximumCharactersPerLine;
            if (result.GetProperty("totalLineCount").GetInt32() != expected.Lines ||
                line.GetProperty("lineNumber").GetInt32() != ordinal ||
                line.GetProperty("isTruncated").GetBoolean() != (text.Length > maximum) ||
                line.GetProperty("text").GetString() != text[..Math.Min(maximum, text.Length)])
                throw new ByteBaselineValidationException("An exact read differed from the numbered fixture oracle.");
        }
    }

    private static double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);

    private sealed record Runtime(string Executable, string InfrastructureSha256);
    private sealed record Sample(double Cold, double WarmStart, double WarmEnd, double Exit,
        long WorkingSetBytes, long PrivateBytes, int MappedOffsets);
}
