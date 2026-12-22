namespace LogReader.Infrastructure.Services;

using System.Buffers;
using System.Text;
using LogReader.Core;
using LogReader.Core.Models;

internal static class ByteLogContentReader
{
    /// <summary>Reads a known whole row. The caller supplies the capacity of its text operation.</summary>
    internal static async Task<string> ReadExactLineAsync(IByteLogSource file, ByteLineBounds bounds,
        int maximumCharacters, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumCharacters);
        var snapshot = file.Snapshot;
        var width = ByteNewlineScanner.CodeUnitWidth(snapshot.Encoding);
        if (bounds.Start < snapshot.PreambleLength || bounds.ContentEnd < bounds.Start || bounds.NextStart < bounds.ContentEnd ||
            bounds.NextStart <= bounds.Start || bounds.NextStart > snapshot.DecodableEnd ||
            (bounds.Start - snapshot.PreambleLength) % width != 0 || (bounds.ContentEnd - bounds.Start) % width != 0 ||
            (bounds.NextStart - bounds.ContentEnd) % width != 0)
            throw new ArgumentOutOfRangeException(nameof(bounds));

        var encoding = EncodingHelper.GetEncoding(snapshot.Encoding);
        if (bounds.IsTerminated)
        {
            var delimiterBytes = bounds.NextStart - bounds.ContentEnd;
            if (delimiterBytes > 2 * width)
                throw new IOException("The saved row has invalid terminator bounds.");
            var delimiter = new byte[(int)delimiterBytes];
            await ByteLogFile.ReadFullyAsync(file.ReadAsync, delimiter, bounds.ContentEnd, ct).ConfigureAwait(false);
            if (encoding.GetString(delimiter) is not ("\r" or "\n" or "\r\n"))
                throw new IOException("The saved row terminator no longer matches the source.");
        }
        else if (bounds.ContentEnd != snapshot.DecodableEnd)
        {
            throw new IOException("An unterminated row must end at the captured EOF.");
        }

        var text = new StringBuilder(Math.Min(maximumCharacters, 4096));
        await DecodeAsync(file, bounds.Start, bounds.ContentEnd, encoding, chunk =>
        {
            Append(text, chunk, maximumCharacters);
            return true;
        }, ct)
            .ConfigureAwait(false);
        await file.ValidateAsync(ct).ConfigureAwait(false);
        return text.ToString();
    }

    /// <summary>Copies ordered whole-row ranges with the clipboard's newline convention.</summary>
    internal static async Task<string> ReadSelectionAsync(IByteLogSource file, IReadOnlyList<(long Start, long End)> ranges,
        int maximumCharacters, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumCharacters);
        var snapshot = file.Snapshot;
        var encoding = EncodingHelper.GetEncoding(snapshot.Encoding);
        var width = ByteNewlineScanner.CodeUnitWidth(snapshot.Encoding);
        var previousEnd = (long)snapshot.PreambleLength;
        var builder = new StringBuilder(Math.Min(maximumCharacters, 4096));

        for (var i = 0; i < ranges.Count; i++)
        {
            var (start, end) = ranges[i];
            if (start < previousEnd || end <= start || end > snapshot.DecodableEnd ||
                (start - snapshot.PreambleLength) % width != 0 || (end - start) % width != 0)
                throw new ArgumentOutOfRangeException(nameof(ranges));

            if (i > 0)
                Append(builder, Environment.NewLine, maximumCharacters);
            var pending = '\0';
            await DecodeAsync(file, start, end, encoding, chunk =>
            {
                NormalizeNewlines(chunk);
                return true;
            }, ct).ConfigureAwait(false);
            previousEnd = end;

            void NormalizeNewlines(ReadOnlySpan<char> chars)
            {
                while (!chars.IsEmpty)
                {
                    if (pending == '\r' && chars[0] == '\n')
                    {
                        pending = '\n';
                        chars = chars[1..];
                        continue;
                    }
                    if (pending != '\0')
                    {
                        Append(builder, Environment.NewLine, maximumCharacters);
                        pending = '\0';
                    }

                    var delimiter = chars.IndexOfAny('\r', '\n');
                    if (delimiter < 0)
                    {
                        Append(builder, chars, maximumCharacters);
                        return;
                    }
                    Append(builder, chars[..delimiter], maximumCharacters);
                    pending = chars[delimiter];
                    chars = chars[(delimiter + 1)..];
                }
            }
        }

        await file.ValidateAsync(ct).ConfigureAwait(false);
        return builder.ToString();
    }

    internal static async Task<bool> MatchesFragmentAsync(IByteLogSource file, ByteWindowFragment fragment, CancellationToken ct)
    {
        var text = new StringBuilder(Math.Min(fragment.Text.Length, 4096));
        await DecodeAsync(file, fragment.Start, fragment.End, EncodingHelper.GetEncoding(file.Snapshot.Encoding),
            chunk =>
            {
                Append(text, chunk, fragment.Text.Length);
                return true;
            }, ct).ConfigureAwait(false);
        return text.Equals(fragment.Text.AsSpan());
    }

    internal static async Task<(string Text, bool IsTruncated)> ReadBoundedPrefixAsync(IByteLogSource source, ByteLineBounds bounds,
        int maximumCharacters, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumCharacters);
        var kept = new StringBuilder(Math.Min(maximumCharacters, 1024));
        var truncated = false;
        await DecodeAsync(source, bounds.Start, bounds.ContentEnd, EncodingHelper.GetEncoding(source.Snapshot.Encoding), Keep, ct)
            .ConfigureAwait(false);
        return (kept.ToString(), truncated);

        bool Keep(ReadOnlySpan<char> chunk)
        {
            var take = Math.Min(chunk.Length, maximumCharacters - kept.Length);
            kept.Append(chunk[..take]);
            truncated = take < chunk.Length;
            return !truncated;
        }
    }

    private delegate bool DecodedChunk(ReadOnlySpan<char> chars);

    private static async Task DecodeAsync(IByteLogSource file, long start, long end, Encoding encoding, DecodedChunk emit,
        CancellationToken ct)
    {
        var blockSize = checked((int)Math.Min(ByteWindowReader.PageBytes, end - start));
        if (blockSize == 0)
            return;
        var bytes = ArrayPool<byte>.Shared.Rent(blockSize);
        char[]? chars = null;
        try
        {
            chars = ArrayPool<char>.Shared.Rent(encoding.GetMaxCharCount(blockSize));
            var decoder = encoding.GetDecoder();
            var offset = start;
            while (offset < end)
            {
                var count = (int)Math.Min(blockSize, end - offset);
                await ByteLogFile.ReadFullyAsync(file.ReadAsync, bytes.AsMemory(0, count), offset, ct).ConfigureAwait(false);
                offset = checked(offset + count);
                var decoded = decoder.GetChars(bytes.AsSpan(0, count), chars, flush: offset == end);
                if (!emit(chars.AsSpan(0, decoded)))
                    break;
            }
        }
        finally
        {
            if (chars != null)
                ArrayPool<char>.Shared.Return(chars, clearArray: true);
            ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
        }
    }

    private static void Append(StringBuilder builder, ReadOnlySpan<char> text, int maximumCharacters)
    {
        if (text.Length > maximumCharacters - builder.Length)
            throw new IOException("The row or selection exceeds this operation's text capacity.");
        builder.Append(text);
    }
}
