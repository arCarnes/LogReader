namespace LogReader.Core.Tests.UncPerformance;

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal static class IndexBatchMeasurements
{
    private sealed record Fixture(string Label, string Path, FileEncoding Encoding, int Lines, long Bytes, string Digest);

    // Run once per Release binary per pair. Keep fixture generation and verification outside scan timings.
    internal static async Task RunAsync(string output, CancellationToken ct,
        Func<string, Func<IInteractiveIndexBuild, int, CancellationToken, ValueTask<bool>>>? createAdvance = null,
        string readMode = "64 KiB", string? schedulerSha256 = null)
    {
        output = FixtureStore.RequireLocalPath(output);
        var root = Path.Combine(Path.GetDirectoryName(output)!, "Index-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using var report = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var scope = AppPaths.BeginTestScope(rootPath: root, localCacheDirectory: Path.Combine(root, "Cache"));
        var samples = new List<object>();
        foreach (var (label, lines, width, encoding, mixed) in new[]
                 {
                     ("warmup", 131_072, 64, FileEncoding.Utf8, false),
                     ("short", 2_097_152, 64, FileEncoding.Utf8, false),
                     ("mixed", 468_942, 132, FileEncoding.Utf8, true),
                     ("long", 131_072, 1024, FileEncoding.Utf8, false),
                     ("dense", 2_097_152, 2, FileEncoding.Utf8, false),
                     ("ansi-mixed", 468_942, 132, FileEncoding.Ansi, true),
                     ("ansi-long", 131_072, 1024, FileEncoding.Ansi, false),
                     ("utf16-le-mixed", 234_471, 132, FileEncoding.Utf16, true),
                     ("utf16-le-long", 65_536, 1024, FileEncoding.Utf16, false),
                     ("utf16-be-mixed", 234_471, 132, FileEncoding.Utf16Be, true),
                     ("utf16-be-long", 65_536, 1024, FileEncoding.Utf16Be, false),
                     ("suspended", 131_072, 64, FileEncoding.Utf8, false)
                 })
        {
            var path = Path.Combine(root, label + ".log");
            try
            {
                var fixture = Generate(path, label, lines, width, encoding, mixed, ct);
                var sample = await MeasureAsync(fixture, label == "suspended" ? 24 : 1, createAdvance?.Invoke(path), ct);
                if (label != "warmup")
                    samples.Add(sample);
                if (Directory.EnumerateFiles(AppPaths.IndexDirectory, "idx_*.bin", SearchOption.AllDirectories).Any())
                    throw new IOException("Index cache did not drain.");
            }
            finally { File.Delete(path); }
        }
        await JsonSerializer.SerializeAsync(report, new
        {
            recipe = "index-batches-v3", utc = DateTime.UtcNow,
            readMode, schedulerSha256,
            coreSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(LineIndex).Assembly.Location))),
            infrastructureSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(ChunkedLogReaderService).Assembly.Location))),
            samples
        }, FixtureStore.Json, ct);
    }

    private static Fixture Generate(string path, string label, int lines, int width, FileEncoding encoding, bool mixed,
        CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> offset = stackalloc byte[sizeof(long)];
        var encoder = encoding switch
        {
            FileEncoding.Utf16 => Encoding.Unicode,
            FileEncoding.Utf16Be => Encoding.BigEndianUnicode,
            FileEncoding.Ansi => Encoding.Latin1,
            _ => Encoding.UTF8
        };
        var rowCharacter = encoding == FileEncoding.Ansi ? 'é' : 'x';
        var dumpCharacter = encoding == FileEncoding.Ansi ? 'ñ' : 'p';
        var row = encoder.GetBytes(new string(rowCharacter, width - 2) + "\r\n");
        var dump = encoder.GetBytes(new string(dumpCharacter, 10_000) + "\r\n");
        for (var i = 0; i < lines; i++)
        {
            ct.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt64LittleEndian(offset, stream.Position);
            hash.AppendData(offset);
            stream.Write(mixed && i % 64 == 0 ? dump : row);
        }
        return new(label, path, encoding, lines, stream.Position, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static async Task<object> MeasureAsync(Fixture fixture, int count,
        Func<IInteractiveIndexBuild, int, CancellationToken, ValueTask<bool>>? advance, CancellationToken ct)
    {
        using var diagnostics = new InteractiveIndexDiagnostics();
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        var builds = new IInteractiveIndexBuild?[count];
        var indexes = new LineIndex?[count];
        var before = GC.GetTotalMemory(true);
        var peakManaged = before;
        var peakWorkingSet = Environment.WorkingSet;
        long? suspended = null;
        var allocated = GC.GetTotalAllocatedBytes(true);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
            await Parallel.ForAsync(0, count, options, async (i, token) =>
            {
                var build = builds[i] = await reader.CreateIndexBuildAsync(fixture.Path, fixture.Encoding, token);
                await build.SuspendAsync();
                if (count == 1) return;

                // Leave 131,071 offsets (including the seed) pending or mapped across two turns.
                foreach (var bytes in new[] { InteractiveLogLoadLimits.ScanQuantumBytes, InteractiveLogLoadLimits.ScanQuantumBytes - 128 })
                {
                    if (await AdvanceAsync(build, bytes, token))
                        throw new IOException("Suspension checkpoint was not reached.");
                }
            });
            if (count > 1)
            {
                if (diagnostics.ActiveScanHandles != 0) throw new IOException("Suspended scan retained a handle.");
                SampleMemory();
                suspended = GC.GetTotalMemory(true);
            }
            await Parallel.ForAsync(0, count, options, async (i, token) =>
            {
                var build = builds[i]!;
                while (!await AdvanceAsync(build, InteractiveLogLoadLimits.ScanQuantumBytes, token))
                {
                    if (count == 1) SampleMemory();
                }
                indexes[i] = build.TakeCompletedIndex();
            });
            var milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var allocatedBytes = GC.GetTotalAllocatedBytes(true) - allocated;
            SampleMemory();
            var completed = GC.GetTotalMemory(true);
            foreach (var index in indexes)
                if (index == null || index.FileSize != fixture.Bytes || index.LineCount != fixture.Lines ||
                    LargeLogComponentMeasurement.OffsetDigest(index) != fixture.Digest)
                    throw new IOException("Index differs from generated offsets.");
            if (diagnostics.ActiveScanHandles != 0) throw new IOException("Scan handles did not drain.");
            return new
            {
                fixture.Label, fixture.Bytes, fixture.Lines, fixture.Digest, count, milliseconds, allocatedBytes,
                sampledPeakManagedBytes = peakManaged, sampledPeakWorkingSetBytes = peakWorkingSet,
                before, suspended, completed, indexing = diagnostics.Snapshot()
            };
        }
        finally
        {
            foreach (var index in indexes) index?.Dispose();
            foreach (var build in builds)
                if (build != null) await build.DisposeAsync();
        }

        void SampleMemory()
        {
            peakManaged = Math.Max(peakManaged, GC.GetTotalMemory(false));
            peakWorkingSet = Math.Max(peakWorkingSet, Environment.WorkingSet);
        }

        async ValueTask<bool> AdvanceAsync(IInteractiveIndexBuild build, int bytes, CancellationToken token)
        {
            if (advance != null)
                return await advance(build, bytes, token);

            var complete = await build.AdvanceAsync(bytes, () => false, token);
            if (!complete)
                await build.SuspendAsync();
            return complete;
        }
    }
}
