namespace LogReader.App.ViewModels;

using System.IO;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

public partial class LogTabViewModel
{
    private readonly List<(long Start, long End)> _selectedByteRanges = new();
    private readonly Dictionary<long, ByteSelectionWitness> _byteSelectionWitnesses = new();
    private List<(long Start, long End)>? _byteExtensionBase;
    private (long Start, long End)? _byteSelectionAnchor;
    private ByteLineBounds? _byteSelectionCaret;
    private ByteLogSnapshot? _byteSelectionSnapshot;
    private ByteFilterMap? _byteSelectionFilter;
    private long _byteSelectionRevision;
    private CancellationTokenSource? _fragmentSelection;
    private LogLineViewModel? _selectingFragmentRow;

    private bool IsByteSelectionCurrent => _byteSelectionSnapshot == _session.ReadableSnapshot &&
        ReferenceEquals(_byteSelectionFilter, ActiveByteFilterMap);

    internal bool HasByteCaret => _byteSelectionCaret != null && IsByteSelectionCurrent;

    internal bool HasCopyableSelection => UsesByteNavigation
        ? _selectedByteRanges.Count > 0 && IsByteSelectionCurrent
        : _selectedLineNumbers.Count > 0;

    internal bool IsByteRowSelected(LogLineViewModel row)
    {
        if (!HasCopyableSelection)
            return false;
        if (_byteSelectionFilter is { } map)
            return GetByteDisplayRank(row, map) is { } rank && _selectedByteRanges.Any(range => rank >= range.Start && rank < range.End);
        if (row.SourceBounds is { } bounds)
            return _selectedByteRanges.Any(range => bounds.Start >= range.Start && bounds.NextStart <= range.End);
        return row.SourceFragment is { } fragment &&
            _selectedByteRanges.Any(range => fragment.Start >= range.Start && fragment.PreviousOffset < range.End && fragment.End <= range.End);
    }

    private long? GetByteDisplayRank(LogLineViewModel row, ByteFilterMap map)
    {
        if (row.FilteredRank is not { } rank || !ReferenceEquals(_viewportService.AppliedByteMap, map) ||
            _viewportService.ByteWindow?.Snapshot != _session.ReadableSnapshot)
            return null;

        var index = rank - _viewportService.ByteDisplayRank;
        return index >= 0 && index < _visibleLines.Count && ReferenceEquals(_visibleLines[(int)index], row) ? rank : null;
    }

    internal bool SelectByteRow(LogLineViewModel row, bool extend, bool toggle)
    {
        CancelFragmentSelection();
        if (row.SourceBounds is not { } bounds || !_visibleLines.Contains(row) ||
            _viewportService.ByteWindow?.Snapshot is not { } snapshot || snapshot != _session.ReadableSnapshot)
            return false;

        CommitByteSelection(row, new(bounds, row.Text, null), snapshot, extend, toggle);
        return true;
    }

