namespace LogReader.Infrastructure.Services;

using System.IO;
using LogReader.Core.Models;

internal static partial class ByteFilteredWindowReader
{
    // Find the earliest rank whose suffix can be read in one window. Dense blocks are read from
    // their first physical row even when the first few matching rows are skipped.
    internal static long FindEndRank(ByteFilterMap map, int count)
        => FindPrecedingRank(map, map.VisibleRows, count);

    internal static long FindPrecedingRank(ByteFilterMap map, long endRank, long count)
    {
        var first = endRank;
        long remainingBytes = ByteWindowReader.MaximumWindowBytes;
        while (first > 0 && count > 0)
        {
            var block = map.Blocks[map.LocateDisplayRank(first - 1)];
            if (block.SparseRows is { } sparse)
            {
                for (var i = checked((int)(first - block.VisibleBefore)) - 1; i >= 0 && count > 0; i--)
                {
                    var length = sparse[i].Bounds.NextStart - sparse[i].Bounds.Start;
                    if (length > remainingBytes)
                        return first == endRank ? first - 1 : first;
                    remainingBytes -= length;
                    first--;
                    count--;
                }
            }
            else
            {
                var length = block.End - block.Start;
                if (length > remainingBytes)
                    break;
                remainingBytes -= length;
                var take = Math.Min(count, first - block.VisibleBefore);
                first -= take;
                count -= take;
            }
        }

        return first;
    }

    internal static async Task<ByteLogWindow> ReadAsync(IByteLogSource source, ByteFilterMap map, long displayRank, int count,
        CancellationToken ct, ByteWindowPageCache? cache = null, ByteLogWindow? previous = null, long previousRank = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var snapshot = source.Snapshot;
        ValidateExtent(snapshot, map);

        var rows = new List<ByteWindowRow>(count);
        ByteWindowFragment? fragment = null;
        long payloadBytes = 0;
        long reusedSparseBytes = 0;
        var dense = cache == null ? null : new FilteredBytePages(source, cache, map.PageCacheScope);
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
                        var rowExtent = new StagedByteExtent(source, row.Bounds.NextStart);
                        var window = await ByteWindowReader.ReadAsync(rowExtent, new(ByteWindowDirection.Forward, row.Bounds.Start, 1), ct)
                            .ConfigureAwait(false);
                        fragment = window.Fragment;
                        rows.AddRange(window.Rows.Select(line => line with { PhysicalLineNumber = row.Ordinal }));
                        payloadBytes += window.ManagedBytesRead;
                        break;
                    }

                    var priorIndex = block.VisibleBefore + i - previousRank;
                    if (previous?.Snapshot == snapshot && priorIndex >= 0 && priorIndex < previous.Rows.Count &&
                        previous.Rows[(int)priorIndex] is { } existing && existing.Bounds == row.Bounds)
                    {
                        rows.Add(existing);
                        payloadBytes += length;
                        reusedSparseBytes += length;
                        continue;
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
            var windowSource = new StagedByteExtent(dense ?? source, block.End);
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
        dense?.Publish();
        return new(snapshot, rows, fragment, payloadBytes - reusedSparseBytes - (dense?.ReusedBytes ?? 0));
    }

    private static void ValidateExtent(ByteLogSnapshot snapshot, ByteFilterMap map)
    {
        if (!snapshot.HasSameSourceAs(map.Snapshot) || snapshot.DecodableEnd < map.EvaluatedEnd)
            throw new IOException("The filtered display map belongs to a different file extent.");
    }

    private sealed class FilteredBytePages(IByteLogSource source, ByteWindowPageCache cache, object scope) : IByteLogSource
    {
        private readonly List<(long Offset, byte[] Bytes)> _pending = new();
        public ByteLogSnapshot Snapshot => source.Snapshot;
        internal long ReusedBytes { get; private set; }

        public async ValueTask<int> ReadAsync(Memory<byte> bytes, long offset, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (cache.Get(source, offset, scope) is { } cached && cached.Length == bytes.Length)
            {
                cached.AsSpan().CopyTo(bytes.Span);
                ReusedBytes += bytes.Length;
            }
            else
            {
                await ByteLogFile.ReadFullyAsync(source.ReadAsync, bytes, offset, ct).ConfigureAwait(false);
                _pending.Add((offset, bytes.ToArray()));
            }
            return bytes.Length;
        }

        public ValueTask ValidateAsync(CancellationToken ct) => source.ValidateAsync(ct);

        internal void Publish()
        {
            foreach (var (offset, bytes) in _pending)
                cache.Add(source, offset, bytes, scope);
        }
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
