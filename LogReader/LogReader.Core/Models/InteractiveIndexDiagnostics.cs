namespace LogReader.Core.Models;

using System.Diagnostics;

internal enum InteractiveIndexOperation
{
    AdmissionWait,
    Open,
    ResumeValidation,
    Read,
    NewlineScan,
    OffsetWriteAndMap,
    Close,
    ScanTurn
}

/// <summary>Opt-in aggregate timings for a single interactive indexing benchmark scope.</summary>
internal sealed class InteractiveIndexDiagnostics : IDisposable
{
    private static readonly AsyncLocal<InteractiveIndexDiagnostics?> Active = new();
    private readonly InteractiveIndexDiagnostics? _previous = Active.Value;
    private readonly long[] _calls = new long[Enum.GetValues<InteractiveIndexOperation>().Length];
    private readonly long[] _ticks = new long[Enum.GetValues<InteractiveIndexOperation>().Length];
    private int _activeScanHandles;
    private int _peakScanHandles;
    private long _sourceBytes;

    internal InteractiveIndexDiagnostics() => Active.Value = this;

    internal static InteractiveIndexDiagnostics? Current => Active.Value;
    internal int ActiveScanHandles => Volatile.Read(ref _activeScanHandles);
    internal long GetCallCount(InteractiveIndexOperation operation) => Interlocked.Read(ref _calls[(int)operation]);

    internal void Record(InteractiveIndexOperation operation, long started, int bytes = 0)
    {
        Interlocked.Increment(ref _calls[(int)operation]);
        Interlocked.Add(ref _ticks[(int)operation], Stopwatch.GetTimestamp() - started);
        if (bytes != 0)
            Interlocked.Add(ref _sourceBytes, bytes);
        if (operation == InteractiveIndexOperation.Open)
        {
            var active = Interlocked.Increment(ref _activeScanHandles);
            var peak = Volatile.Read(ref _peakScanHandles);
            while (active > peak)
            {
                var observed = Interlocked.CompareExchange(ref _peakScanHandles, active, peak);
                if (observed == peak)
                    break;
                peak = observed;
            }
        }
        else if (operation == InteractiveIndexOperation.Close)
            Interlocked.Decrement(ref _activeScanHandles);
    }

    internal object Snapshot() => new
    {
        activeScanHandles = ActiveScanHandles,
        peakScanHandles = Volatile.Read(ref _peakScanHandles),
        sourceBytes = Interlocked.Read(ref _sourceBytes),
        operations = Enum.GetValues<InteractiveIndexOperation>().Select(operation => new
        {
            operation = operation.ToString(),
            calls = GetCallCount(operation),
            elapsedMilliseconds = Stopwatch.GetElapsedTime(0, Interlocked.Read(ref _ticks[(int)operation])).TotalMilliseconds
        }).ToArray()
    };

    public void Dispose() => Active.Value = _previous;
}