    internal async Task SelectByteRowAsync(LogLineViewModel row, bool extend, bool toggle)
    {
        if (row.SourceFragment is not { } fragment)
        {
            SelectByteRow(row, extend, toggle);
            return;
        }
        if (!CanReadByteViewport || !_visibleLines.Contains(row) ||
            _viewportService.ByteWindow?.Snapshot is not { } snapshot || snapshot != _session.ReadableSnapshot)
            return;

        CancelFragmentSelection();
        _byteSelectionRevision++;
        using var cancellation = new CancellationTokenSource();
        _fragmentSelection = cancellation;
        _selectingFragmentRow = row;
        var session = _session;
        var map = ActiveByteFilterMap;
        try
        {
            var bounds = await session.ReadByteSourceAsync(async (source, ct) =>
            {
                if (source.Snapshot != snapshot || !await ByteLogContentReader.MatchesFragmentAsync(source, fragment, ct).ConfigureAwait(false))
                    throw new IOException("The displayed row changed before selection completed.");
                var resolved = await ByteWindowReader.ResolveLineAsync(source, fragment.PreviousOffset, ct).ConfigureAwait(false);
                if (!resolved.ContainsFragment(fragment))
                    throw new IOException("The displayed fragment no longer belongs to the selected row.");
                if (map != null && resolved.NextStart > map.EvaluatedEnd)
                    throw new IOException("The displayed row is awaiting filter evaluation.");
                return resolved;
            }, cancellation.Token);
            if (!cancellation.IsCancellationRequested && ReferenceEquals(_session, session) &&
                CanReadByteViewport && _session.ReadableSnapshot == snapshot && ReferenceEquals(map, ActiveByteFilterMap) && _visibleLines.Contains(row))
                CommitByteSelection(row, new(bounds, null, fragment), snapshot, extend, toggle);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_fragmentSelection, cancellation))
            {
                _fragmentSelection = null;
                _selectingFragmentRow = null;
            }
        }
    }

    private void CancelFragmentSelection()
    {
        _fragmentSelection?.Cancel();
        _fragmentSelection = null;
        _selectingFragmentRow = null;
    }

    private void CommitByteSelection(LogLineViewModel row, ByteSelectionWitness selected, ByteLogSnapshot snapshot, bool extend, bool toggle)
    {
        var bounds = selected.Bounds;
        var map = ActiveByteFilterMap;
        var range = map == null ? (bounds.Start, End: bounds.NextStart) : GetByteDisplayRank(row, map) is { } rank
            ? (Start: rank, End: checked(rank + 1)) : ((long Start, long End)?)null;
        if (range is not { } position)
            return;

        if (_byteSelectionSnapshot != snapshot || !ReferenceEquals(_byteSelectionFilter, map))
            ClearByteSelection();
        _byteSelectionSnapshot = snapshot;
        _byteSelectionFilter = map;

        if (extend)
        {
            var anchor = _byteSelectionAnchor ?? position;
            _byteSelectionAnchor = anchor;
            if (toggle)
                _byteExtensionBase ??= new(_selectedByteRanges);
            else
                _byteExtensionBase = null;
            _selectedByteRanges.Clear();
            if (_byteExtensionBase != null)
                _selectedByteRanges.AddRange(_byteExtensionBase);
            IncludeByteRange(Math.Min(anchor.Start, position.Start), Math.Max(anchor.End, position.End));
        }
        else
        {
            _byteExtensionBase = null;
            _byteSelectionAnchor = position;
            if (!toggle)
                _selectedByteRanges.Clear();
            var index = _selectedByteRanges.FindIndex(item => item.Start <= position.Start && item.End >= position.End);
            if (toggle && index >= 0)
            {
                var previous = _selectedByteRanges[index];
                _selectedByteRanges.RemoveAt(index);
                if (previous.End > position.End)
                    _selectedByteRanges.Insert(index, (position.End, previous.End));
                if (previous.Start < position.Start)
                    _selectedByteRanges.Insert(index, (previous.Start, position.Start));
            }
            else
                IncludeByteRange(position.Start, position.End);
        }

        _byteSelectionCaret = bounds;
        if (IsByteRowSelected(row))
            _byteSelectionWitnesses[bounds.Start] = selected with { SelectionRange = position };
        foreach (var witness in _byteSelectionWitnesses.Values.ToArray())
        {
            if (!_selectedByteRanges.Any(item => item.Start == witness.SelectionRange.Start || item.End == witness.SelectionRange.End))
                _byteSelectionWitnesses.Remove(witness.Bounds.Start);
        }
        _byteSelectionRevision++;
        PublishSelectionChanged();
    }

    internal async Task MoveByteSelectionAsync(int delta, bool extend, bool additive)
    {
        CancelFragmentSelection();
        var selection = ++_byteSelectionRevision;
        var caret = HasByteCaret ? _byteSelectionCaret : null;
        var index = caret is { } bounds ? FindVisibleByteCaret(bounds) : -1;
        if (index < 0)
        {
            if (_visibleLines.FirstOrDefault() is { } first)
                await SelectByteRowAsync(first, extend, toggle: extend && additive);
            return;
        }

        var next = index + delta;
        if (next < 0 || next >= _visibleLines.Count)
        {
            var previousFragment = _visibleLines[index].SourceFragment;
            if (AutoScrollEnabled || !await _viewportService.StepByteRowsAsync(delta) ||
                !CanReadByteViewport || !HasByteCaret || _byteSelectionCaret != caret ||
                _byteSelectionRevision != selection)
                return;

            var owningRow = caret!.Value;
            index = FindVisibleByteCaret(owningRow);
            next = index + delta;
            if (index >= 0 && previousFragment is { } previous && _visibleLines[index].SourceFragment is { } current &&
                (delta > 0 ? current.NextOffset > previous.NextOffset : current.PreviousOffset < previous.PreviousOffset))
            {
                // Moving within an oversized row changes the visible interval, but its selection
                // range and Shift anchor continue to refer to the whole row.
                CommitByteSelection(_visibleLines[index], new(owningRow, null, current), _byteSelectionSnapshot!.Value,
                    extend, toggle: extend && additive);
                return;
            }
            if (index < 0)
            {
                // A byte-limited window can move completely past the previous caret.
                next = delta > 0 ? 0 : _visibleLines.Count - 1;
                if (next < 0 || next >= _visibleLines.Count ||
                    ByteRowStart(_visibleLines[next]) is not { } offset ||
                    (delta > 0 ? offset < owningRow.NextStart : offset >= owningRow.Start))
                    return;
            }
        }
        if (next >= 0 && next < _visibleLines.Count)
            await SelectByteRowAsync(_visibleLines[next], extend, toggle: extend && additive);
    }

    private int FindVisibleByteCaret(ByteLineBounds bounds)
    {
        for (var index = 0; index < _visibleLines.Count; index++)
        {
            var row = _visibleLines[index];
            if (row.SourceBounds == bounds || row.SourceFragment is { } fragment && bounds.ContainsFragment(fragment))
                return index;
        }
        return -1;
    }

    private static long? ByteRowStart(LogLineViewModel row)
        => row.SourceBounds?.Start ?? row.SourceFragment?.PreviousOffset;

    private void IncludeByteRange(long start, long end)
    {
        var index = 0;
        while (index < _selectedByteRanges.Count && _selectedByteRanges[index].End < start)
            index++;
        while (index < _selectedByteRanges.Count && _selectedByteRanges[index].Start <= end)
        {
            var existing = _selectedByteRanges[index];
            start = Math.Min(start, existing.Start);
            end = Math.Max(end, existing.End);
            _selectedByteRanges.RemoveAt(index);
        }
        _selectedByteRanges.Insert(index, (start, end));
    }

    private void ClearByteSelection()
    {
        _byteSelectionRevision++;
        _selectedByteRanges.Clear();
        _byteSelectionWitnesses.Clear();
        _byteSelectionAnchor = null;
        _byteSelectionCaret = null;
        _byteSelectionSnapshot = null;
        _byteSelectionFilter = null;
        _byteExtensionBase = null;
    }

    private async Task CopySelectedByteRowsAsync(Action<string> publishText, CancellationToken ct)
    {
        var copy = await InvokeOnUiAsync(() => (Session: _session, Snapshot: _byteSelectionSnapshot,
            Ranges: _selectedByteRanges.ToArray(), Witnesses: _byteSelectionWitnesses.Values.ToArray(),
            Filter: _byteSelectionFilter, Lifecycle: SelectionLifecycleRevision)).ConfigureAwait(false);
        if (copy.Ranges.Length == 0 || copy.Snapshot == null || IsShutdownOrDisposed)
            return;

        const int maximumClipboardCharacters = (int.MaxValue - 32) / sizeof(char);
        bool IsCurrent() => !IsShutdownOrDisposed && ReferenceEquals(copy.Session, _session) &&
            copy.Lifecycle == SelectionLifecycleRevision && copy.Snapshot == copy.Session.ReadableSnapshot &&
            ReferenceEquals(copy.Filter, ActiveByteFilterMap);

        try
        {
            var text = await copy.Session.ReadByteSourceAsync(async (source, token) =>
            {
                if (!IsCurrent() || copy.Snapshot != source.Snapshot)
                    throw new IOException("The file changed before Copy completed.");
                foreach (var witness in copy.Witnesses)
                {
                    var matches = witness.Fragment is { } fragment
                        ? await ByteLogContentReader.MatchesFragmentAsync(source, fragment, token).ConfigureAwait(false)
                        : string.Equals(witness.Text, await ByteLogContentReader.ReadExactLineAsync(source, witness.Bounds,
                            witness.Text!.Length, token).ConfigureAwait(false), StringComparison.Ordinal);
                    if (!matches)
                        throw new IOException("A selected line changed before Copy completed.");
                }

                return copy.Filter is { } filter
                    ? await ByteFilteredWindowReader.ReadSelectionAsync(source, filter, copy.Ranges, maximumClipboardCharacters, token).ConfigureAwait(false)
                    : await ByteLogContentReader.ReadSelectionAsync(source, copy.Ranges, maximumClipboardCharacters, token).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            await PublishSelectedTextAsync(text, publishText, IsCurrent,
                "The file changed before Copy completed.", ct).ConfigureAwait(false);
        }
        catch (Exception) when (IsShutdownOrDisposed)
        {
            // Closing a tab cancels publication of the captured selection.
        }
    }

    private sealed record ByteSelectionWitness(ByteLineBounds Bounds, string? Text, ByteWindowFragment? Fragment)
    {
        internal (long Start, long End) SelectionRange { get; init; }
    }
}
