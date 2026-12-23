namespace LogReader.Infrastructure.Services;

using System.IO;
using System.Text;
using LogReader.Core.Models;

internal static partial class ByteFilteredWindowReader
{
    internal static async Task<string> ReadSelectionAsync(IByteLogSource source, ByteFilterMap map,
        IReadOnlyList<(long Start, long End)> ranges, int maximumCharacters, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maximumCharacters);
        ValidateExtent(source.Snapshot, map);
        var previousEnd = 0L;
        foreach (var (start, end) in ranges)
        {
            if (start < previousEnd || end <= start || end > map.VisibleRows)
                throw new IOException("The selected filtered rows are no longer available.");
            previousEnd = end;
        }

        var text = new StringBuilder();
        var rangeIndex = 0;
        var next = ranges.Count == 0 ? map.VisibleRows : ranges[0].Start;
        var wroteRow = false;
        while (next < map.VisibleRows)
        {
            ct.ThrowIfCancellationRequested();
            var block = map.Blocks[map.LocateDisplayRank(next)];
            var endRank = block.VisibleBefore + block.VisibleRows;
            var extent = new StagedByteExtent(source, block.End);
            if (block.SparseRows is { } sparse)
            {
                while (next < endRank)
                {
                    var bounds = sparse[checked((int)(next - block.VisibleBefore))].Bounds;
                    var row = await ByteLogContentReader.ReadExactLineAsync(extent, bounds, RemainingCharacters(), ct)
                        .ConfigureAwait(false);
                    Append(row);
                }
                continue;
            }

            // Keep scanning through gaps in the selection when the next range is in this block.
            var rank = block.VisibleBefore;
            await ByteSequentialTextScan.ReadAsync(extent, block.Start, block.FirstOrdinal, block.PhysicalRows,
                VisitRow, shouldPause: null, pause: null, ct).ConfigureAwait(false);
            if (next < endRank)
                throw new IOException("The selected filtered rows are no longer available.");

            bool VisitRow(ByteLineBounds _, long? ordinal, ReadOnlySpan<char> row)
            {
                if (block.IncludesIndex(checked((int)(ordinal!.Value - block.FirstOrdinal))) && rank++ == next)
                    Append(row);
                return next < endRank;
            }
        }

        await source.ValidateAsync(ct).ConfigureAwait(false);
        return text.ToString();

        int RemainingCharacters()
        {
            var remaining = maximumCharacters - text.Length - (wroteRow ? Environment.NewLine.Length : 0);
            if (remaining < 0)
                throw new IOException("The selection exceeds the clipboard's text capacity.");
            return remaining;
        }

        void Append(ReadOnlySpan<char> row)
        {
            if (row.Length > RemainingCharacters())
                throw new IOException("The selection exceeds the clipboard's text capacity.");
            if (wroteRow)
                text.Append(Environment.NewLine);
            text.Append(row);
            wroteRow = true;
            next++;
            if (next == ranges[rangeIndex].End)
            {
                rangeIndex++;
                next = rangeIndex < ranges.Count ? ranges[rangeIndex].Start : map.VisibleRows;
            }
        }
    }
}
