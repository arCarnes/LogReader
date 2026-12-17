namespace LogReader.Core.Tests;

using System.Text;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

public sealed class InteractiveLogReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WeezTail-interactive-" + Guid.NewGuid().ToString("N"));
    private readonly IDisposable _scope;

    public InteractiveLogReaderTests()
    {
        Directory.CreateDirectory(_root);
        _scope = AppPaths.BeginTestScope(rootPath: _root, localCacheDirectory: Path.Combine(_root, "Cache"));
    }

    [Theory]
    [InlineData(FileEncoding.Utf8)]
    [InlineData(FileEncoding.Utf8Bom)]
    [InlineData(FileEncoding.Ansi)]
    [InlineData(FileEncoding.Utf16)]
    [InlineData(FileEncoding.Utf16Be)]
    public async Task SuspendedIndex_MatchesExistingReaderAcrossEncodingAndNewlineBoundaries(FileEncoding encoding)
    {
        var path = await WriteAsync(string.Concat(Enumerable.Range(0, MappedLineOffsets.InitialBuildFlushThreshold + 1)
            .Select(i => $"row {i} café" + (i % 3 == 0 ? "\r\n" : i % 3 == 1 ? "\r" : "\n"))) + "unfinished", encoding);
        var reader = new ChunkedLogReaderService();
        using var expected = await reader.BuildIndexAsync(path, encoding);
        await using var build = await ((IInteractiveLogReaderService)reader).CreateIndexBuildAsync(path, encoding, default);
        var previous = 0L;
        while (!await build.AdvanceAsync(65535, () => false, default))
        {
            Assert.True(build.Progress.ProcessedBytes >= previous);
            previous = build.Progress.ProcessedBytes;
            await build.SuspendAsync();
            Assert.Throws<InvalidOperationException>(() => build.TakeCompletedIndex());
        }
        Assert.Equal(1, build.Progress.Attempt);
        using var actual = build.TakeCompletedIndex();
        Assert.Equal(expected.FileSize, actual.FileSize);
        Assert.Equal(expected.LineCount, actual.LineCount);
        for (var i = 0; i < actual.LineCount; i++) Assert.Equal(expected.LineOffsets[i], actual.LineOffsets[i]);
        Assert.Throws<InvalidOperationException>(() => build.TakeCompletedIndex());
    }

    [Fact]
    public async Task PriorityYield_DoesNotAdvanceAndResumptionKeepsCompletedBytes()
    {
        var path = await WriteAsync(new string('x', 200000) + "\r\nlast", FileEncoding.Utf8);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        await using var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        Assert.False(await build.AdvanceAsync(65536, () => true, default));
        Assert.Equal(0, build.Progress.ProcessedBytes);
        Assert.False(await build.AdvanceAsync(65536, () => false, default));
        await build.SuspendAsync();
        Assert.Equal(65536, build.Progress.ProcessedBytes);
        Assert.False(await build.AdvanceAsync(65536, () => false, default));
        Assert.Equal(131072, build.Progress.ProcessedBytes);
        Assert.Equal(1, build.Progress.Attempt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialHandle_RevalidatesRewriteBeforeFirstQuantum(bool growth)
    {
        var path = await WriteAsync("old\n" + new string('a', 100_000), FileEncoding.Utf8);
        var reader = new ChunkedLogReaderService();
        await using var build = await ((IInteractiveLogReaderService)reader).CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        // Retain the initial handle, then change its file before the first scan. No suspension
        // or reopen may be relied on to discard preamble buffering or detect the rewrite.
        await File.WriteAllTextAsync(path, "new\nrow\n" + new string('b', growth ? 150_000 : 99_996));
        using var expected = await reader.BuildIndexAsync(path, FileEncoding.Utf8);
        while (!await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, () => false, default))
            await build.SuspendAsync();
        Assert.Equal(2, build.Progress.Attempt);
        using var actual = build.TakeCompletedIndex();
        Assert.Equal(expected.FileSize, actual.FileSize);
        Assert.Equal(expected.LineCount, actual.LineCount);
        for (var i = 0; i < actual.LineCount; i++) Assert.Equal(expected.LineOffsets[i], actual.LineOffsets[i]);
    }

    [Fact]
    public async Task ResumedHandle_MetadataFailureRemainsOwnedUntilBuildDisposal()
    {
        var path = await WriteAsync("seed\n", FileEncoding.Utf8);
        var failMetadata = false;
        var closedByBuild = false;
        Microsoft.Win32.SafeHandles.SafeFileHandle? resumedHandle = null;
        var reader = new ChunkedLogReaderService(stream =>
        {
            if (!failMetadata) return ChunkedLogReaderService.GetLastWriteTimeUtc(stream);
            resumedHandle = stream.SafeFileHandle;
            throw new InvalidOperationException("Controlled metadata failure.");
        });
        var build = await ((IInteractiveLogReaderService)reader).CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        try
        {
            await build.SuspendAsync();
            failMetadata = true;
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, () => false, default));
        }
        finally
        {
            try { await build.DisposeAsync(); }
            finally
            {
                closedByBuild = resumedHandle?.IsClosed == true;
                resumedHandle?.Dispose(); // Clean up the reproduced native leak even after an assertion fails.
            }
        }
        Assert.NotNull(resumedHandle);
        Assert.True(closedByBuild);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InteractiveIndex_AppendKeepsFrozenExtent(bool suspend)
    {
        var path = await WriteAsync(new string('x', 100000) + "\nlast", FileEncoding.Utf8);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        await using var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        var extent = build.Progress.TotalBytes;
        await build.AdvanceAsync(65536, () => false, default);
        if (suspend)
            await build.SuspendAsync();
        await File.AppendAllTextAsync(path, "\nappended");
        while (!await build.AdvanceAsync(65536, () => false, default)) { }
        using var index = build.TakeCompletedIndex();
        Assert.Equal(extent, index.FileSize);
        Assert.Equal(2, index.LineCount);
        Assert.Equal(1, build.Progress.Attempt);
    }

    [Fact]
    public async Task SuspendedIndex_SameLengthRewriteAtCheckpointRestartsWithFreshMetadata()
    {
        const int quantum = 65536;
        var path = await WriteAsync(new string('x', quantum + 10), FileEncoding.Utf8);
        var originalTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, originalTime);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        await using var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        Assert.False(await build.AdvanceAsync(quantum, () => false, default));
        await build.SuspendAsync();

        // Preserve identity, length and prefix. Only the write time signals a boundary recheck.
        using (var writer = File.OpenWrite(path))
        {
            writer.Position = quantum - 1;
            writer.WriteByte((byte)'\n');
        }
        var changedTime = originalTime.AddMinutes(1);
        File.SetLastWriteTimeUtc(path, changedTime);

        Assert.False(await build.AdvanceAsync(quantum, () => false, default));
        Assert.Equal(2, build.Progress.Attempt);
        Assert.True(await build.AdvanceAsync(quantum, () => false, default));
        using var index = build.TakeCompletedIndex();
        Assert.Equal(changedTime, index.LastWriteTimeUtc);
        Assert.Equal(2, index.LineCount);
        Assert.Equal(quantum, index.LineOffsets[1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InteractiveIndex_ChangingTimestampWithStableContentDoesNotRestart(bool suspend)
    {
        var path = await WriteAsync(new string('x', 200000) + "\nlast", FileEncoding.Utf8);
        var timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var reader = new ChunkedLogReaderService(_ => timestamp);
        await using var build = await ((IInteractiveLogReaderService)reader).CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        Assert.False(await build.AdvanceAsync(65536, () => false, default));
        if (suspend) await build.SuspendAsync();
        timestamp = timestamp.AddSeconds(1);
        Assert.False(await build.AdvanceAsync(65536, () => false, default));
        if (suspend) await build.SuspendAsync();
        timestamp = timestamp.AddSeconds(1);
        while (!await build.AdvanceAsync(65536, () => false, default)) { }
        using var actual = build.TakeCompletedIndex();
        using var expected = await reader.BuildIndexAsync(path, FileEncoding.Utf8);
        Assert.Equal(1, build.Progress.Attempt);
        Assert.Equal(expected.FileSize, actual.FileSize);
        Assert.Equal(expected.LineCount, actual.LineCount);
        for (var i = 0; i < expected.LineCount; i++)
            Assert.Equal(expected.LineOffsets[i], actual.LineOffsets[i]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InteractiveIndex_ReplacementRestartsAndNeverReturnsOldOffsets(bool suspend)
    {
        var path = await WriteAsync(new string('x', 100000) + "\nold", FileEncoding.Utf8);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        await using var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        await build.AdvanceAsync(65536, () => false, default);
        if (suspend)
            await build.SuspendAsync();
        File.Move(path, path + ".old");
        await File.WriteAllTextAsync(path, "new\nfile");
        while (!await build.AdvanceAsync(65536, () => false, default)) { }
        using var index = build.TakeCompletedIndex();
        Assert.Equal(2, build.Progress.Attempt);
        Assert.Equal(8, index.FileSize);
        Assert.Equal(4, index.LineOffsets[1]);
    }

    [Theory]
    [InlineData(FileEncoding.Utf8)]
    [InlineData(FileEncoding.Utf8Bom)]
    [InlineData(FileEncoding.Ansi)]
    [InlineData(FileEncoding.Utf16)]
    [InlineData(FileEncoding.Utf16Be)]
    public async Task Preview_RetainsLatestLinesAndExactByteAnchors(FileEncoding encoding)
    {
        var path = await WriteAsync(string.Concat(Enumerable.Range(0, 400)
            .Select(i => $"row {i} café" + (i % 3 == 0 ? "\r\n" : i % 3 == 1 ? "\r" : "\n"))) + "unfinished", encoding);
        var reader = new ChunkedLogReaderService();
        var preview = await ((IInteractiveLogReaderService)reader).ReadRecentPreviewAsync(path, encoding, default);
        Assert.True(preview.IsAvailable);
        Assert.Equal(200, preview.Lines.Count);
        Assert.StartsWith("row 201", preview.Lines[0].Text);
        Assert.Equal("unfinished", preview.Lines[^1].Text);
        using var index = await reader.BuildIndexAsync(path, encoding);
        for (var i = 0; i < preview.Lines.Count; i++)
        {
            Assert.Equal(index.LineOffsets[201 + i], preview.Lines[i].ByteOffset);
            Assert.False(preview.Lines[i].IsTruncated);
        }
    }

    [Fact]
    public async Task Preview_WindowAndCharacterBounds_AreIndependentOfFileSize()
    {
        var path = await WriteAsync(new string('x', 2 * 1024 * 1024) + "\n" +
            string.Concat(Enumerable.Range(0, 200).Select(i => new string('z', 6000) + "\n")), FileEncoding.Utf8);
        var preview = await ((IInteractiveLogReaderService)new ChunkedLogReaderService())
            .ReadRecentPreviewAsync(path, FileEncoding.Utf8, default);
        Assert.True(preview.IsAvailable);
        Assert.InRange(preview.BytesRead, 1, InteractiveLogLoadLimits.PreviewBytes + InteractiveLogLoadLimits.PreviewValidationBytes);
        Assert.InRange(preview.Lines.Count, 1, 200);
        Assert.All(preview.Lines, line => Assert.InRange(line.Text.Length, 0, 4096));
        Assert.True(preview.Lines.Sum(line => line.Text.Length) <= 200000);
        Assert.All(preview.Lines, line => Assert.True(line.IsTruncated));
    }

    [Fact]
    public async Task Preview_SingleOversizedPartialLine_IsUnavailable()
    {
        var path = await WriteAsync(new string('x', 2 * 1024 * 1024), FileEncoding.Utf8);
        var preview = await ((IInteractiveLogReaderService)new ChunkedLogReaderService())
            .ReadRecentPreviewAsync(path, FileEncoding.Utf8, default);
        Assert.False(preview.IsAvailable);
        Assert.Empty(preview.Lines);
    }

    [Fact]
    public async Task Preview_UnknownIdentity_IsWithheld()
    {
        var path = await WriteAsync("secret-looking synthetic content", FileEncoding.Utf8);
        var reader = new ChunkedLogReaderService(ChunkedLogReaderService.GetLastWriteTimeUtc, _ => FileGenerationToken.Unknown);
        var preview = await ((IInteractiveLogReaderService)reader).ReadRecentPreviewAsync(path, FileEncoding.Utf8, default);
        Assert.False(preview.IsAvailable);
        Assert.Empty(preview.Lines);
    }

    [Theory]
    [InlineData(FileEncoding.Utf8Bom)]
    [InlineData(FileEncoding.Utf16)]
    [InlineData(FileEncoding.Utf16Be)]
    public async Task EmptyAndBomOnly_AreUsableEmptySnapshots(FileEncoding encoding)
    {
        var path = await WriteAsync("", encoding);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        var preview = await reader.ReadRecentPreviewAsync(path, encoding, default);
        Assert.True(preview.IsAvailable);
        Assert.Empty(preview.Lines);
        await using var build = await reader.CreateIndexBuildAsync(path, encoding, default);
        Assert.True(await build.AdvanceAsync(65536, () => false, default));
        using var index = build.TakeCompletedIndex();
        Assert.Equal(0, index.LineCount);
    }

    [Theory]
    [InlineData(65_535, 1)]
    [InlineData(65_536, 1)]
    [InlineData(65_537, 2)]
    [InlineData(131_071, 2)]
    [InlineData(131_072, 2)]
    [InlineData(131_073, 3)]
    [InlineData(2_097_152, 32)]
    public async Task InteractiveIndex_MapsBatchesAndTrimsFinalNewline(int lines, int mappings)
    {
        var path = await WriteAsync(new string('\n', lines), FileEncoding.Utf8);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        using var diagnostics = new InteractiveIndexDiagnostics();
        await using var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        var start = build.Progress.ProcessedBytes;
        while (!await build.AdvanceAsync(65_536, () => false, default))
            await build.SuspendAsync();
        using var index = build.TakeCompletedIndex();
        Assert.Equal(mappings, diagnostics.GetCallCount(InteractiveIndexOperation.OffsetWriteAndMap));
        Assert.Equal(lines, index.LineCount);
        for (var i = 0; i < lines; i++)
            Assert.Equal(start + i, index.LineOffsets[i]);
    }

    [Fact]
    public async Task CompletedIndex_UsesTailThresholdAndRollsBackFailedAppendAcrossRemap()
    {
        const int initialLines = MappedLineOffsets.InitialBuildFlushThreshold + 7;
        const int tail = MappedLineOffsets.OverflowFlushThreshold;
        var path = await WriteAsync(new string('\n', initialLines), FileEncoding.Utf8);
        var reader = new ChunkedLogReaderService();
        using var diagnostics = new InteractiveIndexDiagnostics();
        await using var build = await ((IInteractiveLogReaderService)reader).CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        Assert.True(await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, () => false, default));
        using var index = build.TakeCompletedIndex();
        var originalSize = index.FileSize;
        var mapped = Assert.Single(Directory.GetFiles(_root, "idx_*.bin", SearchOption.AllDirectories));
        Assert.Equal(initialLines * sizeof(long), new FileInfo(mapped).Length);

        await File.AppendAllTextAsync(path, new string('\n', tail - 1) + "last");
        var generationCalls = 0;
        var interrupted = new ChunkedLogReaderService(ChunkedLogReaderService.GetLastWriteTimeUtc,
            _ => Interlocked.Increment(ref generationCalls) == 1
                ? index.GenerationToken
                : throw new OperationCanceledException("Generation validation canceled."));
        await Assert.ThrowsAsync<OperationCanceledException>(() => interrupted.UpdateIndexAsync(path, index, FileEncoding.Utf8));
        Assert.Equal(3, diagnostics.GetCallCount(InteractiveIndexOperation.OffsetWriteAndMap));
        Assert.Equal(initialLines, index.LineCount);
        Assert.Equal(originalSize, index.FileSize);
        Assert.Equal(originalSize - 1, index.LineOffsets[^1]);

        Assert.Same(index, await reader.UpdateIndexAsync(path, index, FileEncoding.Utf8));
        Assert.Equal(4, diagnostics.GetCallCount(InteractiveIndexOperation.OffsetWriteAndMap));
        Assert.Equal(initialLines + tail, index.LineCount);
        Assert.Equal(originalSize + tail - 1, index.LineOffsets[^1]);
        Assert.Equal(index.LineCount * sizeof(long), new FileInfo(mapped).Length);
        Assert.Equal("last", await reader.ReadLineAsync(path, index, index.LineCount - 1, FileEncoding.Utf8));
    }

    [Theory]
    [InlineData(32_768, false)]
    [InlineData(65_535, true)]
    [InlineData(100_000, true)]
    public async Task Cancellation_DisposesOwnedMappedOffsets(int bytes, bool spilled)
    {
        var path = await WriteAsync(new string('\n', 131_072), FileEncoding.Utf8);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        using var diagnostics = new InteractiveIndexDiagnostics();
        await using (var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default))
        {
            Assert.False(await build.AdvanceAsync(bytes, () => false, default));
            Assert.Equal(spilled ? 1 : 0, diagnostics.GetCallCount(InteractiveIndexOperation.OffsetWriteAndMap));
            if (spilled)
                Assert.Single(Directory.GetFiles(_root, "idx_*.bin", SearchOption.AllDirectories));
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await build.AdvanceAsync(65536, () => false, cancellation.Token));
        }
        Assert.Equal(0, diagnostics.ActiveScanHandles);
        Assert.Empty(Directory.GetFiles(_root, "idx_*.bin", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Preview_ReplacementBetweenReadAndDecode_IsRejectedAtPublication()
    {
        var path = await WriteAsync("old\ncontent", FileEncoding.Utf8);
        var calls = 0;
        var reader = new ChunkedLogReaderService(ChunkedLogReaderService.GetLastWriteTimeUtc, stream =>
        {
            if (++calls == 2)
            {
                File.Move(path, path + ".old");
                File.WriteAllText(path, "new\ncontent");
            }
            return FileGenerationTokenProvider.Capture(stream);
        });
        var preview = await ((IInteractiveLogReaderService)reader).ReadRecentPreviewAsync(path, FileEncoding.Utf8, default);
        Assert.False(preview.IsAvailable);
        Assert.Empty(preview.Lines);
    }

    [Theory]
    [InlineData(FileEncoding.Utf8)]
    [InlineData(FileEncoding.Utf8Bom)]
    [InlineData(FileEncoding.Ansi)]
    [InlineData(FileEncoding.Utf16)]
    [InlineData(FileEncoding.Utf16Be)]
    public async Task Preview_TailWindowInsideMultibyteText_DropsThePartialLeadingLine(FileEncoding encoding)
    {
        var leading = string.Concat(Enumerable.Repeat("café 😀", 400000)) + "\r\n";
        var suffix = "safe café\r\nlast";
        var path = await WriteAsync(leading + suffix, encoding);
        var codec = EncodingHelper.GetEncoding(encoding);
        var preview = await ((IInteractiveLogReaderService)new ChunkedLogReaderService())
            .ReadRecentPreviewAsync(path, encoding, default);
        Assert.True(preview.IsAvailable);
        Assert.Equal(new[] { "safe café", "last" }, preview.Lines.Select(line => line.Text));
        Assert.Equal(codec.GetPreamble().Length + codec.GetByteCount(leading), preview.Lines[0].ByteOffset);
        Assert.InRange(preview.BytesRead, 1, InteractiveLogLoadLimits.PreviewBytes + InteractiveLogLoadLimits.PreviewValidationBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InteractiveIndex_ShrinkRestartsWithoutPublishingOldOffsets(bool suspend)
    {
        var path = await WriteAsync(new string('\n', 100000) + "old", FileEncoding.Utf8);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        await using var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        Assert.False(await build.AdvanceAsync(65536, () => false, default));
        var oldMapping = Assert.Single(Directory.GetFiles(_root, "idx_*.bin", SearchOption.AllDirectories));
        if (suspend)
            await build.SuspendAsync();
        await File.WriteAllTextAsync(path, "short\nfile");
        while (!await build.AdvanceAsync(65536, () => false, default)) { }
        using var index = build.TakeCompletedIndex();
        Assert.False(File.Exists(oldMapping));
        Assert.Equal(2, build.Progress.Attempt);
        Assert.Equal(10, index.FileSize);
        Assert.Equal(6, index.LineOffsets[1]);
    }

    [Fact]
    public async Task PriorityChangeDuringQuantum_YieldsAtTheNextScanBlock()
    {
        var path = await WriteAsync(new string('\n', 500000), FileEncoding.Utf8);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        await using var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        var checks = 0;
        Assert.False(await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, () => ++checks >= 3, default));
        Assert.Equal(65536, build.Progress.ProcessedBytes);
        await build.SuspendAsync();
        Assert.True(await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, () => false, default));
        Assert.Equal(1, build.Progress.Attempt);
    }

    [Fact]
    public async Task AdaptiveRead_DoesNotRequestALargeBufferForTheSmallRemainder()
    {
        const int smallBlock = 64 * 1024;
        var path = await WriteAsync(new string('x', smallBlock - 1) + "\r\nlast", FileEncoding.Utf8);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        await using var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        var start = build.Progress.ProcessedBytes;
        Assert.False(await build.AdvanceAsync(smallBlock, () => false, default));
        await build.SuspendAsync();

        Assert.True(await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, () => false,
            () => throw new InvalidOperationException("The remaining data fits in the small buffer."), default));
        using var index = build.TakeCompletedIndex();
        Assert.Equal(2, index.LineCount);
        Assert.Equal(start + smallBlock + 1, index.LineOffsets[1]);
    }

    [Theory]
    [InlineData(FileEncoding.Utf8, 1)]
    [InlineData(FileEncoding.Utf16, 2)]
    public async Task AdaptiveRead_FallsBackAtNextBlockAndPreservesOffsetsAfterSuspension(FileEncoding encoding, int bytesPerCharacter)
    {
        const int largeBlock = 1024 * 1024;
        const int smallBlock = 64 * 1024;
        var dump = new string('p', 10_000);
        // Split CRLF at the large block boundary and the dump at the small block boundary.
        var path = await WriteAsync(new string('x', largeBlock / bytesPerCharacter - 1) + "\r\n" +
            new string('y', smallBlock / bytesPerCharacter - 5002) + "\n" + dump + "\nlast", encoding);
        var reader = new ChunkedLogReaderService();
        using var expected = await reader.BuildIndexAsync(path, encoding);
        using var diagnostics = new InteractiveIndexDiagnostics();
        await using var build = await ((IInteractiveLogReaderService)reader).CreateIndexBuildAsync(path, encoding, default);
        var start = build.Progress.ProcessedBytes;
        var handoff = start + largeBlock + smallBlock;
        var readStarts = new List<long>();
        Assert.False(await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, () =>
        {
            readStarts.Add(build.Progress.ProcessedBytes);
            return build.Progress.ProcessedBytes >= handoff;
        }, () => build.Progress.ProcessedBytes == start, default));
        Assert.Equal(new[] { start, start + largeBlock, handoff }, readStarts.Distinct());
        Assert.Equal(2, diagnostics.GetCallCount(InteractiveIndexOperation.Read));
        Assert.Equal(2, diagnostics.GetCallCount(InteractiveIndexOperation.NewlineScan));
        Assert.Equal(1, diagnostics.GetCallCount(InteractiveIndexOperation.ScanTurn));

        await build.SuspendAsync();
        Assert.Equal(0, diagnostics.ActiveScanHandles);
        Assert.True(await build.AdvanceAsync(InteractiveLogLoadLimits.ScanQuantumBytes, () => false, () => true, default));
        Assert.Equal(0, diagnostics.ActiveScanHandles);
        Assert.Equal(1, build.Progress.Attempt);
        using var actual = build.TakeCompletedIndex();
        Assert.Equal(expected.LineCount, actual.LineCount);
        for (var i = 0; i < actual.LineCount; i++) Assert.Equal(expected.LineOffsets[i], actual.LineOffsets[i]);
        Assert.Equal(dump, await reader.ReadLineAsync(path, actual, 2, encoding));
    }

    [Fact]
    public async Task SuspendedIndex_InPlaceEncodingReplacementWithGrowth_InvalidatesTheCheckpoint()
    {
        var path = await WriteAsync(new string('x', 100000) + "\nold", FileEncoding.Utf8);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        await using var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        await build.AdvanceAsync(65536, () => false, default);
        await build.SuspendAsync();
        await File.WriteAllTextAsync(path, new string('z', 100000) + "\nnew", Encoding.Unicode);
        await build.AdvanceAsync(65536, () => false, default);
        Assert.Equal(2, build.Progress.Attempt);
    }

    [Fact]
    public async Task SuspendedIndex_GrowthWithChangedScanBoundary_DiscardsOldOffsets()
    {
        var path = await WriteAsync(new string('x', 100000) + "\nold", FileEncoding.Utf8);
        var reader = (IInteractiveLogReaderService)new ChunkedLogReaderService();
        await using var build = await reader.CreateIndexBuildAsync(path, FileEncoding.Utf8, default);
        await build.AdvanceAsync(65536, () => false, default);
        await build.SuspendAsync();
        await using (var changed = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            changed.Position = 65500;
            await changed.WriteAsync(Encoding.UTF8.GetBytes("changed\n"));
            changed.Position = changed.Length;
            await changed.WriteAsync(Encoding.UTF8.GetBytes("\nappended"));
        }
        while (!await build.AdvanceAsync(65536, () => false, default)) { }
        using var index = build.TakeCompletedIndex();
        Assert.Equal(2, build.Progress.Attempt);
        Assert.Equal(65508, index.LineOffsets[1]);
    }

    [Fact]
    public async Task Preview_InPlaceGrowthAndEncodingChangeDuringCapture_IsWithheld()
    {
        var path = await WriteAsync("old\ncontent", FileEncoding.Utf8);
        var calls = 0;
        var reader = new ChunkedLogReaderService(ChunkedLogReaderService.GetLastWriteTimeUtc, stream =>
        {
            if (++calls == 2) File.WriteAllText(path, new string('z', 2000) + "\nnew", Encoding.Unicode);
            return FileGenerationTokenProvider.Capture(stream);
        });
        var preview = await ((IInteractiveLogReaderService)reader).ReadRecentPreviewAsync(path, FileEncoding.Utf8, default);
        Assert.False(preview.IsAvailable);
        Assert.Empty(preview.Lines);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(32)]
    public async Task Preview_InstrumentedReadsHaveTheSameBoundForDifferentFileSizes(int megabytes)
    {
        var path = Path.Combine(_root, "bounded-" + megabytes + ".log");
        await using (var file = File.Create(path))
        {
            file.SetLength(megabytes * 1024L * 1024);
            file.Position = file.Length - 5;
            await file.WriteAsync(Encoding.UTF8.GetBytes("\nlast"));
        }
        var observedBytes = 0;
        var reader = new ChunkedLogReaderService(ChunkedLogReaderService.GetLastWriteTimeUtc,
            previewReadObserver: count => observedBytes += count);
        var preview = await ((IInteractiveLogReaderService)reader).ReadRecentPreviewAsync(path, FileEncoding.Utf8, default);
        Assert.True(preview.IsAvailable);
        Assert.Equal("last", Assert.Single(preview.Lines).Text);
        Assert.Equal(observedBytes, preview.BytesRead);
        Assert.InRange(observedBytes, 1, InteractiveLogLoadLimits.PreviewBytes + InteractiveLogLoadLimits.PreviewValidationBytes);
    }

    private async Task<string> WriteAsync(string text, FileEncoding encoding)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".log");
        var codec = EncodingHelper.GetEncoding(encoding);
        await File.WriteAllBytesAsync(path, codec.GetPreamble().Concat(codec.GetBytes(text)).ToArray());
        return path;
    }

    public void Dispose()
    {
        _scope.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
