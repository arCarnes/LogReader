namespace LogReader.Infrastructure.Services;

using System.IO;
using LogReader.Core.Models;

internal static class ByteFilteredWindowReader
{
    internal static async Task<ByteLogWindow> ReadAsync(IByteLogSource source, ByteFilterMap map, long displayRank, int count,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var snapshot = source.Snapshot;
        if (snapshot.Generation != map.Snapshot.Generation || snapshot.Encoding != map.Snapshot.Encoding ||
            snapshot.PreambleLength != map.Snapshot.PreambleLength || snapshot.DecodableEnd < map.EvaluatedEnd)
            throw new IOException("The filtered display map belongs to a different file extent.");

        var rows = new List<ByteWindowRow>(count);
        ByteWindowFragment? fragment = null;
        long payloadBytes = 0;
        var first = map.LocateDisplayRank(displayRank);
        for (var index = first; index >= 0 && index < map.Blocks.Count && rows.Count < count && fragment == null; index++)
        {
            var block = map.Blocks[index];
            if (block.VisibleRows == 0)
                continue;

            var skip = checked((int)Math.Max(0, displayRank - block.VisibleBefore));
            if (block.SparseRows is { } sparse)
            {
                var extent = new StagedByteExtent(source, map.EvaluatedEnd);
                for (var i = skip; i < sparse.Count && rows.Count < count; i++)
                {
                    var row = sparse[i];
                    var length = row.Bounds.NextStart - row.Bounds.Start;
                    if (payloadBytes != 0 && length > ByteWindowReader.MaximumWindowBytes - payloadBytes)
                        break;

                    if (length > ByteWindowReader.MaximumWindowBytes)
                    {
                        var window = await ByteWindowReader.ReadAsync(extent, new(ByteWindowDirection.Forward, row.Bounds.Start, 1), ct)
                            .ConfigureAwait(false);
                        fragment = window.Fragment;
                        rows.AddRange(window.Rows.Select(line => line with { PhysicalLineNumber = row.Ordinal }));
                        payloadBytes += window.ManagedBytesRead;
                        break;
                    }

                    var text = await ByteLogContentReader.ReadExactLineAsync(extent, row.Bounds, ByteWindowReader.MaximumWindowBytes, ct)
                        .ConfigureAwait(false);
                    payloadBytes += length;
                    rows.Add(new(row.Bounds, text, row.Ordinal));
                }
                if (rows.Count < count && payloadBytes != 0 && fragment == null && rows.LastOrDefault()?.PhysicalLineNumber < sparse[^1].Ordinal)
                    break;
                continue;
            }

            if (block.End - block.Start > ByteWindowReader.MaximumWindowBytes - payloadBytes)
                break;
            var windowSource = new StagedByteExtent(source, block.End);
            var progress = await ByteSequentialTextScan.ReadAsync(windowSource, block.Start, block.FirstOrdinal, block.PhysicalRows,
                AddVisible, shouldPause: null, pause: null, ct).ConfigureAwait(false);
            payloadBytes += progress.BytesFetched;

            bool AddVisible(ByteLineBounds bounds, long? ordinal, ReadOnlySpan<char> text)
            {
                if (block.IncludesIndex(checked((int)(ordinal!.Value - block.FirstOrdinal))))
                {
                    if (skip > 0)
                        skip--;
                    else
                        rows.Add(new(bounds, text.ToString(), ordinal));
                }
                return rows.Count < count;
            }
        }

        await source.ValidateAsync(ct).ConfigureAwait(false);
        return new(snapshot, rows, fragment, payloadBytes);
    }

}

// A staged operation validates the owning source once after its component extents are read.
internal sealed class StagedByteExtent(IByteLogSource source, long end) : IByteLogSource
{
    public ByteLogSnapshot Snapshot { get; } = source.Snapshot with { RawLength = end, DecodableEnd = end };

    public ValueTask<int> ReadAsync(Memory<byte> bytes, long offset, CancellationToken ct)
    {
        if (offset < 0 || offset > end || bytes.Length > end - offset)
            throw new ArgumentOutOfRangeException(nameof(offset));
        return source.ReadAsync(bytes, offset, ct);
    }

    public ValueTask ValidateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }
}
