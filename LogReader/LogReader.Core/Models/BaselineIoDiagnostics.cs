namespace LogReader.Core.Models;

/// <summary>Opt-in managed source I/O and work accounting for the performance harnesses.</summary>
internal sealed class BaselineIoDiagnostics : IDisposable
{
    private static readonly AsyncLocal<BaselineIoDiagnostics?> Active = new();
    private readonly BaselineIoDiagnostics? _previous = Active.Value;
    private readonly Dictionary<string, int> _sources;
    private readonly object _gate = new();
    private readonly Dictionary<(string Operation, int Source), ReadCounts> _reads = new();
    private readonly Dictionary<(string Operation, int Source), long> _events = new();
    private readonly Dictionary<string, WorkCounts> _work = new();
    private TaskCompletionSource? _changed;
    private int _mappedFiles;
    private long _mappedBytes;
    private long _peakMappedBytes;
    private int _mapsCreated;
    private int _mapsExpanded;
    private int _mapsReleased;

    internal BaselineIoDiagnostics(IEnumerable<string> sourcePaths)
    {
        _sources = sourcePaths.Select((path, index) => (Path: Path.GetFullPath(path), Index: index))
            .ToDictionary(source => source.Path, source => source.Index, StringComparer.OrdinalIgnoreCase);
        Active.Value = this;
    }

    internal static BaselineIoDiagnostics? Current => Active.Value;
    internal Func<ValueTask>? OnBytePayloadReadIssued { get; init; }

    internal void Read(string operation, string path, long offset, int length)
    {
        if (!_sources.TryGetValue(path, out var source))
            return;

        lock (_gate)
        {
            var key = (operation, source);
            if (!_reads.TryGetValue(key, out var counts))
                _reads.Add(key, counts = new ReadCounts());
            counts.Calls++;
            counts.Bytes += length;
            if (length != 0)
                counts.AddRange(offset, checked(offset + length));
        }
    }

    internal void Record(string operation, string path)
    {
        if (!_sources.TryGetValue(path, out var source))
            return;

        lock (_gate)
        {
            var key = (operation, source);
            _events[key] = _events.GetValueOrDefault(key) + 1;
            SignalChanged();
        }
    }

    internal IDisposable StartWork(string operation)
    {
        lock (_gate)
        {
            if (!_work.TryGetValue(operation, out var counts))
                _work.Add(operation, counts = new WorkCounts());
            counts.Started++;
            counts.Active++;
            counts.Peak = Math.Max(counts.Peak, counts.Active);
            return new WorkLease(this, counts);
        }
    }

    internal void ChangeMappedStorage(long previousBytes, long currentBytes)
    {
        lock (_gate)
        {
            _mappedBytes += currentBytes - previousBytes;
            _peakMappedBytes = Math.Max(_peakMappedBytes, _mappedBytes);
            if (previousBytes == 0)
            {
                _mappedFiles++;
                _mapsCreated++;
            }
            else if (currentBytes == 0)
            {
                _mappedFiles--;
                _mapsReleased++;
            }
            else
                _mapsExpanded++;
        }
    }

    internal async Task WaitForEventsAsync(string operation, string path, int count, CancellationToken ct)
    {
        var key = (operation, _sources[path]);
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_events.GetValueOrDefault(key) >= count)
                    return;
                changed = NextChange();
            }
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    internal async Task WaitForIdleAsync(CancellationToken ct)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_work.Values.All(work => work.Active == 0))
                    return;
                changed = NextChange();
            }
            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    // Reports intervals so overlapping reads before and after a milestone stay attributable.
    internal Interval TakeInterval(string milestone, double elapsedMilliseconds)
    {
        lock (_gate)
        {
            var reads = _reads.OrderBy(x => x.Key.Operation).ThenBy(x => x.Key.Source).Select(x =>
                new ReadSummary(x.Key.Operation, x.Key.Source, x.Value.Calls, x.Value.Bytes,
                    x.Value.Ranges.Sum(range => range.End - range.Start), x.Value.Ranges.ToArray())).ToArray();
            var events = _events.OrderBy(x => x.Key.Operation).ThenBy(x => x.Key.Source).Select(x =>
                new EventSummary(x.Key.Operation, x.Key.Source, x.Value)).ToArray();
            var work = _work.OrderBy(x => x.Key).Select(x =>
                new WorkSummary(x.Key, x.Value.Started, x.Value.Ended, x.Value.Active, x.Value.Peak)).ToArray();
            var cache = new CacheSummary(_mappedFiles, _mappedBytes, _peakMappedBytes, _mapsCreated, _mapsExpanded, _mapsReleased);
            _reads.Clear();
            _events.Clear();
            _peakMappedBytes = _mappedBytes;
            _mapsCreated = _mapsExpanded = _mapsReleased = 0;
            foreach (var counts in _work.Values)
            {
                counts.Started = counts.Ended = 0;
                counts.Peak = counts.Active;
            }
            return new(milestone, elapsedMilliseconds, reads, events, work, cache);
        }
    }

    public void Dispose() => Active.Value = _previous;

    private Task NextChange()
        => (_changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    private void SignalChanged()
    {
        _changed?.TrySetResult();
        _changed = null;
    }

    private sealed class WorkLease(BaselineIoDiagnostics owner, WorkCounts counts) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                counts.Active--;
                counts.Ended++;
                owner.SignalChanged();
            }
        }
    }

    private sealed class WorkCounts
    {
        internal int Started;
        internal int Ended;
        internal int Active;
        internal int Peak;
    }

    private sealed class ReadCounts
    {
        internal long Calls;
        internal long Bytes;
        internal readonly List<ByteRange> Ranges = new();

        internal void AddRange(long start, long end)
        {
            // Most reads are sequential. Scan backwards to merge the last range in that case.
            var after = Ranges.Count;
            while (after > 0 && Ranges[after - 1].Start > end)
                after--;
            var first = after;
            while (first > 0 && Ranges[first - 1].End >= start)
            {
                first--;
                start = Math.Min(start, Ranges[first].Start);
                end = Math.Max(end, Ranges[first].End);
            }
            Ranges.RemoveRange(first, after - first);
            Ranges.Insert(first, new(start, end));
        }
    }

    internal sealed record Interval(string Milestone, double ElapsedMilliseconds,
        ReadSummary[] Reads, EventSummary[] Events, WorkSummary[] Work, CacheSummary Cache);
    internal sealed record CacheSummary(int MappedFiles, long MappedBytes, long PeakMappedBytes, int Created, int Expanded, int Released);
    internal sealed record ReadSummary(string Operation, int Source, long Calls, long Bytes, long DistinctBytes, ByteRange[] Ranges)
    {
        public long RepeatBytes => Bytes - DistinctBytes;
    }
    internal sealed record EventSummary(string Operation, int Source, long Count);
    internal sealed record WorkSummary(string Operation, int Started, int Ended, int Active, int Peak);
    internal readonly record struct ByteRange(long Start, long End);
}
