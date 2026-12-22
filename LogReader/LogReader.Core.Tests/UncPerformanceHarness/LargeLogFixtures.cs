namespace LogReader.Core.Tests.UncPerformance;

using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogReader.Core.Models;

internal sealed record LargeLogManifest(int SchemaVersion, string? UncDirectory, LargeLogFile[] Files);

internal sealed record LargeLogFile(FixtureFile Local, FixtureFile? Unc, int Lines, string OffsetDigest,
    int DenseStart, int[] WitnessLines);

internal static class LargeLogFixtures
{
    internal const int MiB = 1024 * 1024;
    internal const int NumberedRowsVersion = 2;
    internal const string Single = "large-single";
    internal const string Preview = "large-preview";
    internal const string Utf16 = "large-utf16";
    internal const string Utf16Be = "large-utf16-be";
    internal static readonly string[] Batch = ["large-256", "large-320", "large-384", "large-512"];
    private const string DumpEnd = " final-property=full-dump";
    private const string DumpPrefix = "properties UTF-8 café 🎫 ";
    private const string ShortPrefix = "info café ";
    private const string RowNumberFormat = "D10";
    private const int RowNumberWidth = 10;
    private static readonly string Dump = DumpPrefix +
        new string('p', 10_000 - DumpPrefix.Length - DumpEnd.Length) + DumpEnd;
    private static readonly string ShortLine = ShortPrefix + new string('a', 117);
    private static readonly string MediumLine = ShortPrefix + new string('m', 509);
    internal const string UnfinishedLine = "unfinished final property";
    private const int DenseLines = 110;

    internal static string GetDump(int line, bool numbered = true) => numbered
        ? string.Concat(DumpPrefix, line.ToString(RowNumberFormat, CultureInfo.InvariantCulture),
            Dump.AsSpan(DumpPrefix.Length + RowNumberWidth))
        : Dump;

    internal static bool IsTruncatedDump(string text) =>
        text.StartsWith(DumpPrefix, StringComparison.Ordinal) &&
        text.AsSpan(DumpPrefix.Length + RowNumberWidth).IndexOfAnyExcept('p') < 0;

