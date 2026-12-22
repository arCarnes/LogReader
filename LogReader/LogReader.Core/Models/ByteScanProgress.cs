namespace LogReader.Core.Models;

internal readonly record struct ByteScanProgress(long BytesFetched, long BytesEvaluated, long LastCommittedPosition,
    long RowsEvaluated, bool ReachedEnd);

internal sealed record ByteScanResult(ByteScanProgress Progress, SparseLineCheckpoints? Checkpoints);
