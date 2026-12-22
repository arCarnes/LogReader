namespace LogReader.Core.Tests.UncPerformance;

using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal static class ByteFramingBaseline
{
    internal sealed record Difference(string Builder, string Field, int? Row, long? Expected, long? Actual);
    internal sealed record ExpectedRow(long Start, long ContentEnd, long NextStart, int Characters, string TextSha256);
    internal sealed record Result(string Fixture, string Encoding, long FileBytes, long DecodableExtent,
        string FixtureSha256, ExpectedRow[] Expected, Difference[] Differences);

    internal static async Task RunAsync(string output, CancellationToken ct)
    {
        output = FixtureStore.RequireLocalPath(output);
        if (File.Exists(output))
            throw new IOException("Reports cannot overwrite evidence.");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var root = Path.Combine(Path.GetDirectoryName(output)!, "ByteFraming-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var scope = AppPaths.BeginTestScope(rootPath: root, localCacheDirectory: Path.Combine(root, "Cache"));
        var results = new List<Result>();
        foreach (var fixture in ByteFramingFixtures.Create())
        {
            var path = Path.Combine(root, fixture.Name + ".log");
            await File.WriteAllBytesAsync(path, fixture.Bytes, ct);
            var differences = await CompareAsync(path, fixture, ct);
            results.Add(new(fixture.Name, fixture.Encoding.ToString(), fixture.Bytes.LongLength, fixture.Extent,
                Hash(fixture.Bytes), fixture.Rows.Select(row => new ExpectedRow(row.Start, row.ContentEnd, row.NextStart,
                    row.Text.Length, Hash(Encoding.UTF8.GetBytes(row.Text)))).ToArray(), differences));
        }

        await using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, new
        {
            schemaVersion = 1, recipe = "byte-framing-rows-v1", fixtures = results
        }, FixtureStore.Json, ct);
    }

    internal static async Task<Difference[]> CompareAsync(string path, ByteFramingFixtures.Fixture fixture, CancellationToken ct)
    {
        var reader = new ChunkedLogReaderService();
        var differences = new List<Difference>();
        using (var plain = await reader.BuildIndexAsync(path, fixture.Encoding, ct))
            await CompareIndexAsync("plain", plain);

        await using var build = await ((IInteractiveLogReaderService)reader).CreateIndexBuildAsync(path, fixture.Encoding, ct);
        while (!await build.AdvanceAsync(64 * 1024, static () => false, ct))
            await build.SuspendAsync();
        using var interactive = build.TakeCompletedIndex();
        await CompareIndexAsync("interactive", interactive);
        return differences.ToArray();

        async Task CompareIndexAsync(string builder, LineIndex index)
        {
            Check("extent", null, fixture.Extent, index.FileSize);
            Check("line-count", null, fixture.Rows.Length, index.LineCount);
            var count = Math.Min(fixture.Rows.Length, index.LineCount);
            var actual = await reader.ReadLinesAsync(path, index, 0, count, fixture.Encoding, ct);
            Check("read-count", null, count, actual.Count);
            for (var row = 0; row < count; row++)
            {
                var expected = fixture.Rows[row];
                var ordinal = row + 1;
                Check("start", ordinal, expected.Start, index.LineOffsets[row]);
                Check("next-start", ordinal, expected.NextStart, ordinal < index.LineCount ? index.LineOffsets[ordinal] : index.FileSize);
                if (row < actual.Count && !string.Equals(expected.Text, actual[row], StringComparison.Ordinal))
                    differences.Add(new(builder, "text", ordinal, expected.Text.Length, actual[row].Length));
            }

            void Check(string field, int? row, long expected, long actualValue)
            {
                if (expected != actualValue)
                    differences.Add(new(builder, field, row, expected, actualValue));
            }
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
