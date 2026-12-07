namespace LogReader.App.ViewModels;

using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;

public sealed class SearchResultsFlatCollection : IList, INotifyCollectionChanged, INotifyPropertyChanged
{
    private readonly List<GroupSegment> _segments = new();
    private readonly Dictionary<FileSearchResultViewModel, GroupSegment> _segmentsByFileResult = new();
    private RankedSegments? _rankedSegments;
    private int _count;

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Count => _count;

    public bool IsSynchronized => false;

    public object SyncRoot { get; } = new();

    public bool IsFixedSize => true;

    public bool IsReadOnly => true;

    public object? this[int index]
    {
        get
        {
            var segment = GetSegment(index, out var offset);
            return offset == 0
                ? segment.HeaderRow
                : segment.FileResult.GetHitRow(offset - 1);
        }
        set => throw new NotSupportedException();
    }

    public void Refresh(IReadOnlyList<FileSearchResultViewModel> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        RebuildSegments(results);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    internal void BeginIncremental(IReadOnlyDictionary<string, int> fileOrder)
        => _rankedSegments = new RankedSegments(fileOrder);

    internal void EndIncremental(IReadOnlyList<FileSearchResultViewModel> results)
    {
        if (_rankedSegments == null)
            return;
        _rankedSegments = null;
        RebuildSegments(results);
    }

    internal void InsertIncremental(FileSearchResultViewModel fileResult, IReadOnlyList<FileSearchResultViewModel> results)
    {
        var ranked = _rankedSegments;
        // WPF accepts single-row add notifications. The initially expanded match can have thousands of rows.
        if (ranked == null || fileResult.IsExpanded || !ranked.FileOrder.TryGetValue(fileResult.FilePath, out var rank))
        {
            Refresh(results);
            return;
        }

        var index = ranked.RowsBefore(rank);
        var segment = new GroupSegment(fileResult, fileResult.HeaderRow, rank, 1);
        ranked.Add(segment);
        _segmentsByFileResult.Add(fileResult, segment);
        _count++;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, segment.HeaderRow, index));
    }

    private void RebuildSegments(IReadOnlyList<FileSearchResultViewModel> results)
    {
        _segments.Clear();
        _segmentsByFileResult.Clear();
        _count = 0;
        if (_rankedSegments != null && results.Any(result => !_rankedSegments.FileOrder.ContainsKey(result.FilePath)))
            _rankedSegments = null;
        _rankedSegments?.Clear();

        foreach (var result in results)
        {
            var visibleRowCount = 1 + (result.IsExpanded ? result.HitCount : 0);
            var position = _rankedSegments?.FileOrder[result.FilePath] ?? _count;
            var segment = new GroupSegment(result, result.HeaderRow, position, visibleRowCount);
            if (_rankedSegments != null)
                _rankedSegments.Add(segment);
            else
                _segments.Add(segment);
            _segmentsByFileResult[result] = segment;
            _count += visibleRowCount;
        }
    }

    public int Add(object? value) => throw new NotSupportedException();

    public void Clear() => throw new NotSupportedException();

    public bool Contains(object? value) => IndexOf(value) >= 0;

    public int IndexOf(object? value)
    {
        return value switch
        {
            SearchResultFileHeaderRowViewModel headerRow => IndexOfHeader(headerRow),
            SearchResultHitRowViewModel hitRow => IndexOfHit(hitRow),
            _ => -1
        };
    }

    public void Insert(int index, object? value) => throw new NotSupportedException();

    public void Remove(object? value) => throw new NotSupportedException();

    public void RemoveAt(int index) => throw new NotSupportedException();

    public void CopyTo(Array array, int index)
    {
        ArgumentNullException.ThrowIfNull(array);
        for (var sourceIndex = 0; sourceIndex < _count; sourceIndex++)
            array.SetValue(this[sourceIndex], index + sourceIndex);
    }

    public IEnumerator GetEnumerator()
    {
        for (var index = 0; index < _count; index++)
            yield return this[index]!;
    }

    private GroupSegment GetSegment(int index, out int offset)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _count);

        if (_rankedSegments != null)
            return _rankedSegments.GetSegment(index, out offset);

        var low = 0;
        var high = _segments.Count - 1;
        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            var segment = _segments[mid];
            if (index < segment.Position)
            {
                high = mid - 1;
                continue;
            }

            if (index >= segment.Position + segment.RowCount)
            {
                low = mid + 1;
                continue;
            }

            offset = index - segment.Position;
            return segment;
        }

        throw new ArgumentOutOfRangeException(nameof(index));
    }

    private int IndexOfHeader(SearchResultFileHeaderRowViewModel headerRow)
        => _segmentsByFileResult.TryGetValue(headerRow.FileResult, out var segment) && ReferenceEquals(segment.HeaderRow, headerRow)
            ? GetStartIndex(segment) : -1;

    private int GetStartIndex(GroupSegment segment)
        => _rankedSegments?.RowsBefore(segment.Position) ?? segment.Position;

    private int IndexOfHit(SearchResultHitRowViewModel hitRow)
    {
        if (!_segmentsByFileResult.TryGetValue(hitRow.FileResult, out var segment) ||
            !segment.FileResult.IsExpanded)
        {
            return -1;
        }

        if (hitRow.HitIndex < 0 || hitRow.HitIndex >= segment.FileResult.HitCount)
            return -1;

        return GetStartIndex(segment) + 1 + hitRow.HitIndex;
    }

    private sealed record GroupSegment(
        FileSearchResultViewModel FileResult,
        SearchResultFileHeaderRowViewModel HeaderRow,
        int Position,
        int RowCount);

    // During a disk scan each file has a fixed canonical rank. Keep prefix row counts
    // in a Fenwick tree so a late result does not shift the offsets of existing groups.
    private sealed class RankedSegments(IReadOnlyDictionary<string, int> fileOrder)
    {
        private readonly int[] _rowCounts = new int[fileOrder.Count + 1];
        private readonly GroupSegment?[] _byRank = new GroupSegment?[fileOrder.Count];

        public IReadOnlyDictionary<string, int> FileOrder { get; } = fileOrder;

        public void Clear()
        {
            Array.Clear(_rowCounts);
            Array.Clear(_byRank);
        }

        public void Add(GroupSegment segment)
        {
            _byRank[segment.Position] = segment;
            for (var index = segment.Position + 1; index < _rowCounts.Length; index += index & -index)
                _rowCounts[index] += segment.RowCount;
        }

        public int RowsBefore(int rank)
        {
            var count = 0;
            for (var index = rank; index > 0; index -= index & -index)
                count += _rowCounts[index];
            return count;
        }

        public GroupSegment GetSegment(int rowIndex, out int offset)
        {
            var rank = 0;
            var step = 1 << System.Numerics.BitOperations.Log2((uint)_byRank.Length);
            // Descend the tree to find the last rank whose prefix excludes the requested row.
            for (; step > 0; step >>= 1)
            {
                var next = rank + step;
                if (next < _rowCounts.Length && _rowCounts[next] <= rowIndex)
                {
                    rank = next;
                    rowIndex -= _rowCounts[next];
                }
            }
            offset = rowIndex;
            return _byRank[rank]!;
        }
    }
}
