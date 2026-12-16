namespace LogReader.Core.Tests.UncPerformance;

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal static class LargeLogComponentMeasurement
{
    internal static async Task RunAsync(string manifestPath, string reportPath, CancellationToken ct)
    {
        var manifest = await LargeLogFixtures.ReadAsync(manifestPath, ct);
        var numberedRows = manifest.SchemaVersion == LargeLogFixtures.NumberedRowsVersion;
        await LargeLogFixtures.VerifyAsync(manifest, false, ct);
        var expected = manifest.Files.Single(file => file.Local.Label == LargeLogFixtures.Single);
        var file = expected.Unc ?? throw new InvalidOperationException("Component scan requires a staged UNC fixture.");
        reportPath = FixtureStore.RequireLocalPath(reportPath);
        if (File.Exists(reportPath))
            throw new InvalidOperationException("Use a fresh report path.");
        var root = Path.Combine(Path.GetDirectoryName(reportPath)!, "LargeScan-" + Guid.NewGuid().ToString("N"));
        using var scope = AppPaths.BeginTestScope(rootPath: root, localCacheDirectory: Path.Combine(root, "Cache"));
        using var diagnostics = new InteractiveIndexDiagnostics();
        var reader = new ChunkedLogReaderService();
        var started = Stopwatch.GetTimestamp();
        double milliseconds;
        await using (var build = await ((IInteractiveLogReaderService)reader).CreateIndexBuildAsync(file.Path, file.Encoding, ct))
        {
            if (!build.CanResume)
                throw new IOException("Component scan requires a known file generation.");
            await build.SuspendAsync();
            while (!await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, () => false, ct))
                await build.SuspendAsync();
            using var index = build.TakeCompletedIndex();
            milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (index.FileSize != file.Bytes || index.LineCount != expected.Lines || OffsetDigest(index) != expected.OffsetDigest)
                throw new IOException("Component scan index differs from the generated offsets.");
            foreach (var line in expected.WitnessLines)
                if (await reader.ReadLineAsync(file.Path, index, line, file.Encoding, ct) != LargeLogFixtures.GetDump(line, numberedRows))
                    throw new IOException("Component scan changed a full property dump.");
        }
        if (diagnostics.ActiveScanHandles != 0)
            throw new InvalidOperationException("Component scan handles did not drain.");
        await LargeLogFixtures.VerifyAsync(manifest, false, ct);
        await using var report = new FileStream(reportPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(report, new
        {
            recipe = numberedRows ? "large-log-v2" : "large-log-v1", fixture = file.Label, file.Bytes, milliseconds,
            expected.Lines, expected.OffsetDigest,
            infrastructureSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(ChunkedLogReaderService).Assembly.Location))),
            indexing = diagnostics.Snapshot()
        }, FixtureStore.Json, ct);
    }

    internal static string OffsetDigest(LineIndex index)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        for (var i = 0; i < index.LineCount; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bytes, index.LineOffsets[i]);
            hash.AppendData(bytes);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
