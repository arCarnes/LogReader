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

    // Validate the saved row start and resolve the delimiter at its captured content endpoint.
    // The caller verifies the complete text, and exact row reads keep their supplied extent.
    internal static async Task<(ByteLineBounds Bounds, string Text)> ReadCapturedSearchLineAsync(IByteLogSource file,
        ByteLineBounds captured, int maximumCharacters, CancellationToken ct)
    {
        var snapshot = file.Snapshot;
        var width = ByteNewlineScanner.CodeUnitWidth(snapshot.Encoding);
        if (captured.Start < snapshot.PreambleLength || captured.ContentEnd < captured.Start ||
            captured.NextStart < captured.ContentEnd || captured.NextStart > snapshot.DecodableEnd ||
            (captured.Start - snapshot.PreambleLength) % width != 0 || (captured.ContentEnd - captured.Start) % width != 0)
            throw new IOException("The captured search row is outside the current source extent.");

        if (captured.Start > snapshot.PreambleLength)
        {
            var boundary = new byte[2 * width];
            await ByteLogFile.ReadFullyAsync(file.ReadAsync, boundary, captured.Start - width, ct).ConfigureAwait(false);
            var previous = ByteNewlineScanner.ReadCodeUnit(boundary, snapshot.Encoding);
            var first = ByteNewlineScanner.ReadCodeUnit(boundary.AsSpan(width), snapshot.Encoding);
            if (previous is not ('\r' or '\n') || previous == '\r' && first == '\n')
                throw new IOException("The captured search row no longer starts at the same position.");
        }

        var bounds = captured;
        if (captured.NextStart - captured.ContentEnd < 2 * width && captured.ContentEnd < snapshot.DecodableEnd)
        {
            var bytes = new byte[(int)Math.Min(2 * width, snapshot.DecodableEnd - captured.ContentEnd)];
            await ByteLogFile.ReadFullyAsync(file.ReadAsync, bytes, captured.ContentEnd, ct).ConfigureAwait(false);
            var first = ByteNewlineScanner.ReadCodeUnit(bytes, snapshot.Encoding);
            var delimiter = first switch
            {
                '\r' when bytes.Length == 2 * width &&
                    ByteNewlineScanner.ReadCodeUnit(bytes.AsSpan(width), snapshot.Encoding) == '\n' => 2 * width,
                '\r' or '\n' => width,
                _ => 0
            };
            if (delimiter == 0 || captured.ContentEnd + delimiter < captured.NextStart)
                throw new IOException("The captured search row no longer ends at the same content position.");
            bounds = captured with { NextStart = captured.ContentEnd + delimiter };
        }

        return (bounds, await ReadExactLineAsync(file, bounds, maximumCharacters, ct).ConfigureAwait(false));
    }

    internal static async Task<ByteWindowFragment> CreateSearchFragmentAsync(IByteLogSource file, ByteLineBounds bounds,
        string verifiedText, int matchStart, int matchLength, CancellationToken ct)
    {
        if ((uint)matchStart > (uint)verifiedText.Length || matchLength < 0 || matchLength > verifiedText.Length - matchStart)
            throw new IOException("The search match is outside the verified row.");

        // Include a little leading context, and leave room for a match crossing a page boundary.
        var first = Math.Max(0, matchStart - 256);
        var capacity = Math.Clamp(matchLength + 256L, ByteWindowReader.PageBytes / 4, ByteWindowReader.MaximumWindowBytes / 4);
        if (first > 0 && char.IsLowSurrogate(verifiedText[first]))
            first--;
        var last = (int)Math.Min(verifiedText.Length, first + capacity);
        if (last < verifiedText.Length && last > first && char.IsHighSurrogate(verifiedText[last - 1]))
            last--;

        var (start, end) = await ResolveDecodedOffsetsAsync(file, bounds, verifiedText, first, last, ct).ConfigureAwait(false);
        await file.ValidateAsync(ct).ConfigureAwait(false);
        return new(start, end, verifiedText[first..last], start > bounds.Start, end < bounds.ContentEnd,
            start, end < bounds.ContentEnd ? end : bounds.NextStart);
    }

    private static async Task<(long Start, long End)> ResolveDecodedOffsetsAsync(IByteLogSource file, ByteLineBounds bounds,
        string text, int first, int last, CancellationToken ct)
    {
        var encoding = EncodingHelper.GetEncoding(file.Snapshot.Encoding);
        if (file.Snapshot.Encoding is not (FileEncoding.Utf8 or FileEncoding.Utf8Bom) ||
            !text.AsSpan(0, last).Contains('\uFFFD'))
            return (bounds.Start + encoding.GetByteCount(text.AsSpan(0, first)),
                bounds.Start + encoding.GetByteCount(text.AsSpan(0, last)));

        // A UTF-8 replacement character can represent a shorter invalid sequence on disk.
        // Walk those source bytes with the same replacement semantics as the UTF-8 decoder.
        var buffer = ArrayPool<byte>.Shared.Rent(ByteWindowReader.PageBytes);
        try
        {
            long offset = bounds.Start, start = bounds.Start;
            var characters = 0;
            var remaining = 0;
            while (characters < last)
            {
                ct.ThrowIfCancellationRequested();
                var count = (int)Math.Min(ByteWindowReader.PageBytes - remaining, bounds.ContentEnd - offset - remaining);
                if (count > 0)
                    await ByteLogFile.ReadFullyAsync(file.ReadAsync, buffer.AsMemory(remaining, count), offset + remaining, ct)
                        .ConfigureAwait(false);
                var available = remaining + count;
                var position = 0;
                while (position < available && characters < last)
                {
                    var status = Rune.DecodeFromUtf8(buffer.AsSpan(position, available - position), out var rune, out var consumed);
                    if (status == OperationStatus.NeedMoreData && offset + available < bounds.ContentEnd)
                        break;
                    if (characters == first)
                        start = offset + position;
                    characters += rune.Utf16SequenceLength;
                    position += consumed;
                }
                if (position == 0 && count == 0)
                    throw new IOException("The verified match position could not be located in the source.");
                offset += position;
                remaining = available - position;
                buffer.AsSpan(position, remaining).CopyTo(buffer);
            }
            if (first == last)
                start = offset;
            return (start, offset);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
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
