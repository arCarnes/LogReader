namespace LogReader.Core.Models;

internal readonly record struct LineCheckpoint(long Number, long Offset);

/// <summary>Retains ordinal evidence from a single contiguous count beginning at the first row.</summary>
internal sealed class SparseLineCheckpoints
{
    private const long RowsPerCheckpoint = 4096;
    private const long BytesPerCheckpoint = 1024 * 1024;
    private const int EntryBytes = 2 * sizeof(long);
    private readonly LineCheckpoint[] _entries;
    private int _count;
    private long _spacing = 1;

    internal SparseLineCheckpoints(ByteLogSnapshot snapshot, int maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumBytes, EntryBytes);
        Snapshot = snapshot;
        EvaluatedThrough = snapshot.PreambleLength;
        _entries = new LineCheckpoint[maximumBytes / EntryBytes];
    }

    internal ByteLogSnapshot Snapshot { get; }
    internal long EvaluatedThrough { get; private set; }
    internal long EvaluatedRows { get; private set; }
    internal long? TotalRows { get; private set; }
    internal int Count => _count;
    internal int RetainedBytes => _entries.Length * EntryBytes;

    internal SparseLineCheckpoints ContinueFrom(ByteLogSnapshot snapshot, long offset, long rows)
    {
        if (TotalRows == null || !Snapshot.Generation.IsKnown || Snapshot.Generation != snapshot.Generation ||
            Snapshot.Encoding != snapshot.Encoding || Snapshot.PreambleLength != snapshot.PreambleLength ||
            offset < snapshot.PreambleLength || offset > snapshot.DecodableEnd || rows < 0 || rows > EvaluatedRows)
            throw new InvalidOperationException("Sparse checkpoints can advance only within their original file generation.");

        var advanced = new SparseLineCheckpoints(snapshot, RetainedBytes)
        {
            EvaluatedThrough = offset,
            EvaluatedRows = rows,
            _spacing = _spacing
        };
        for (var i = 0; i < _count && _entries[i].Number <= rows; i++)
            advanced._entries[advanced._count++] = _entries[i];
        return advanced;
    }

    internal void Record(ByteLineBounds row)
    {
        if (TotalRows.HasValue || row.Start != EvaluatedThrough || row.NextStart <= row.Start ||
            row.NextStart > Snapshot.DecodableEnd || row.ContentEnd < row.Start || row.ContentEnd > row.NextStart ||
            (!row.IsTerminated && row.NextStart != Snapshot.DecodableEnd))
            throw new InvalidOperationException("A checkpoint count must cover contiguous, complete rows from the file start.");

        var ordinal = checked(EvaluatedRows + 1);
        if (_count == 0 || _entries.Length > 1 && ShouldRecord(ordinal, row.Start))
        {
            if (_count == _entries.Length)
                Thin();
            if (_count == 0 || ShouldRecord(ordinal, row.Start))
                _entries[_count++] = new(ordinal, row.Start);
        }

        EvaluatedRows = ordinal;
        EvaluatedThrough = row.NextStart;
    }

    internal void Complete()
    {
        if (EvaluatedThrough != Snapshot.DecodableEnd)
            throw new InvalidOperationException("The exact total requires contiguous coverage through the captured EOF.");
        TotalRows = EvaluatedRows;
    }

    internal LineCheckpoint? FindAtOrBeforeLine(long number)
    {
        if (number <= 0 || number > EvaluatedRows)
            return null;

        var first = 0;
        var end = _count;
        while (first < end)
        {
            var middle = first + (end - first) / 2;
            if (_entries[middle].Number <= number)
                first = middle + 1;
            else
                end = middle;
        }
        return first == 0 ? null : _entries[first - 1];
    }

    internal void RememberRequestedStart(long number, long offset)
    {
        if (!TotalRows.HasValue || number <= 0 || number > EvaluatedRows || offset < Snapshot.PreambleLength ||
            offset >= EvaluatedThrough || _count == _entries.Length)
            return;
        var index = Array.BinarySearch(_entries, 0, _count, new LineCheckpoint(number, offset), NumberComparer.Instance);
        if (index >= 0)
            return;

        index = ~index;
        Array.Copy(_entries, index, _entries, index + 1, _count - index);
        _entries[index] = new(number, offset);
        _count++;
    }

    private sealed class NumberComparer : IComparer<LineCheckpoint>
    {
        internal static NumberComparer Instance { get; } = new();
        public int Compare(LineCheckpoint left, LineCheckpoint right) => left.Number.CompareTo(right.Number);
    }

    private bool ShouldRecord(long number, long offset)
    {
        var last = _entries[_count - 1];
        return number - last.Number >= RowsPerCheckpoint * _spacing || offset - last.Offset >= BytesPerCheckpoint * _spacing;
    }

    private void Thin()
    {
        var kept = 0;
        for (var index = 0; index < _count; index += 2)
            _entries[kept++] = _entries[index];
        _count = kept;
        _spacing = Math.Min(_spacing * 2, long.MaxValue / BytesPerCheckpoint);
    }
}