    internal static async Task PrepareAsync(string localDirectory, string? approvedUncRoot, CancellationToken ct,
        bool utf16Only = false, bool navigationMatrix = false)
    {
        localDirectory = FixtureStore.RequireLocalPath(localDirectory);
        if (Directory.Exists(localDirectory))
            throw new InvalidOperationException("Use a fresh fixture directory.");
        Directory.CreateDirectory(localDirectory);
        string? uncDirectory = null;
        if (approvedUncRoot != null)
        {
            approvedUncRoot = RequireUncDirectory(approvedUncRoot);
            uncDirectory = Path.Combine(approvedUncRoot, "WeezTail-large-log-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(uncDirectory);
            FixtureStore.RejectReparsePoint(uncDirectory);
        }

        (string Label, long Bytes, FileEncoding Encoding)[] profiles = navigationMatrix
            ? [
                ("byte-small", 768L * 1024, FileEncoding.Utf8),
                ("byte-medium", 64L * MiB, FileEncoding.Utf8),
                ("byte-utf16", 64L * MiB, FileEncoding.Utf16Be),
                ("byte-over-1gib", 1280L * MiB, FileEncoding.Utf8),
                ("byte-3.5gib", 3584L * MiB, FileEncoding.Utf8),
                ("byte-near-5gb", 4_900_000_000, FileEncoding.Utf8)
            ]
            : utf16Only
            ? [(Utf16, 16L * MiB, FileEncoding.Utf16), (Utf16Be, 16L * MiB, FileEncoding.Utf16Be)]
            : [
                (Single, 3584L * MiB, FileEncoding.Utf8),
                (Batch[0], 256L * MiB, FileEncoding.Utf8),
                (Batch[1], 320L * MiB, FileEncoding.Utf8),
                (Batch[2], 384L * MiB, FileEncoding.Utf8),
                (Batch[3], 512L * MiB, FileEncoding.Utf8),
                (Preview, 2L * MiB, FileEncoding.Utf8),
                (Utf16, 3L * MiB, FileEncoding.Utf16)
            ];
        var files = new List<LargeLogFile>();
        foreach (var (label, bytes, encoding) in profiles)
        {
            var localPath = FixtureStore.RequireDescendant(localDirectory, Path.Combine(localDirectory, label + ".log"));
            var expected = Generate(localPath, bytes, encoding, ct, navigationMatrix);
            var local = await FixtureStore.CaptureLargeAsync(label, localPath, encoding, true, null, ct);
            FixtureFile? remote = null;
            if (uncDirectory != null && (navigationMatrix || utf16Only || encoding != FileEncoding.Utf16))
            {
                var remotePath = FixtureStore.RequireDescendant(uncDirectory, Path.Combine(uncDirectory, label + ".log"));
                await using (var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, MiB, true))
                await using (var destination = new FileStream(remotePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, MiB, true))
                    await source.CopyToAsync(destination, MiB, ct);
                remote = await FixtureStore.CaptureLargeAsync(label, remotePath, encoding, true, uncDirectory, ct);
                if (remote.Sha256 != local.Sha256 || remote.Bytes != local.Bytes)
                    throw new IOException("Staged fixture differs from the local copy.");
            }
            files.Add(new(local, remote, expected.Lines, expected.OffsetDigest, expected.DenseStart, expected.WitnessLines));
        }

        await using var manifest = new FileStream(Path.Combine(localDirectory, "manifest.private.json"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(manifest, new LargeLogManifest(NumberedRowsVersion, uncDirectory, files.ToArray()),
            FixtureStore.Json, ct);
    }

    internal static async Task<LargeLogManifest> ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(FixtureStore.RequireLocalPath(path));
        var manifest = await JsonSerializer.DeserializeAsync<LargeLogManifest>(stream, FixtureStore.Json, ct);
        if (manifest?.SchemaVersion is not (1 or NumberedRowsVersion) || manifest.Files is not { Length: > 0 })
            throw new InvalidOperationException("Invalid large-log fixture manifest.");
        return manifest;
    }

    internal static async Task VerifyAsync(LargeLogManifest manifest, bool hashContent, CancellationToken ct)
    {
        if (manifest.UncDirectory != null)
            RequireUncDirectory(manifest.UncDirectory);
        foreach (var file in manifest.Files)
        {
            await VerifyFileAsync(file.Local, null, hashContent, ct);
            if (file.Unc != null)
            {
                if (manifest.UncDirectory == null || file.Unc.Bytes != file.Local.Bytes ||
                    file.Unc.Sha256 != file.Local.Sha256)
                    throw new IOException("Invalid UNC fixture provenance.");
                await VerifyFileAsync(file.Unc, manifest.UncDirectory, hashContent, ct);
            }
        }
    }

    internal static async Task VerifyFileAsync(FixtureFile expected, string? uncDirectory, bool hashContent, CancellationToken ct)
    {
        var actual = await FixtureStore.CaptureLargeAsync(expected.Label, expected.Path, expected.Encoding,
            hashContent, uncDirectory, ct);
        if (actual.Identity != expected.Identity || actual.Bytes != expected.Bytes || actual.WriteTicks != expected.WriteTicks ||
            expected.Sha256.Length == 0 || hashContent && actual.Sha256 != expected.Sha256)
            throw new IOException("Large-log fixture changed.");
    }

    internal static string RequireUncDirectory(string path)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!path.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            directory.Length <= Path.TrimEndingDirectorySeparator(Path.GetPathRoot(directory)!).Length)
            throw new ArgumentException("Use an explicit UNC test folder below the share root.");
        FixtureStore.RejectReparsePoint(directory);
        return directory;
    }

    internal static (int Lines, string OffsetDigest, int DenseStart, int[] WitnessLines) Generate(
        string path, long size, FileEncoding encoding, CancellationToken ct, bool navigationMatrix = false)
    {
        var utf16 = encoding is FileEncoding.Utf16 or FileEncoding.Utf16Be;
        var textEncoding = encoding switch
        {
            FileEncoding.Utf16 => Encoding.Unicode,
            FileEncoding.Utf16Be => Encoding.BigEndianUnicode,
            _ => new UTF8Encoding(false)
        };
        var preamble = textEncoding.GetPreamble();
        var shortLine = textEncoding.GetBytes(ShortLine + "\r\n");
        var mediumLine = navigationMatrix ? textEncoding.GetBytes(MediumLine + "\r\n") : [];
        var longLine = navigationMatrix ? textEncoding.GetBytes(ShortPrefix + new string('l', 1990) + "\r\n") : [];
        var dumpLine = textEncoding.GetBytes(Dump + "\r\n");
        var shortNumberOffset = textEncoding.GetByteCount(ShortPrefix);
        var dumpNumberOffset = textEncoding.GetByteCount(DumpPrefix);
        var ending = textEncoding.GetBytes("\r\n");
        var unfinished = textEncoding.GetBytes(UnfinishedLine);
        var denseLines = navigationMatrix ? (int)Math.Min(DenseLines, size / (4L * dumpLine.Length)) : DenseLines;
        var denseBytes = (long)denseLines * dumpLine.Length + unfinished.Length;
        if (size <= denseBytes || utf16 && (size & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(size));
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, MiB);
        using var offsetHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var offsets = new byte[64 * 1024];
        var offsetBytes = 0;
        output.Write(preamble);
        long position = preamble.Length;
        var lines = 0;
        var witnesses = new List<int>();
        long[] boundaries = navigationMatrix ? [64L * 1024, 4L * MiB, 2048L * MiB, 4096L * MiB] : [64L * 1024, 4L * MiB, 2048L * MiB];
        foreach (var boundary in boundaries)
        {
            var start = boundary - dumpLine.Length / 2;
            if (utf16)
                start &= ~1L;
            if (start <= position || start + dumpLine.Length >= size - denseBytes)
                continue;
            Fill(start);
            witnesses.Add(lines);
            WriteNumberedLine(dumpLine, dumpNumberOffset);
        }
        Fill(size - denseBytes);
        var denseStart = lines;
        witnesses.Add(denseStart);
        for (var i = 0; i < denseLines; i++)
            WriteNumberedLine(dumpLine, dumpNumberOffset);
        WriteLine(unfinished);
        offsetHash.AppendData(offsets.AsSpan(0, offsetBytes));
        return (lines, Convert.ToHexString(offsetHash.GetHashAndReset()), denseStart, witnesses.ToArray());

        void Fill(long target)
        {
            var group = 0;
            while (target - position >= shortLine.Length + ending.Length)
            {
                if (++group % 64 == 0 && target - position >= dumpLine.Length + ending.Length)
                    WriteNumberedLine(dumpLine, dumpNumberOffset);
                else if (navigationMatrix && group % 31 == 0 && target - position >= longLine.Length + ending.Length)
                    WriteNumberedLine(longLine, shortNumberOffset);
                else if (navigationMatrix && group % 7 == 0 && target - position >= mediumLine.Length + ending.Length)
                    WriteNumberedLine(mediumLine, shortNumberOffset);
                else
                    WriteNumberedLine(shortLine, shortNumberOffset);
            }
            var remaining = checked((int)(target - position));
            if (remaining == 0)
                return;
            if (remaining < ending.Length)
                throw new InvalidOperationException("Fixture line alignment failed.");
            var characters = (remaining - ending.Length) / (utf16 ? 2 : 1);
            WriteLine(textEncoding.GetBytes(new string('s', characters) + "\r\n"));
        }

        void WriteNumberedLine(byte[] bytes, int numberOffset)
        {
            // Replace fixed-width ASCII filler in place to preserve byte offsets in every encoding.
            Span<char> number = stackalloc char[RowNumberWidth];
            lines.TryFormat(number, out _, RowNumberFormat, CultureInfo.InvariantCulture);
            textEncoding.GetBytes(number, bytes.AsSpan(numberOffset));
            WriteLine(bytes);
        }

        void WriteLine(byte[] bytes)
        {
            if ((lines & 8191) == 0)
                ct.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt64LittleEndian(offsets.AsSpan(offsetBytes, sizeof(long)), position);
            offsetBytes += sizeof(long);
            if (offsetBytes == offsets.Length)
            {
                offsetHash.AppendData(offsets);
                offsetBytes = 0;
            }
            output.Write(bytes);
            position += bytes.Length;
            lines++;
        }
    }
}
