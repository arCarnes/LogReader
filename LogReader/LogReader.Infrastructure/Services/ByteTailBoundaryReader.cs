namespace LogReader.Infrastructure.Services;

using System.Buffers.Binary;
using LogReader.Core.Models;

internal readonly record struct ByteTailStart(long Offset, bool ReplaysPreviousRow);

internal static class ByteTailBoundaryReader
{
    /// <summary>Finds where a consumer resumes after its prior evaluated extent has grown.</summary>
    internal static async Task<ByteTailStart> FindAsync(IByteLogSource source, long committedEnd,
        ByteLineBounds? previousLastRow, CancellationToken ct)
    {
        var snapshot = source.Snapshot;
        var width = ByteNewlineScanner.CodeUnitWidth(snapshot.Encoding);
        if (committedEnd < snapshot.PreambleLength || committedEnd > snapshot.DecodableEnd ||
            (committedEnd - snapshot.PreambleLength) % width != 0)
            throw new ArgumentOutOfRangeException(nameof(committedEnd));
        if (committedEnd == snapshot.PreambleLength || committedEnd == snapshot.DecodableEnd)
            return new(committedEnd, false);

        if (previousLastRow is { IsTerminated: false } unfinished && unfinished.NextStart == committedEnd)
            return new(unfinished.Start, true);

        var boundary = new byte[2 * width];
        await ByteLogFile.ReadFullyAsync(source.ReadAsync, boundary, checked(committedEnd - width), ct).ConfigureAwait(false);
        var before = ReadUnit(boundary, snapshot.Encoding);
        if (before == '\n')
            return new(committedEnd, false);
        if (before == '\r')
        {
            var after = ReadUnit(boundary.AsSpan(width), snapshot.Encoding);
            return new(after == '\n' ? checked(committedEnd + width) : committedEnd, false);
        }

        var start = await ByteWindowReader.ResolveRowStartAsync(source, checked(committedEnd - width), ct).ConfigureAwait(false);
        return new(start, true);
    }

    private static char ReadUnit(ReadOnlySpan<byte> unit, FileEncoding encoding) => encoding switch
    {
        FileEncoding.Utf16 => (char)BinaryPrimitives.ReadUInt16LittleEndian(unit),
        FileEncoding.Utf16Be => (char)BinaryPrimitives.ReadUInt16BigEndian(unit),
        _ => (char)unit[0]
    };
}
