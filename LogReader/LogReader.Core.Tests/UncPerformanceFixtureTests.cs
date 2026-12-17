namespace LogReader.Core.Tests;

using LogReader.Core.Tests.UncPerformance;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;
using System.Buffers.Binary;
using System.Security.Cryptography;

public sealed class UncPerformanceFixtureTests
{
    [Fact]
    public async Task SearchMatchingRecipes_ValidateResultsAndCleanUpFixtures()
    {
        var root = Directory.CreateTempSubdirectory("WeezTail-search-");
        try
        {
            foreach (var workload in SearchMatchingMeasurements.Workloads)
            {
                var sample = await SearchMatchingMeasurements.MeasureAsync(root.FullName, workload with { Lines = 4097 }, default);
                Assert.Equal(workload.Label, sample.Label);
                Assert.Equal(64, sample.FixtureSha256.Length);
                Assert.Equal(64, sample.ExactResultSha256.Length);
                Assert.Equal(workload.HitInterval == 0, sample.MatchingLines == 0);
                Assert.Equal(sample.MatchingLines * (workload.Repeated ? 2 : 1), sample.Occurrences);
            }
            Assert.Empty(root.EnumerateFileSystemInfos());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(FileEncoding.Utf8)]
    [InlineData(FileEncoding.Utf16)]
    [InlineData(FileEncoding.Utf16Be)]
    public async Task LargeLogRecipe_PreservesOffsetsAndFullDumpsAcrossInteractiveTurns(FileEncoding encoding)
    {
        var root = Path.Combine(Path.GetTempPath(), "WeezTail-large-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "fixture.log");
            const int length = 8 * LargeLogFixtures.MiB;
            var expected = LargeLogFixtures.Generate(path, length, encoding, default);
            using var scope = AppPaths.BeginTestScope(rootPath: root, localCacheDirectory: Path.Combine(root, "Cache"));
            var reader = new ChunkedLogReaderService();
            await using var build = await ((IInteractiveLogReaderService)reader).CreateIndexBuildAsync(path, encoding, default);
            while (!await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, () => false, default))
                await build.SuspendAsync();
            using var index = build.TakeCompletedIndex();
            Assert.Equal(length, index.FileSize);
            Assert.Equal(expected.Lines, index.LineCount);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var bytes = new byte[sizeof(long)];
            for (var line = 0; line < index.LineCount; line++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(bytes, index.LineOffsets[line]);
                digest.AppendData(bytes);
            }
            Assert.Equal(expected.OffsetDigest, Convert.ToHexString(digest.GetHashAndReset()));
            foreach (var line in expected.WitnessLines)
                Assert.Equal(LargeLogFixtures.GetDump(line), await reader.ReadLineAsync(path, index, line, encoding));
            var denseRows = await reader.ReadLinesAsync(path, index, expected.DenseStart, 110, encoding);
            Assert.Equal(110, denseRows.Count);
            Assert.Equal(denseRows.Count, denseRows.Distinct().Count());
            Assert.Equal(denseRows, Enumerable.Range(expected.DenseStart, denseRows.Count).Select(line => LargeLogFixtures.GetDump(line)));
            var shortRows = await reader.ReadLinesAsync(path, index, 30, 30, encoding);
            Assert.Equal(30, shortRows.Count);
            Assert.Equal(shortRows.Count, shortRows.Distinct().Count());
            Assert.Equal("unfinished final property", await reader.ReadLineAsync(path, index, index.LineCount - 1, encoding));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(@"\\mint-serv\Plex Media\Test\file.log")]
    [InlineData(@"\\MINT-SERV\plex media\test\child\file.log")]
    public void DescendantCheck_AcceptsOnlySeparatorBoundedPaths(string path)
        => Assert.Equal(path, FixtureStore.RequireDescendant(FixtureStore.AllowedUncRoot, path));

    [Theory]
    [InlineData(@"\\mint-serv\Plex Media\Test")]
    [InlineData(@"\\mint-serv\Plex Media\Testing\file.log")]
    [InlineData(@"\\mint-serv\Plex Media\Test\..\sibling\file.log")]
    [InlineData(@"\\mint-serv\Plex Media\other\file.log")]
    [InlineData(@"\\other\share\Test\file.log")]
    [InlineData(@"C:\Test\file.log")]
    public void DescendantCheck_RejectsRootParentSiblingAndOtherHostsWithoutAccess(string path)
        => Assert.Throws<InvalidOperationException>(() => FixtureStore.RequireDescendant(FixtureStore.AllowedUncRoot, path));

    [Fact]
    public async Task FixturePreparation_RejectsRemoteOutputBeforeAnyAccess()
        => await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FixtureStore.PrepareAsync(@"\\other\share\new-fixture", false, default));

    [Theory]
    [InlineData(@"\\other\share\file.log")]
    [InlineData("//other/share/file.log")]
    public async Task EvidenceCapture_RejectsUnauthorizedUncBeforeAnyAccess(string path)
        => await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FixtureStore.CaptureAsync("unc-test", path, FileEncoding.Utf8, true, default));

    [Fact]
    public async Task FixturePreparation_DoesNotOverwriteExistingEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), "WeezTail-unc-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sentinel = Path.Combine(root, "sentinel");
            await File.WriteAllTextAsync(sentinel, "preserve");
            await Assert.ThrowsAsync<InvalidOperationException>(() => FixtureStore.PrepareAsync(root, false, default));
            Assert.Equal("preserve", await File.ReadAllTextAsync(sentinel));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("append")]
    [InlineData("rewrite")]
    [InlineData("replacement")]
    public async Task FixtureEvidence_RejectsChangedContentOrGeneration(string mutation)
    {
        var root = Path.Combine(Path.GetTempPath(), "WeezTail-unc-evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "fixture.log");
            await File.WriteAllTextAsync(path, "needle one\n");
            var fixture = await FixtureStore.CaptureAsync("local-test", path, FileEncoding.Utf8, true, default);
            await FixtureStore.VerifyAsync(fixture, true, default);
            if (mutation == "append")
                await File.AppendAllTextAsync(path, "two\n");
            else if (mutation == "rewrite")
            {
                await File.WriteAllTextAsync(path, "needle two\n");
                File.SetLastWriteTimeUtc(path, new DateTime(fixture.WriteTicks, DateTimeKind.Utc));
            }
            else
            {
                var replacement = Path.Combine(root, "replacement.log");
                await File.WriteAllTextAsync(replacement, "needle one\n");
                File.SetLastWriteTimeUtc(replacement, new DateTime(fixture.WriteTicks, DateTimeKind.Utc));
                File.Move(replacement, path, overwrite: true);
            }
            await Assert.ThrowsAsync<IOException>(() => FixtureStore.VerifyAsync(fixture, true, default));
        }
        finally { Directory.Delete(root, true); }
    }
}
