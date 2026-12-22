namespace LogReader.Infrastructure.Services;

using LogReader.Core.Models;

public sealed partial class IndexedLogSessionCache
{
    private const int MaximumCheckpointBytes = 64 * 1024;

    internal sealed record SparseSessionState(ByteLogFile File, SparseExactCount Count);

    internal async Task<SparseExactLineResult> ReadSparseExactAsync(IndexedLogSession session, SparseExactLineRequest request,
        int maximumPerLine, int maximumTotal, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.StartLine);
        ArgumentOutOfRangeException.ThrowIfNegative(request.Skip);
        ArgumentOutOfRangeException.ThrowIfNegative(request.Count);
        ObjectDisposedException.ThrowIf(_disposed, this);
        await session.OperationGate.WaitAsync(ct).ConfigureAwait(false);
        ByteLogFile? pending = null;
        try
        {
            var diagnostics = BaselineIoDiagnostics.Current;
            var path = session.Key.FilePath;
            var previous = session.Sparse;
            var reset = true;
            if (previous?.File.Snapshot.Generation.IsKnown == true)
            {
                (pending, reset) = await previous.File.RefreshAsync(session.Key.Encoding,
                    checked(previous.File.Snapshot.Revision + 1), FileChangeHint.None, ct, sequential: true).ConfigureAwait(false);
                if (pending == null)
                {
                    diagnostics?.Record("sparseCountReuse", path);
                    return await SparseExactLineReader.ReadAsync(previous.File, previous.Count, request, coldRows: null,
                        maximumPerLine, maximumTotal, ct).ConfigureAwait(false);
                }
                reset |= pending.Snapshot.PreambleLength != previous.File.Snapshot.PreambleLength;
            }
            else
                pending = await ByteLogFile.OpenAsync(path, session.Key.Encoding, revision: 1, ct, sequential: true, exactPhysicalLines: true)
                    .ConfigureAwait(false);

            SparseExactCount count;
            List<(long Number, ByteLineBounds Bounds)> requested;
            var current = pending;
            using var work = diagnostics?.StartWork("sparseExactCount");
            await _indexMutationGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var budget = GetSparseCheckpointBudget(session);
                diagnostics?.Record(reset ? "sparseCountCold" : "sparseCountAppend", path);
                (count, requested) = await SparseExactLineReader.CountAsync(current.MeasureReadsAs("sparseCountRead"),
                    request, budget, reset ? null : previous?.Count, ct)
                    .ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (current.Snapshot.Generation.IsKnown)
                {
                    session.Sparse = new(current, count);
                    pending = null;
                }
                else
                    session.Sparse = null;
            }
            finally
            {
                _indexMutationGate.Release();
            }
            if (previous != null)
                await previous.File.DisposeAsync().ConfigureAwait(false);
            diagnostics?.Record("sparseCountCompleted", path);
            return await SparseExactLineReader.ReadAsync(current, count, request, requested, maximumPerLine, maximumTotal, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (pending != null)
                    await pending.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                session.OperationGate.Release();
                Touch(session);
            }
        }
    }

    private int GetSparseCheckpointBudget(IndexedLogSession session)
    {
        lock (_gate)
        {
            var other = _entries.Values.Where(entry => !ReferenceEquals(entry.Session, session))
                .Sum(entry => entry.Session.ChargedOffsetUnits);
            var available = _options.MaximumMappedLineOffsets - other - session.LineCount;
            if (available < 2)
                throw new IndexedLogSessionCapacityExceededException("The shared exact-read checkpoint budget is exhausted.");
            return checked((int)Math.Min(MaximumCheckpointBytes, (long)available * sizeof(long)));
        }
    }
}
