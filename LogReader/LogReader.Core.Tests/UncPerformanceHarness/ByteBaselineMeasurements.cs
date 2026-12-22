namespace LogReader.Core.Tests.UncPerformance;

using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal static class ByteBaselineMeasurements
{
    internal const string NoHitQuery = "weez-tail-byte-baseline-no-hit-8d81a1b560ad";

    internal static async Task RunAsync(string manifest, string label, string output, CancellationToken ct)
    {
        var inputs = await ReadInputsAsync(manifest, label, output, ct);
        var file = inputs.File;
        var report = inputs.Report;
        var root = NewStateDirectory(report);
        using var scope = AppPaths.BeginTestScope(rootPath: root, localCacheDirectory: Path.Combine(root, "Cache"));
        using var diagnostics = new BaselineIoDiagnostics([file.Path]);
        var reader = new ChunkedLogReaderService();
        var interactive = (IInteractiveLogReaderService)reader;
        var intervals = new List<BaselineIoDiagnostics.Interval>();
        var clock = Stopwatch.StartNew();
        var encoding = new FileEncodingDetectionService().ResolveEncodingDecision(file.Path, FileEncoding.Auto).ResolvedEncoding;
        var preview = await interactive.ReadRecentPreviewAsync(file.Path, encoding, ct);
        Capture("preview");

        LineIndex index;
        await using (var build = await interactive.CreateIndexBuildAsync(file.Path, encoding, ct))
        {
            while (!await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, static () => false, ct))
                await build.SuspendAsync();
            index = build.TakeCompletedIndex();
        }
        int lines;
        using (index)
        {
            RequireBuild(Capture("interactive-index"), "interactiveIndex");
            lines = index.LineCount;
            var start = lines / 2;
            var window = await reader.ReadLinesAsync(file.Path, index, start, 20, encoding, ct);
            if (window.Count != Math.Min(20, lines - start))
                throw new IOException("Indexed navigation returned an incomplete window.");
            Capture("indexed-navigation");

            var search = new SearchService();
            var result = await search.SearchFileAsync(file.Path, new SearchRequest { Query = NoHitQuery }, encoding, ct);
            if (result.Error != null || result.WasCancelled || result.HitLimitExceeded || result.Hits.Count != 0 ||
                result.EvaluatedThroughLine != lines)
                throw new IOException("The no-hit search did not evaluate the indexed row count.");
            RequireFullSearch(Capture("full-no-hit-search"), index.FileSize);
            if (inputs.Expected != null)
            {
                await VerifyGeneratedIndexAsync(reader, inputs.Expected, file, index, inputs.NumberedRows, ct);
                Capture("fixture-oracle");
            }
        }

        using (var control = await reader.BuildIndexAsync(file.Path, encoding, ct))
        {
            if (control.LineCount != lines)
                throw new IOException("The intentional plain build returned a different row count.");
            RequireBuild(Capture("intentional-plain-index"), "plainIndex");
        }
        RequireDrained(Capture("cleanup"));
        await inputs.VerifyAsync(ct);
        await WriteReportAsync(report, file, "core-byte-baseline", manifest, typeof(ByteBaselineMeasurements).Assembly,
            new { physicalLines = lines, previewAvailable = preview.IsAvailable, previewRows = preview.Lines.Count }, intervals, ct);

        BaselineIoDiagnostics.Interval Capture(string name)
        {
            var interval = diagnostics.TakeInterval(name, clock.Elapsed.TotalMilliseconds);
            intervals.Add(interval);
            return interval;
        }
    }

    internal static async Task<Inputs> ReadInputsAsync(
        string manifest, string label, string output, CancellationToken ct)
    {
        manifest = FixtureStore.RequireLocalPath(manifest);
        output = FixtureStore.RequireLocalPath(output);
        if (File.Exists(output))
            throw new IOException("Reports cannot overwrite evidence.");
        Inputs input;
        var selection = label.Split(':', 2);
        if (selection is ["local" or "unc", var largeLabel])
        {
            var large = await LargeLogFixtures.ReadAsync(manifest, ct);
            var pair = large.Files.Single(fixture => fixture.Local.Label == largeLabel);
            var unc = selection[0] == "unc";
            var file = unc ? pair.Unc : pair.Local;
            if (file == null || unc && (large.UncDirectory == null || file.Bytes != pair.Local.Bytes || file.Sha256 != pair.Local.Sha256))
                throw new IOException("The selected large UNC fixture is unavailable or differs from its local control.");
            var uncDirectory = unc ? LargeLogFixtures.RequireUncDirectory(large.UncDirectory!) : null;
            input = new(file, output, token => LargeLogFixtures.VerifyFileAsync(file, uncDirectory, true, token), pair,
                large.SchemaVersion == LargeLogFixtures.NumberedRowsVersion);
        }
        else
        {
            var fixtures = JsonSerializer.Deserialize<FixtureManifest>(await File.ReadAllTextAsync(manifest, ct), FixtureStore.Json)
                ?? throw new IOException("Missing fixture manifest.");
            if (fixtures.SchemaVersion != 1)
                throw new IOException("Unsupported fixture manifest.");
            var file = fixtures.Files.Single(fixture => fixture.Label == label);
            input = new(file, output, token => FixtureStore.VerifyAsync(file, true, token));
        }
        if (input.File.Bytes <= 0 || string.IsNullOrEmpty(input.File.Sha256))
            throw new IOException("Use a nonempty fixture with a recorded content hash.");
        await input.VerifyAsync(ct);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        return input;
    }

    internal sealed record Inputs(FixtureFile File, string Report, Func<CancellationToken, Task> VerifyAsync,
        LargeLogFile? Expected = null, bool NumberedRows = true);

    internal static async Task VerifyGeneratedIndexAsync(ChunkedLogReaderService reader, LargeLogFile expected,
        FixtureFile file, LineIndex index, bool numberedRows, CancellationToken ct)
    {
        if (index.FileSize != file.Bytes || index.LineCount != expected.Lines ||
            LargeLogComponentMeasurement.OffsetDigest(index) != expected.OffsetDigest)
            throw new IOException("The index does not match the generated fixture bounds.");

        foreach (var line in expected.WitnessLines)
        {
            ct.ThrowIfCancellationRequested();
            var text = await reader.ReadLineAsync(file.Path, index, line, file.Encoding, ct);
            if (!string.Equals(text, LargeLogFixtures.GetDump(line, numberedRows), StringComparison.Ordinal))
                throw new IOException("The reader did not preserve the generated long-row witness.");
        }
    }

    internal static string NewStateDirectory(string report)
        => Path.Combine(Path.GetDirectoryName(report)!, "ByteBaseline-" + Guid.NewGuid().ToString("N"));

    internal static void RequireBuild(BaselineIoDiagnostics.Interval interval, string prefix)
    {
        if (!interval.Events.Any(entry => entry.Operation == prefix + "Completed" && entry.Count > 0) ||
            !interval.Reads.Any(read => read.Operation == prefix + "Scan" && read.Bytes > 0))
            throw new IOException("The diagnostic did not capture the completed nonempty index build.");
    }

    internal static void RequireFullSearch(BaselineIoDiagnostics.Interval interval, long extent)
    {
        var read = interval.Reads.Single(entry => entry.Operation == "searchScan");
        var completions = interval.Events.Where(entry => entry.Operation == "searchScanCompleted").Sum(entry => entry.Count);
        var builds = interval.Events.Where(entry => entry.Operation.EndsWith("IndexAttempt", StringComparison.Ordinal)).Sum(entry => entry.Count);
        if (read.Bytes != extent || read.Ranges is not [{ Start: 0, End: var end }] || end != extent || completions != 1 || builds != 0)
            throw new ByteBaselineValidationException($"Expected one no-hit pass over {extent} bytes. " +
                $"Observed {read.Bytes} managed bytes, {read.DistinctBytes} distinct bytes, {completions} completed passes and {builds} index attempts.");
    }

    internal static void RequireDrained(BaselineIoDiagnostics.Interval interval)
    {
        if (interval.Work.Any(work => work.Active != 0) || interval.Cache.MappedFiles != 0 || interval.Cache.MappedBytes != 0 ||
            (Directory.Exists(AppPaths.IndexDirectory) && Directory.EnumerateFiles(AppPaths.IndexDirectory, "idx_*.bin",
                SearchOption.AllDirectories).Any()))
            throw new IOException("Outstanding work or index storage survived shutdown.");
    }

    internal static async Task WriteReportAsync(string output, FixtureFile file, string recipe, string manifest,
        Assembly harness, object milestones, List<BaselineIoDiagnostics.Interval> intervals, CancellationToken ct,
        params Assembly[] extraArtifacts)
    {
        var report = new
        {
            schemaVersion = 1, recipe, utc = DateTime.UtcNow, runtime = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription, architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            storage = file.Path.StartsWith(@"\\", StringComparison.Ordinal) ? "unc" : "local",
            fixtureBytes = file.Bytes, fixtureSha256 = file.Sha256,
            manifestSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(manifest, ct))),
            artifacts = new[] { typeof(BaselineIoDiagnostics).Assembly, typeof(ChunkedLogReaderService).Assembly, harness }
                .Concat(extraArtifacts)
                .Select(assembly => new { name = assembly.GetName().Name,
                    sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location))) }).ToArray(),
            coverage = intervals.Count == 0
                ? "Wall-clock milestones with managed I/O accounting disabled. Resource values are sampled process measurements."
                : "Opt-in diagnostics. Intervals contain completed managed read calls and merged half-open source ranges by operation. These are not SMB wire bytes. Clocks include diagnostics and are not timing samples. Cache bytes are committed mapped index storage. Source 0 is the selected fixture.",
            milestones, intervals
        };
        await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, report, FixtureStore.Json, ct);
    }
}

internal sealed class ByteBaselineValidationException(string message) : IOException(message);
