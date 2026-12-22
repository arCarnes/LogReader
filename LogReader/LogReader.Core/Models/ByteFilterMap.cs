namespace LogReader.Core.Models;

using System.IO;

/// <summary>Immutable display ranks and physical membership for one evaluated byte extent.</summary>
internal sealed class ByteFilterMap
{
    private readonly Block[] _blocks;

    private ByteFilterMap(ByteLogSnapshot snapshot, Block[] blocks, long physicalRows, long visibleRows,
        long evaluatedEnd, ByteLineBounds? lastRow, int retainedBytes)
    {
        Snapshot = snapshot;
        _blocks = blocks;
        PhysicalRows = physicalRows;
        VisibleRows = visibleRows;
        EvaluatedEnd = evaluatedEnd;
        LastRow = lastRow;
        RetainedBytes = retainedBytes;
    }

    internal ByteLogSnapshot Snapshot { get; }
    internal IReadOnlyList<Block> Blocks => _blocks;
    internal long PhysicalRows { get; }
    internal long VisibleRows { get; }
    internal long EvaluatedEnd { get; }
    internal ByteLineBounds? LastRow { get; }
    internal int RetainedBytes { get; }

    internal int LocateDisplayRank(long rank)
    {
        if (rank < 0 || rank >= VisibleRows)
            return -1;
        var low = 0;
        var high = _blocks.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            var block = _blocks[middle];
            if (rank >= block.VisibleBefore + block.VisibleRows)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    internal bool Includes(long ordinal)
        => FindPhysicalBlock(ordinal) is { } block && block.IncludesIndex(checked((int)(ordinal - block.FirstOrdinal)));

    internal long? FindRank(long ordinal)
    {
        if (FindPhysicalBlock(ordinal) is not { } block)
            return null;
        var index = checked((int)(ordinal - block.FirstOrdinal));
        if (!block.IncludesIndex(index))
            return null;
        if (block.VisibleRows == block.PhysicalRows)
            return checked(block.VisibleBefore + index);
        var rank = block.VisibleBefore;
        for (var i = 0; i < index; i++)
            if (block.IncludesIndex(i))
                rank++;
        return rank;
    }

    private Block? FindPhysicalBlock(long ordinal)
    {
        if (ordinal < 1 || ordinal > PhysicalRows)
            return null;

        var low = 0;
        var high = _blocks.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            var block = _blocks[middle];
            if (ordinal < block.FirstOrdinal)
                high = middle;
            else if (ordinal - block.FirstOrdinal >= block.PhysicalRows)
                low = middle + 1;
            else
                return block;
        }
        return null;
    }

    internal readonly record struct VisibleRow(long Ordinal, ByteLineBounds Bounds);

    internal sealed class Block(long start, long end, long firstOrdinal, long visibleBefore, int physicalRows,
        int visibleRows, ulong[]? membership, VisibleRow[]? sparseRows, int retainedBytes)
    {
        internal long Start { get; } = start;
        internal long End { get; } = end;
        internal long FirstOrdinal { get; } = firstOrdinal;
        internal long VisibleBefore { get; } = visibleBefore;
        internal int PhysicalRows { get; } = physicalRows;
        internal int VisibleRows { get; } = visibleRows;
        internal int RetainedBytes { get; } = retainedBytes;
        internal IReadOnlyList<VisibleRow>? SparseRows => sparseRows;

        internal bool IncludesIndex(int index)
        {
            if (index < 0 || index >= PhysicalRows)
                return false;
            if (sparseRows != null)
                return sparseRows.Any(row => row.Ordinal - FirstOrdinal == index);
            return membership == null ? VisibleRows != 0 : (membership[index / 64] & (1UL << (index % 64))) != 0;
        }
    }

    internal sealed class Builder
    {
        internal const int MaximumBlockRows = 4_096;
        internal const int NominalBlockBytes = 1024 * 1024;
        private const int PerBlockOverhead = 96;
        private const int VisibleRowBytes = 4 * sizeof(long);
        private readonly List<Block> _blocks = new();
        private readonly ulong[] _membership = new ulong[MaximumBlockRows / 64];
        private readonly VisibleRow[] _fewVisible = new VisibleRow[MaximumBlockRows / 8 / VisibleRowBytes];
        private readonly int _maximumBytes;
        private readonly ByteLogSnapshot _snapshot;
        private readonly ByteFilterMemoryBudget _memoryBudget;
        private int _bytes;
        private long _start;
        private long _end;
        private long _physicalRows;
        private long _visibleRows;
        private int _blockRows;
        private int _blockVisible;
        private ByteLineBounds? _lastRow;
        private bool _built;

