namespace LogReader.Infrastructure.Services;

using System.Buffers;
using LogReader.Core;
using LogReader.Core.Models;

/// <summary>Evaluates decoded rows in a single forward pass over the captured bytes.</summary>
internal static class ByteSequentialTextScan
{
    internal delegate bool RowHandler(ByteLineBounds bounds, long? ordinal, ReadOnlySpan<char> text);

    internal static async Task<ByteScanProgress> ReadAsync(IByteLogSource file, long start, long? firstOrdinal, long maximumRows,
        RowHandler evaluate, Func<bool>? shouldPause, Func<CancellationToken, Task>? pause, CancellationToken ct)
    {
        var snapshot = file.Snapshot;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        if (start < snapshot.PreambleLength || start > snapshot.DecodableEnd ||
            (start - snapshot.PreambleLength) % ByteNewlineScanner.CodeUnitWidth(snapshot.Encoding) != 0)
            throw new ArgumentOutOfRangeException(nameof(start));
        if (firstOrdinal is <= 0 || start == snapshot.PreambleLength && firstOrdinal is not (null or 1))
            throw new ArgumentOutOfRangeException(nameof(firstOrdinal));

        var ordinal = start == snapshot.PreambleLength ? 1L : firstOrdinal;
        var codec = EncodingHelper.GetEncoding(snapshot.Encoding);
        var maximumRead = maximumRows == long.MaxValue ? ByteSequentialScan.SequentialBlockBytes : ByteWindowReader.PageBytes;
        var page = ArrayPool<byte>.Shared.Rent(maximumRead);
        char[]? text = null;
        ArrayBufferWriter<byte>? carried = null;
        var framer = new ByteLineFramer(snapshot.Encoding, start);
        var position = start;
        var fetchedThrough = start;
        var sliceOffset = 0;
        var committed = start;
        var count = 0L;
        var keepReading = true;
        List<ByteLineBounds>? deferredRows = null;
        try
        {
            text = ArrayPool<char>.Shared.Rent(codec.GetMaxCharCount(ByteWindowReader.PageBytes));
            while (position < snapshot.DecodableEnd && keepReading)
            {
                if (shouldPause?.Invoke() == true)
                    await pause!(ct).ConfigureAwait(false);
                var readSize = position - start < 4 * ByteWindowReader.PageBytes ? ByteWindowReader.PageBytes : maximumRead;
                var length = checked((int)Math.Min(readSize, snapshot.DecodableEnd - position));
                await ByteLogFile.ReadFullyAsync(file.ReadAsync, page.AsMemory(0, length), position, ct).ConfigureAwait(false);
                fetchedThrough = checked(position + length);
                for (sliceOffset = 0; sliceOffset < length && keepReading;)
                {
                    var sliceLength = Math.Min(ByteWindowReader.PageBytes, length - sliceOffset);
                    framer.Scan(page.AsSpan(sliceOffset, sliceLength), StageOrEvaluate);
                    if (deferredRows is { Count: > 0 })
                        await EvaluateDeferredRowsAsync().ConfigureAwait(false);
                    var sliceEnd = checked(position + sliceLength);
                    if (keepReading && committed < sliceEnd)
                    {
                        var from = checked((int)(Math.Max(committed, position) - position));
                        carried ??= new();
                        AppendCarried(page.AsSpan(sliceOffset + from, sliceLength - from));
                    }
                    position = sliceEnd;
                    sliceOffset += sliceLength;
                }
            }
            if (keepReading && position == snapshot.DecodableEnd)
            {
                framer.Finish(StageOrEvaluate);
                if (deferredRows is { Count: > 0 })
                    await EvaluateDeferredRowsAsync().ConfigureAwait(false);
            }

            await file.ValidateAsync(ct).ConfigureAwait(false);
            return new(fetchedThrough - start, committed - start, committed, count, committed == snapshot.DecodableEnd);
        }
        finally
        {
            carried?.Clear();
            if (text != null)
                ArrayPool<char>.Shared.Return(text, clearArray: true);
            ArrayPool<byte>.Shared.Return(page, clearArray: true);
        }

        void AppendCarried(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > Array.MaxLength - carried!.WrittenCount)
                throw new IOException("A complete log row exceeds the scan's text capacity.");
            carried.Write(bytes);
        }

        void StageOrEvaluate(ByteLineBounds bounds)
        {
            if (!keepReading)
                return;
            if (deferredRows is { Count: > 0 } || shouldPause?.Invoke() == true)
            {
                deferredRows ??= new();
                deferredRows.Add(bounds);
            }
            else
                EvaluateRow(bounds);
        }

        async Task EvaluateDeferredRowsAsync()
        {
            foreach (var bounds in deferredRows!)
            {
                if (!keepReading)
                    break;
                if (shouldPause?.Invoke() == true)
                    await pause!(ct).ConfigureAwait(false);
                EvaluateRow(bounds);
            }
            deferredRows!.Clear();
        }

        void EvaluateRow(ByteLineBounds bounds)
        {
            ct.ThrowIfCancellationRequested();
            var blockStart = Math.Max(bounds.Start, position);
            var blockBytes = checked((int)Math.Max(0, bounds.ContentEnd - blockStart));
            var block = page.AsSpan(checked(sliceOffset + (int)(blockStart - position)), blockBytes);
            var carriedLength = checked((int)Math.Max(0, Math.Min(bounds.ContentEnd, position) - bounds.Start));
            ReadOnlySpan<byte> bytes;
            if (carriedLength == 0)
                bytes = block;
            else if (block.IsEmpty)
                bytes = carried!.WrittenSpan[..carriedLength];
            else
            {
                AppendCarried(block);
                bytes = carried!.WrittenSpan;
            }

            var buffer = text!;
            if (bytes.Length > ByteWindowReader.PageBytes)
            {
                var required = codec.GetCharCount(bytes);
                if (required > buffer.Length)
                {
                    buffer = ArrayPool<char>.Shared.Rent(required);
                    ArrayPool<char>.Shared.Return(text!, clearArray: true);
                    text = buffer;
                }
            }
            var decoded = codec.GetChars(bytes, buffer);
            var number = ordinal is { } first ? checked(first + count) : (long?)null;
            keepReading = evaluate(bounds, number, buffer.AsSpan(0, decoded));
            count = checked(count + 1);
            committed = bounds.NextStart;
            keepReading &= count < maximumRows;
            carried?.Clear();
        }
    }
}
