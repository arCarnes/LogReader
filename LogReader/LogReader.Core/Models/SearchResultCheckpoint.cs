namespace LogReader.Core.Models;

/// <summary>One decision shared by all files in a desktop search.</summary>
internal sealed class SearchResultCheckpoint(Func<long, Task> confirmAsync)
{
    internal const int Threshold = 100_000;
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);
    private long _total;
    private Lazy<Task>? _decision;

    internal bool HasDecision => Volatile.Read(ref _decision) != null;

    internal Task ReportAsync(string path, int hits)
    {
        Lazy<Task> decision;
        lock (_gate)
        {
            if (_decision == null)
            {
                // Reports replace the previous count, including a reset on generation retry.
                _total += hits - _counts.GetValueOrDefault(path);
                _counts[path] = hits;
                if (_total <= Threshold)
                    return Task.CompletedTask;

                _decision = new Lazy<Task>(() => confirmAsync(_total));
            }
            decision = _decision;
        }

        // Never dispatch to the UI under the accounting lock.
        return decision.Value;
    }
}
