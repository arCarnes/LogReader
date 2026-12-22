namespace LogReader.Infrastructure.Services;

using System.Buffers;
using LogReader.Core.Models;

/// <summary>Reads a frozen extent in order and emits complete row boundaries as source bytes are consumed.</summary>
internal static class ByteSequentialScan
{
    internal const int SequentialBlockBytes = 1024 * 1024;

    // The emitter stages operation-private results. Publish them only after this method validates the source.
    internal static async Task<ByteScanResult> ReadBoundsAsync(IByteLogSource file, long start,
        long? firstPhysicalNumber, long maximumRows, Action<ByteLineBounds, long?> emit,
        int? maximumCheckpointBytes, CancellationToken ct, bool validateAfter = true)
    {
        var snapshot = file.Snapshot;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        if (start < snapshot.PreambleLength || start > snapshot.DecodableEnd ||
            (start - snapshot.PreambleLength) % ByteNewlineScanner.CodeUnitWidth(snapshot.Encoding) != 0)
            throw new ArgumentOutOfRangeException(nameof(start));
        if (firstPhysicalNumber <= 0 || start == snapshot.PreambleLength && firstPhysicalNumber is not (null or 1))
            throw new ArgumentOutOfRangeException(nameof(firstPhysicalNumber));
        if (maximumCheckpointBytes.HasValue && start != snapshot.PreambleLength)
            throw new ArgumentException("A new count must start at the first row.", nameof(start));

        ct.ThrowIfCancellationRequested();
        var firstOrdinal = start == snapshot.PreambleLength ? 1L : firstPhysicalNumber;
        var checkpoints = maximumCheckpointBytes is { } budget ? new SparseLineCheckpoints(snapshot, budget) : null;
        var framer = new ByteLineFramer(snapshot.Encoding, start);
        var position = start;
        var lastCommitted = start;
        var rows = 0L;
        var blockSize = maximumRows == long.MaxValue ? SequentialBlockBytes : ByteWindowReader.PageBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            while (position < snapshot.DecodableEnd && rows < maximumRows)
            {
                var count = checked((int)Math.Min(blockSize, snapshot.DecodableEnd - position));
                await ByteLogFile.ReadFullyAsync(file.ReadAsync, buffer.AsMemory(0, count), position, ct).ConfigureAwait(false);
                framer.Scan(buffer.AsSpan(0, count), CommitRow);
                position = checked(position + count);
            }
            if (position == snapshot.DecodableEnd && rows < maximumRows)
                framer.Finish(CommitRow);

            if (validateAfter)
                await file.ValidateAsync(ct).ConfigureAwait(false);
            var complete = lastCommitted == snapshot.DecodableEnd;
            if (complete)
                checkpoints?.Complete();
            return new(new(position - start, lastCommitted - start, lastCommitted, rows, complete), checkpoints);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }

        void CommitRow(ByteLineBounds row)
        {
            if (rows >= maximumRows)
                return;

            ct.ThrowIfCancellationRequested();
            emit(row, firstOrdinal is { } ordinal ? checked(ordinal + rows) : null);
            checkpoints?.Record(row);
            rows = checked(rows + 1);
            lastCommitted = row.NextStart;
        }
    }
}
