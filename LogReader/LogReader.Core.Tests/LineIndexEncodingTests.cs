namespace LogReader.Core.Tests;

using System.Text;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Core.Tests.UncPerformance;
using LogReader.Infrastructure.Services;

/// <summary>
/// Tests for BOM handling and UTF-16 indexing/update paths in ChunkedLogReaderService.
/// </summary>
public class LineIndexEncodingTests : IAsyncLifetime
{
    private readonly ChunkedLogReaderService _reader = new();
    private string _testDir = null!;
    private IDisposable? _appPathsScope;

    public Task InitializeAsync()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "WeezTailTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDir);
        _appPathsScope = AppPaths.BeginTestScope(rootPath: _testDir);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _appPathsScope?.Dispose();
        if (Directory.Exists(_testDir))
            Directory.Delete(_testDir, true);
        return Task.CompletedTask;
    }

    private string FilePath(string name) => Path.Combine(_testDir, name);

    [Fact]
    public void ByteFramer_MatchesGeneratedBoundsAcrossChunkSplitsAndLargeOffsets()
    {
        const long position = 5L * 1024 * 1024 * 1024;
        foreach (var fixture in ByteFramingFixtures.Create())
        {
            if (fixture.Rows.Length == 0)
                continue;

            var first = checked((int)fixture.Rows[0].Start);
            var expected = fixture.Rows.Select(row => new ByteLineBounds(position + row.Start,
                position + row.ContentEnd, position + row.NextStart)).ToArray();
            int[] chunkSizes = fixture.Bytes.Length < 256 ? [1, 2, 3, 7] : [16_383, 65_535, 65_536];
            foreach (var size in chunkSizes)
            {
                var framer = new ByteLineFramer(fixture.Encoding, position + first);
                var actual = new List<ByteLineBounds>();
                for (var i = first; i < fixture.Bytes.Length; i += size)
                    framer.Scan(fixture.Bytes.AsSpan(i, Math.Min(size, fixture.Bytes.Length - i)), actual.Add);
                framer.Finish(actual.Add);
                Assert.Equal(expected, actual);
                Assert.Equal(position + fixture.Bytes.LongLength, framer.NextReadPosition);
            }
        }
    }

    private async Task<string> WriteUtf8Bom(string name, string content)
    {
        var path = FilePath(name);
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return path;
    }

    private async Task<string> WriteUtf16(string name, string content, bool bom = true)
    {
        var path = FilePath(name);
        await File.WriteAllTextAsync(path, content, new UnicodeEncoding(bigEndian: false, byteOrderMark: bom));
        return path;
    }

    private async Task<string> WriteUtf16Be(string name, string content, bool bom = true)
    {
        var path = FilePath(name);
        await File.WriteAllTextAsync(path, content, new UnicodeEncoding(bigEndian: true, byteOrderMark: bom));
        return path;
    }

    /// <summary>Appends UTF-16 LE bytes (no BOM) to an existing file.</summary>
    private async Task AppendUtf16(string path, string content)
    {
        var bytes = new UnicodeEncoding(bigEndian: false, byteOrderMark: false).GetBytes(content);
        await using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        await fs.WriteAsync(bytes);
    }

    /// <summary>Appends UTF-16 BE bytes (no BOM) to an existing file.</summary>
    private async Task AppendUtf16Be(string path, string content)
    {
        var bytes = new UnicodeEncoding(bigEndian: true, byteOrderMark: false).GetBytes(content);
        await using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        await fs.WriteAsync(bytes);
    }

    // ─── UTF-8 BOM ────────────────────────────────────────────────────────────

    [Fact]
    public async Task BuildIndex_Utf8WithBom_LineCountCorrect()
    {
        var path = await WriteUtf8Bom("bom8.log", "Line 1\nLine 2\nLine 3\n");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf8);

        Assert.Equal(3, index.LineCount);
    }

    [Fact]
    public async Task BuildIndex_Utf8WithBom_LineContentCorrect()
    {
        var path = await WriteUtf8Bom("bom8.log", "Line 1\nLine 2\n");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf8);
        var lines = await _reader.ReadLinesAsync(path, index, 0, 2, FileEncoding.Utf8);

        Assert.Equal(2, lines.Count);
        Assert.Equal("Line 1", lines[0]);
        Assert.Equal("Line 2", lines[1]);
    }

    [Fact]
    public async Task BuildIndex_Utf8WithBom_FirstLineHasNoBomCharacter()
    {
        // If the BOM offset isn't skipped, the first line would start with '\uFEFF'
        var path = await WriteUtf8Bom("bom8.log", "Hello\n");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf8);
        var lines = await _reader.ReadLinesAsync(path, index, 0, 1, FileEncoding.Utf8);

        Assert.Single(lines);
        Assert.Equal("Hello", lines[0]);
        Assert.DoesNotContain('\uFEFF', lines[0]);
    }

    [Fact]
    public async Task BuildIndex_Utf8WithBom_OnlyBom_HasZeroLines()
    {
        var path = await WriteUtf8Bom("bom8-empty.log", "");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf8);

        Assert.Equal(0, index.LineCount);
    }

    // ─── UTF-16 LE with BOM ───────────────────────────────────────────────────

    [Fact]
    public async Task BuildIndex_Utf16WithBom_LineCountCorrect()
    {
        var path = await WriteUtf16("bom16.log", "Line 1\nLine 2\nLine 3\n");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);

        Assert.Equal(3, index.LineCount);
    }

    [Fact]
    public async Task BuildIndex_Utf16WithBom_LineContentCorrect()
    {
        var path = await WriteUtf16("bom16.log", "Line 1\nLine 2\n");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);
        var lines = await _reader.ReadLinesAsync(path, index, 0, 2, FileEncoding.Utf16);

        Assert.Equal(2, lines.Count);
        Assert.Equal("Line 1", lines[0]);
        Assert.Equal("Line 2", lines[1]);
    }

    [Fact]
    public async Task BuildIndex_Utf16WithBom_CarriageReturnOnlyLineContentCorrect()
    {
        var path = await WriteUtf16("cr16.log", "Line 1\rLine 2\rLine 3\r");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);
        var lines = await _reader.ReadLinesAsync(path, index, 0, 3, FileEncoding.Utf16);

        Assert.Equal(3, index.LineCount);
        Assert.Equal(new[] { "Line 1", "Line 2", "Line 3" }, lines);
    }

    [Fact]
    public async Task BuildIndex_Utf16WithBom_FirstLineHasNoBomCharacter()
    {
        // First line offset must be 2 (past the BOM), not 0
        var path = await WriteUtf16("bom16.log", "Hello\n");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);
        var lines = await _reader.ReadLinesAsync(path, index, 0, 1, FileEncoding.Utf16);

        Assert.Single(lines);
        Assert.Equal("Hello", lines[0]);
        Assert.DoesNotContain('\uFEFF', lines[0]);
    }

    [Fact]
    public async Task BuildIndex_Utf16WithBom_OnlyBom_HasZeroLines()
    {
        var path = await WriteUtf16("bom16-empty.log", "");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);

        Assert.Equal(0, index.LineCount);
    }

    // ─── UTF-16 LE without BOM ────────────────────────────────────────────────

    [Fact]
    public async Task BuildIndex_Utf16WithoutBom_LineCountCorrect()
    {
        var path = await WriteUtf16("nobom16.log", "Line 1\nLine 2\n", bom: false);

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);

        Assert.Equal(2, index.LineCount);
    }

    [Fact]
    public async Task BuildIndex_Utf16WithoutBom_LineContentCorrect()
    {
        var path = await WriteUtf16("nobom16.log", "Line 1\nLine 2\n", bom: false);

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);
        var lines = await _reader.ReadLinesAsync(path, index, 0, 2, FileEncoding.Utf16);

        Assert.Equal(2, lines.Count);
        Assert.Equal("Line 1", lines[0]);
        Assert.Equal("Line 2", lines[1]);
    }

    [Fact]
    public async Task BuildIndex_Utf16SnapshotEndsMidCodeUnit_DefersPartialCodeUnit()
    {
        var path = Path.Combine(_testDir, "utf16-moving-eof.log");
        var content = Encoding.Unicode.GetBytes("A\n");
        await File.WriteAllBytesAsync(path, content[..1]);
        var appended = 0;
        var reader = new ChunkedLogReaderService(
            ChunkedLogReaderService.GetLastWriteTimeUtc,
            _ =>
            {
                if (Interlocked.Exchange(ref appended, 1) == 0)
                {
                    using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    stream.Write(content, 1, content.Length - 1);
                }

                return FileGenerationToken.Unknown;
            });

        using var index = await reader.BuildIndexAsync(path, FileEncoding.Utf16);

        Assert.Equal(0, index.FileSize);
        Assert.Equal(0, index.LineCount);

        var updated = await reader.UpdateIndexAsync(path, index, FileEncoding.Utf16);

        Assert.Same(index, updated);
        Assert.Equal(content.Length, updated.FileSize);
        Assert.Equal("A", await reader.ReadLineAsync(path, updated, 0, FileEncoding.Utf16));
    }

    [Fact]
    public async Task BuildIndex_Utf8SnapshotEndsInsideBom_DefersPartialPreamble()
    {
        var path = Path.Combine(_testDir, "utf8-partial-bom.log");
        var content = Encoding.UTF8.GetPreamble()
            .Concat(Encoding.UTF8.GetBytes("A\n"))
            .ToArray();
        await File.WriteAllBytesAsync(path, content[..2]);
        var appended = 0;
        var reader = new ChunkedLogReaderService(
            ChunkedLogReaderService.GetLastWriteTimeUtc,
            _ =>
            {
                if (Interlocked.Exchange(ref appended, 1) == 0)
                {
                    using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    stream.Write(content, 2, content.Length - 2);
                }

                return FileGenerationToken.Unknown;
            });

        using var index = await reader.BuildIndexAsync(path, FileEncoding.Utf8);

        Assert.Equal(0, index.FileSize);
        Assert.Equal(0, index.LineCount);

        var updated = await reader.UpdateIndexAsync(path, index, FileEncoding.Utf8);

        Assert.Same(index, updated);
        Assert.Equal(content.Length, updated.FileSize);
        Assert.Equal("A", await reader.ReadLineAsync(path, updated, 0, FileEncoding.Utf8));
    }

    // ─── UTF-16 UpdateIndexAsync ──────────────────────────────────────────────

    [Fact]
    public async Task UpdateIndex_Utf16_AppendsNewLines()
    {
        var path = await WriteUtf16("append16.log", "Line 1\nLine 2\n");
        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);
        Assert.Equal(2, index.LineCount);

        await AppendUtf16(path, "Line 3\nLine 4\n");

        var updated = await _reader.UpdateIndexAsync(path, index, FileEncoding.Utf16);

        Assert.Equal(4, updated.LineCount);
        var lines = await _reader.ReadLinesAsync(path, updated, 2, 2, FileEncoding.Utf16);
        Assert.Equal("Line 3", lines[0]);
        Assert.Equal("Line 4", lines[1]);

        var unchanged = await _reader.UpdateIndexAsync(path, updated, FileEncoding.Utf16);
        Assert.Same(updated, unchanged);
    }

    [Fact]
    public async Task UpdateIndex_Utf16_EndsWithNewline_NewLineOffsetAddedCorrectly()
    {
        // File ends with \n (0x0A 0x00 in UTF-16 LE) — the update path must detect
        // this via the two-byte check and add existingIndex.FileSize as the next offset.
        var path = await WriteUtf16("newline16.log", "Line 1\n");
        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);
        Assert.Equal(1, index.LineCount);

        await AppendUtf16(path, "Line 2\n");

        var updated = await _reader.UpdateIndexAsync(path, index, FileEncoding.Utf16);

        Assert.Equal(2, updated.LineCount);
        var line = await _reader.ReadLineAsync(path, updated, 1, FileEncoding.Utf16);
        Assert.Equal("Line 2", line);
    }

    [Fact]
    public async Task UpdateIndex_Utf16_SplitCrLfAcrossAppendBoundary_TreatsAsSingleLineEnding()
    {
        var path = await WriteUtf16("split-crlf16.log", "Line 1\r");
        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);

        await AppendUtf16(path, "\nLine 2\r\n");

        var updated = await _reader.UpdateIndexAsync(path, index, FileEncoding.Utf16);

        Assert.Equal(2, updated.LineCount);
        var lines = await _reader.ReadLinesAsync(path, updated, 0, 2, FileEncoding.Utf16);
        Assert.Equal(new[] { "Line 1", "Line 2" }, lines);
    }

    [Fact]
    public async Task UpdateIndex_Utf16_BareCrAcrossAppendBoundary_RemainsLineEnding()
    {
        var path = await WriteUtf16("split-cr-only16.log", "Line 1\r");
        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);

        await AppendUtf16(path, "Line 2\r");

        var updated = await _reader.UpdateIndexAsync(path, index, FileEncoding.Utf16);

        Assert.Equal(2, updated.LineCount);
        var lines = await _reader.ReadLinesAsync(path, updated, 0, 2, FileEncoding.Utf16);
        Assert.Equal(new[] { "Line 1", "Line 2" }, lines);
    }

    [Fact]
    public async Task UpdateIndex_Utf16_NoNewData_ReturnsSameIndex()
    {
        var path = await WriteUtf16("static16.log", "Line 1\n");
        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16);

        var updated = await _reader.UpdateIndexAsync(path, index, FileEncoding.Utf16);

        Assert.Same(index, updated);
        Assert.Equal(1, updated.LineCount);
    }

    [Fact]
    public async Task BuildIndex_Utf16BeWithBom_LineContentCorrect()
    {
        var path = await WriteUtf16Be("bom16be.log", "Line 1\nLine 2\n");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16Be);
        var lines = await _reader.ReadLinesAsync(path, index, 0, 2, FileEncoding.Utf16Be);

        Assert.Equal(2, lines.Count);
        Assert.Equal("Line 1", lines[0]);
        Assert.Equal("Line 2", lines[1]);
    }

    [Fact]
    public async Task BuildIndex_Utf16BeWithBom_MixedLineEndingsCorrect()
    {
        var path = await WriteUtf16Be("mixed16be.log", "Line 1\r\nLine 2\rLine 3\n");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16Be);
        var lines = await _reader.ReadLinesAsync(path, index, 0, 3, FileEncoding.Utf16Be);

        Assert.Equal(3, index.LineCount);
        Assert.Equal(new[] { "Line 1", "Line 2", "Line 3" }, lines);
    }

    [Fact]
    public async Task BuildIndex_Utf16BeWithBom_FirstLineHasNoBomCharacter()
    {
        var path = await WriteUtf16Be("bom16be.log", "Hello\n");

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16Be);
        var lines = await _reader.ReadLinesAsync(path, index, 0, 1, FileEncoding.Utf16Be);

        Assert.Single(lines);
        Assert.Equal("Hello", lines[0]);
        Assert.DoesNotContain('\uFEFF', lines[0]);
    }

    [Fact]
    public async Task BuildIndex_Utf16BeWithoutBom_LineCountCorrect()
    {
        var path = await WriteUtf16Be("nobom16be.log", "Line 1\nLine 2\n", bom: false);

        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16Be);

        Assert.Equal(2, index.LineCount);
    }

    [Fact]
    public async Task UpdateIndex_Utf16Be_AppendsNewLines()
    {
        var path = await WriteUtf16Be("append16be.log", "Line 1\nLine 2\n");
        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16Be);
        Assert.Equal(2, index.LineCount);

        await AppendUtf16Be(path, "Line 3\nLine 4\n");

        var updated = await _reader.UpdateIndexAsync(path, index, FileEncoding.Utf16Be);

        Assert.Equal(4, updated.LineCount);
        var lines = await _reader.ReadLinesAsync(path, updated, 2, 2, FileEncoding.Utf16Be);
        Assert.Equal("Line 3", lines[0]);
        Assert.Equal("Line 4", lines[1]);

        var unchanged = await _reader.UpdateIndexAsync(path, updated, FileEncoding.Utf16Be);
        Assert.Same(updated, unchanged);
    }

    [Fact]
    public async Task UpdateIndex_Utf16Be_EndsWithNewline_NewLineOffsetAddedCorrectly()
    {
        var path = await WriteUtf16Be("newline16be.log", "Line 1\n");
        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16Be);
        Assert.Equal(1, index.LineCount);

        await AppendUtf16Be(path, "Line 2\n");

        var updated = await _reader.UpdateIndexAsync(path, index, FileEncoding.Utf16Be);

        Assert.Equal(2, updated.LineCount);
        var line = await _reader.ReadLineAsync(path, updated, 1, FileEncoding.Utf16Be);
        Assert.Equal("Line 2", line);
    }

    [Fact]
    public async Task UpdateIndex_Utf16Be_SplitCrLfAcrossAppendBoundary_TreatsAsSingleLineEnding()
    {
        var path = await WriteUtf16Be("split-crlf16be.log", "Line 1\r");
        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf16Be);

        await AppendUtf16Be(path, "\nLine 2\r\n");

        var updated = await _reader.UpdateIndexAsync(path, index, FileEncoding.Utf16Be);

        Assert.Equal(2, updated.LineCount);
        var lines = await _reader.ReadLinesAsync(path, updated, 0, 2, FileEncoding.Utf16Be);
        Assert.Equal(new[] { "Line 1", "Line 2" }, lines);
    }

    [Fact]
    public async Task UpdateIndex_Utf8BomOnly_AppendsLine_TracksFirstOffset()
    {
        var path = await WriteUtf8Bom("bom8-append.log", "");
        using var index = await _reader.BuildIndexAsync(path, FileEncoding.Utf8);
        Assert.Equal(0, index.LineCount);

        await File.AppendAllTextAsync(path, "AfterBom");

        var updated = await _reader.UpdateIndexAsync(path, index, FileEncoding.Utf8);
        Assert.Equal(1, updated.LineCount);
        var line = await _reader.ReadLineAsync(path, updated, 0, FileEncoding.Utf8);
        Assert.Equal("AfterBom", line);

        var unchanged = await _reader.UpdateIndexAsync(path, updated, FileEncoding.Utf8);
        Assert.Same(updated, unchanged);
    }

    [Theory]
    [InlineData(FileEncoding.Utf8)]
    [InlineData(FileEncoding.Ansi)]
    public void ScanNewlines_ByteEncoding_SkipsContentAndPreservesSplitDelimiters(FileEncoding encoding)
    {
        const long start = (long)int.MaxValue + 4097;
        using var offsets = new MappedLineOffsets();
        var state = new ByteNewlineScanner.State();

        var block = new byte[64 * 1024];
        Array.Fill(block, (byte)'x');
        block[0] = 0xC3;
        block[1] = 0xA9;
        block[^1] = (byte)'\r';
        ChunkedLogReaderService.ScanNewlines(block, block.Length, encoding, start, offsets, ref state);
        Assert.Equal(0, offsets.Count);
        Assert.True(state.HasPendingCarriageReturn);

        var secondStart = start + block.Length;
        var remainder = Encoding.ASCII.GetBytes("\n\r\r" + new string('p', 10_000) + "\n\r\n");
        ChunkedLogReaderService.ScanNewlines(remainder, remainder.Length - 2, encoding, secondStart, offsets, ref state);
        Assert.Equal(new[] { secondStart + 1, secondStart + 2, secondStart + 3, secondStart + 10_004 },
            Enumerable.Range(0, offsets.Count).Select(i => offsets[i]));
        Assert.False(state.HasPendingCarriageReturn);

        var unterminated = new byte[1024 * 1024];
        Array.Fill(unterminated, (byte)'z');
        ChunkedLogReaderService.ScanNewlines(unterminated, unterminated.Length, encoding, secondStart + 10_004,
            offsets, ref state);
        Assert.Equal(4, offsets.Count);
    }

    [Theory]
    [InlineData(FileEncoding.Utf16)]
    [InlineData(FileEncoding.Utf16Be)]
    public void ScanNewlines_Utf16_MatchesOnlyAtCodeUnitBoundaries(FileEncoding encoding)
    {
        const long start = (long)int.MaxValue + 4097;
        var encoder = new UnicodeEncoding(bigEndian: encoding == FileEncoding.Utf16Be, byteOrderMark: false);
        using var offsets = new MappedLineOffsets();
        var state = new ByteNewlineScanner.State();

        var prefix = new string('x', 32_764) + "\u0A41\u410D\u0D0A";
        var dump = new string('p', 10_000);
        var data = encoder.GetBytes(prefix + "\r\n\r" + dump + "\r\r\nlast");
        var position = 0;
        ScanPart(65_535); // First byte of CR.
        Assert.True(state.HasPendingByte);
        Assert.Equal(0, offsets.Count);
        ScanPart(1); // Second byte of CR.
        Assert.True(state.HasPendingCarriageReturn);
        ScanPart(3); // LF and the first byte of a lone CR.
        Assert.Equal(1, offsets.Count);
        ScanPart(data.Length - position);

        var expected = new[] { prefix.Length + 2, prefix.Length + 3, prefix.Length + dump.Length + 4,
            prefix.Length + dump.Length + 6 };
        Assert.Equal(expected.Select(characters => start + characters * 2),
            Enumerable.Range(0, offsets.Count).Select(i => offsets[i]));
        Assert.False(state.HasPendingByte);
        Assert.False(state.HasPendingCarriageReturn);

        void ScanPart(int length)
        {
            var buffer = new byte[length + 2];
            data.AsSpan(position, length).CopyTo(buffer);
            encoder.GetBytes("\n", buffer.AsSpan(length));
            ChunkedLogReaderService.ScanNewlines(buffer, length, encoding, start + position, offsets, ref state);
            position += length;
        }
    }

    [Fact]
    public void ScanNewlines_Utf16_CarriesSplitNewlineCodeUnit()
    {
        using var offsets = new MappedLineOffsets();
        var state = new ByteNewlineScanner.State();

        ChunkedLogReaderService.ScanNewlines(
            [0x41, 0x00, 0x0A],
            bytesRead: 3,
            FileEncoding.Utf16,
            basePosition: 0,
            offsets,
            ref state);
        ChunkedLogReaderService.ScanNewlines(
            [0x00, 0x42, 0x00],
            bytesRead: 3,
            FileEncoding.Utf16,
            basePosition: 3,
            offsets,
            ref state);

        Assert.Equal(4, Assert.Single(Enumerable.Range(0, offsets.Count).Select(i => offsets[i])));
    }

    [Fact]
    public void ScanNewlines_Utf16Be_CarriesSplitNewlineCodeUnit()
    {
        using var offsets = new MappedLineOffsets();
        var state = new ByteNewlineScanner.State();

        ChunkedLogReaderService.ScanNewlines(
            [0x00, 0x41, 0x00],
            bytesRead: 3,
            FileEncoding.Utf16Be,
            basePosition: 0,
            offsets,
            ref state);
        ChunkedLogReaderService.ScanNewlines(
            [0x0A, 0x00, 0x42],
            bytesRead: 3,
            FileEncoding.Utf16Be,
            basePosition: 3,
            offsets,
            ref state);

        Assert.Equal(4, Assert.Single(Enumerable.Range(0, offsets.Count).Select(i => offsets[i])));
    }
}
