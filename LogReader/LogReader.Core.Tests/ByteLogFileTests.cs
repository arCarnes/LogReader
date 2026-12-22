namespace LogReader.Core.Tests;

using System.Text;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

public sealed class ByteLogFileTests
{
    [Theory]
    [InlineData(FileEncoding.Utf8)]
    [InlineData(FileEncoding.Utf16)]
    [InlineData(FileEncoding.Utf16Be)]
    public async Task CaptureDefersIncompleteCharactersAndAcceptsCompatibleGrowth(FileEncoding encoding)
    {
        var directory = Directory.CreateTempSubdirectory("WeezTail-byte-source-");
        try
        {
            var path = Path.Combine(directory.FullName, "log.txt");
            Encoding codec = encoding switch
            {
                FileEncoding.Utf16 => new UnicodeEncoding(false, true),
                FileEncoding.Utf16Be => new UnicodeEncoding(true, true),
                _ => new UTF8Encoding(true)
            };
            var preamble = codec.GetPreamble();
            var body = codec.GetBytes("first\r\nlast ");
            var character = codec.GetBytes("🧭");
            var partialLength = encoding == FileEncoding.Utf8 ? 3 : 2;
            await File.WriteAllBytesAsync(path, [.. preamble, .. body, .. character.AsSpan(0, partialLength)]);

            await using var original = await ByteLogFile.OpenAsync(path, FileEncoding.Auto, 17, default);
            Assert.Equal(17, original.Snapshot.Revision);
            Assert.Equal(preamble.Length, original.Snapshot.PreambleLength);
            Assert.Equal(preamble.Length + body.Length + partialLength, original.Snapshot.RawLength);
            Assert.Equal(preamble.Length + body.Length, original.Snapshot.DecodableEnd);

            await using (var append = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                await append.WriteAsync(character.AsMemory(partialLength));

            await original.ValidateAsync(default);
            var update = await original.RefreshAsync(encoding, 18, FileChangeHint.None, default);
            Assert.False(update.IsGenerationReset);
            await using var newer = Assert.IsType<ByteLogFile>(update.File);
            Assert.Equal(original.Snapshot.Generation, newer.Snapshot.Generation);
            Assert.Equal(preamble.Length + body.Length + character.Length, newer.Snapshot.DecodableEnd);
            Assert.Null((await newer.RefreshAsync(encoding, 19, FileChangeHint.None, default)).File);
            Assert.Throws<ArgumentOutOfRangeException>(() => { _ = original.ReadAsync(new byte[1], original.Snapshot.RawLength, default); });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ValidationRejectsReplacementAndContradictorySamples()
    {
        var directory = Directory.CreateTempSubdirectory("WeezTail-byte-source-");
        try
        {
            var path = Path.Combine(directory.FullName, "log.txt");
            await File.WriteAllTextAsync(path, "old\n");
            await using var original = await ByteLogFile.OpenAsync(path, FileEncoding.Utf8, 1, default);
            await using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                await writer.WriteAsync("new\n"u8.ToArray());
            await Assert.ThrowsAsync<IOException>(() => original.ValidateAsync(default).AsTask());

            File.Move(path, Path.Combine(directory.FullName, "replaced.txt"));
            await File.WriteAllTextAsync(path, "old\n");
            Assert.True(original.Snapshot.Generation.IsKnown);
            await Assert.ThrowsAsync<IOException>(() => original.ValidateAsync(default).AsTask());
            var update = await original.RefreshAsync(FileEncoding.Utf8, 2, FileChangeHint.None, default);
            Assert.True(update.IsGenerationReset);
            await using var replacement = Assert.IsType<ByteLogFile>(update.File);
            Assert.NotEqual(original.Snapshot.Generation, replacement.Snapshot.Generation);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AbsoluteReadLoopsOverShortReadsAndRejectsEarlyEof()
    {
        var start = 4L * 1024 * 1024 * 1024 + 3;
        var calls = new List<long>();
        var bytes = new byte[7];
        ValueTask<int> ReadAsync(Memory<byte> destination, long offset, CancellationToken _)
        {
            calls.Add(offset);
            var count = Math.Min(2, destination.Length);
            destination.Span[..count].Fill((byte)(offset - start));
            return ValueTask.FromResult(count);
        }

        await ByteLogFile.ReadFullyAsync(ReadAsync, bytes, start, default);
        Assert.Equal([start, start + 2, start + 4, start + 6], calls);
        Assert.Equal(new byte[] { 0, 0, 2, 2, 4, 4, 6 }, bytes);
        await Assert.ThrowsAsync<IOException>(() => ByteLogFile.ReadFullyAsync((_, _, _) => ValueTask.FromResult(0), bytes, start, default).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ByteLogFile.ReadFullyAsync(ReadAsync, bytes, start, new CancellationToken(canceled: true)).AsTask());
    }
}