        internal Builder(ByteLogSnapshot snapshot, int maximumBytes, ByteFilterMap? previous = null,
            ByteFilterMemoryBudget? memoryBudget = null)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maximumBytes);
            _snapshot = snapshot;
            _maximumBytes = maximumBytes;
            _memoryBudget = memoryBudget ?? ByteFilterMemoryBudget.Shared;
            _start = _end = snapshot.PreambleLength;
            if (previous?._blocks.LastOrDefault() is { } last)
            {
                if (snapshot.Generation != previous.Snapshot.Generation || snapshot.Encoding != previous.Snapshot.Encoding ||
                    snapshot.PreambleLength != previous.Snapshot.PreambleLength || snapshot.DecodableEnd < previous.EvaluatedEnd)
                    throw new InvalidOperationException("The filtered extent cannot advance across a file replacement.");
                _blocks.AddRange(previous._blocks.Take(previous._blocks.Length - 1));
                _bytes = previous.RetainedBytes - last.RetainedBytes;
                if (_bytes > _maximumBytes)
                    throw new IOException("The filtered display map exceeds its memory budget.");
                _physicalRows = last.FirstOrdinal - 1;
                _visibleRows = last.VisibleBefore;
                _start = _end = last.Start;
            }
        }

        internal long Start => _start;
        internal long FirstOrdinal => checked(_physicalRows + 1);

        internal void Add(ByteLineBounds bounds, bool visible)
        {
            if (_built || bounds.Start != _end || bounds.NextStart <= bounds.Start ||
                bounds.ContentEnd < bounds.Start || bounds.ContentEnd > bounds.NextStart || bounds.NextStart > _snapshot.DecodableEnd)
                throw new InvalidOperationException("A display map requires contiguous source rows in a single extent.");

            if (_blockRows == MaximumBlockRows || _blockRows != 0 && bounds.NextStart - _start > NominalBlockBytes)
                Flush();

            if (visible)
            {
                _membership[_blockRows / 64] |= 1UL << (_blockRows % 64);
                if (_blockVisible < _fewVisible.Length)
                    _fewVisible[_blockVisible] = new(checked(_physicalRows + _blockRows + 1), bounds);
                _blockVisible++;
            }
            _blockRows++;
            _end = bounds.NextStart;
            _lastRow = bounds;
        }

        internal ByteFilterMap Build()
        {
            if (_built || _end != _snapshot.DecodableEnd)
                throw new InvalidOperationException("A display map can be published once after evaluating the captured extent.");
            Flush();
            _built = true;
            var map = new ByteFilterMap(_snapshot, _blocks.ToArray(), _physicalRows, _visibleRows, _end, _lastRow, _bytes);
            _memoryBudget.Admit(map);
            return map;
        }

        private void Flush()
        {
            if (_blockRows == 0)
                return;

            var mixed = _blockVisible != 0 && _blockVisible != _blockRows;
            var words = mixed ? (_blockRows + 63) / 64 : 0;
            var sparse = _blockRows == 1 && _blockVisible == 1 && _end - _start > NominalBlockBytes ||
                mixed && _blockVisible <= _fewVisible.Length && _blockVisible * VisibleRowBytes < words * sizeof(ulong);
            var bytes = PerBlockOverhead + (sparse ? _blockVisible * VisibleRowBytes : words * sizeof(ulong));
            if (bytes > _maximumBytes - _bytes)
                throw new IOException("The filtered display map exceeds its memory budget.");
            var membership = mixed && !sparse ? _membership.AsSpan(0, words).ToArray() : null;
            var visibleRows = sparse ? _fewVisible.AsSpan(0, _blockVisible).ToArray() : null;
            _blocks.Add(new(_start, _end, checked(_physicalRows + 1), _visibleRows, _blockRows, _blockVisible, membership, visibleRows, bytes));
            _bytes += bytes;
            _physicalRows = checked(_physicalRows + _blockRows);
            _visibleRows = checked(_visibleRows + _blockVisible);
            _start = _end;
            _blockRows = _blockVisible = 0;
            Array.Clear(_membership);
        }
    }
}
