namespace LogReader.Infrastructure.Services;

using LogReader.Core.Models;

internal readonly record struct SparseExactLineRequest(bool FromEnd, long StartLine, int Skip, int Count);

internal sealed record SparseExactLineResult(ByteLogSnapshot Snapshot, int TotalLineCount, IReadOnlyList<BoundedIndexedLine> Lines);

internal sealed record SparseExactCount(SparseLineCheckpoints Checkpoints, ByteLineBounds? LastRow)
{
    internal (long Number, ByteLineBounds Bounds)? LastRequestedStart { get; set; }
}

internal static class SparseExactLineReader
{
    internal static async Task<(SparseExactCount Count, List<(long Number, ByteLineBounds Bounds)> Retained)> CountAsync(
        IByteLogSource file, SparseExactLineRequest range, int checkpointBytes, SparseExactCount? previous, CancellationToken ct)
    {
        var snapshot = file.Snapshot;
        var start = (long)snapshot.PreambleLength;
        var firstOrdinal = 1L;
        var lastRow = previous?.LastRow;
        SparseLineCheckpoints checkpoints;
        if (previous is { } prior)
        {
            var lastOrdinal = prior.Checkpoints.TotalRows!.Value;
            var resume = await ByteTailBoundaryReader.FindAsync(file, prior.Checkpoints.EvaluatedThrough, prior.LastRow, ct).ConfigureAwait(false);
            start = resume.Offset;
            firstOrdinal = checked(lastOrdinal + (resume.ReplaysPreviousRow ? 0 : 1));
            checkpoints = prior.Checkpoints.ContinueFrom(snapshot, start, checked(firstOrdinal - 1));
        }
        else
            checkpoints = new(snapshot, checkpointBytes);

        var retained = new List<(long Number, ByteLineBounds Bounds)>(range.Count);
        var wantedFirst = checked(range.StartLine + range.Skip);
        var wantedEnd = checked(wantedFirst + range.Count);
        await ByteSequentialScan.ReadBoundsAsync(file, start, firstOrdinal, long.MaxValue, Record,
            maximumCheckpointBytes: null, ct).ConfigureAwait(false);
        checkpoints.Complete();
        return (new(checkpoints, lastRow), retained);

        void Record(ByteLineBounds bounds, long? ordinal)
        {
            var number = ordinal!.Value;
            checkpoints.Record(bounds);
            lastRow = bounds;
            if (!range.FromEnd && number >= wantedFirst && number < wantedEnd)
                retained.Add((number, bounds));
        }
    }

    internal static async Task<SparseExactLineResult> ReadAsync(ByteLogFile file, SparseExactCount count, SparseExactLineRequest range,
        List<(long Number, ByteLineBounds Bounds)>? coldRows, int maximumPerLine, int maximumTotal, CancellationToken ct)
    {
        var snapshot = file.Snapshot;
        var total = count.Checkpoints.TotalRows!.Value;
        if (total > int.MaxValue)
            throw new IndexedLogSessionCapacityExceededException("The exact physical line count exceeds the response contract's capacity.");
        var last = range.FromEnd ? Math.Max(0, total - range.Skip) : Math.Min(total, checked(range.StartLine + range.Skip + range.Count - 1));
        var first = range.FromEnd ? Math.Max(1, checked(last - range.Count + 1)) : checked(range.StartLine + range.Skip);
        var take = last >= first ? checked((int)(last - first + 1)) : 0;
        var result = new List<BoundedIndexedLine>(take);
        if (take > 0)
        {
            var selected = coldRows is { Count: > 0 } && coldRows.Count == take && coldRows[0].Number == first
                ? coldRows : new List<(long Number, ByteLineBounds Bounds)>(take);
            if (take == 1 && selected.Count == 0)
            {
                if (first == total && count.LastRow is { } final && final.NextStart == snapshot.DecodableEnd)
                    selected.Add((first, final));
                else if (count.LastRequestedStart is { } remembered && remembered.Number == first)
                    selected.Add(remembered);
            }
            if (selected.Count == 0)
            {
                var checkpoint = count.Checkpoints.FindAtOrBeforeLine(first) ?? new LineCheckpoint(1, snapshot.PreambleLength);
                await ByteSequentialScan.ReadBoundsAsync(file.MeasureReadsAs("sparseRangeBounds"), checkpoint.Offset, checkpoint.Number,
                    checked(last - checkpoint.Number + 1),
                    (bounds, ordinal) =>
                    {
                        if (ordinal >= first)
                            selected.Add((ordinal.Value, bounds));
                    }, maximumCheckpointBytes: null, ct, validateAfter: false).ConfigureAwait(false);
            }
            var remaining = maximumTotal;
            var textSource = file.MeasureReadsAs("sparseReturnedText");
            foreach (var (number, bounds) in selected)
            {
                if (remaining <= 0)
                    break;
                var line = await ByteLogContentReader.ReadBoundedPrefixAsync(textSource, bounds, Math.Min(maximumPerLine, remaining), ct)
                    .ConfigureAwait(false);
                result.Add(new(checked((int)number - 1), line.Text, line.IsTruncated));
                remaining -= line.Text.Length;
            }
            await file.ValidateAsync(ct).ConfigureAwait(false);
            if (selected.Count > 0)
            {
                count.Checkpoints.RememberRequestedStart(selected[0].Number, selected[0].Bounds.Start);
                count.LastRequestedStart = selected[0];
            }
            return new(snapshot, (int)total, result);
        }
        await file.ValidateAsync(ct).ConfigureAwait(false);
        return new(snapshot, (int)total, result);
    }
}
