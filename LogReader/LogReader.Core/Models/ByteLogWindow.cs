namespace LogReader.Core.Models;

internal enum ByteWindowDirection { Forward, Backward, End }

internal readonly record struct ByteWindowRequest(ByteWindowDirection Direction, long Offset, int RowCount);

internal sealed record ByteWindowRow(ByteLineBounds Bounds, string Text, long? PhysicalLineNumber);

internal sealed record ByteWindowFragment(long Start, long End, string Text, bool ContinuesBefore, bool ContinuesAfter,
    long PreviousOffset, long NextOffset);

internal sealed record ByteLogWindow(ByteLogSnapshot Snapshot, IReadOnlyList<ByteWindowRow> Rows,
    ByteWindowFragment? Fragment, long ManagedBytesRead);
