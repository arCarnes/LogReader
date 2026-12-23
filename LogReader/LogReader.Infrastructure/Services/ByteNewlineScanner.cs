namespace LogReader.Infrastructure.Services;

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using LogReader.Core.Models;

/// <summary>Streams delimiter positions without decoding line contents or retaining source bytes.</summary>
internal static class ByteNewlineScanner
{
    internal interface ISink
    {
        void Add(long contentEnd, long nextStart);
    }

    internal readonly record struct State(
        byte PendingByte, bool HasPendingByte, bool HasPendingCarriageReturn, long PendingCarriageReturnOffset)
    {
        public static State CreatePendingCarriageReturn(long pendingCarriageReturnOffset)
            => new(default, false, true, pendingCarriageReturnOffset);
    }

    internal static int CodeUnitWidth(FileEncoding encoding)
        => encoding is FileEncoding.Utf16 or FileEncoding.Utf16Be ? sizeof(ushort) : sizeof(byte);

    internal static char ReadCodeUnit(ReadOnlySpan<byte> unit, FileEncoding encoding) => encoding switch
    {
        FileEncoding.Utf16 => (char)BinaryPrimitives.ReadUInt16LittleEndian(unit),
        FileEncoding.Utf16Be => (char)BinaryPrimitives.ReadUInt16BigEndian(unit),
        _ => (char)unit[0]
    };

    internal static int FindDelimiter(ReadOnlySpan<byte> bytes, FileEncoding encoding, bool last)
    {
        if (CodeUnitWidth(encoding) == sizeof(byte))
            return last ? bytes.LastIndexOfAny((byte)'\r', (byte)'\n') : bytes.IndexOfAny((byte)'\r', (byte)'\n');

        var units = MemoryMarshal.Cast<byte, ushort>(bytes);
        var swap = (encoding == FileEncoding.Utf16) != BitConverter.IsLittleEndian;
        var cr = swap ? (ushort)0x0D00 : (ushort)'\r';
        var lf = swap ? (ushort)0x0A00 : (ushort)'\n';
        var index = last ? units.LastIndexOfAny(cr, lf) : units.IndexOfAny(cr, lf);
        return index < 0 ? -1 : checked(index * sizeof(ushort));
    }

    internal static void Scan<T>(ReadOnlySpan<byte> bytes, FileEncoding encoding, long basePosition,
        ref State state, ref T sink) where T : struct, ISink
    {
        if (bytes.IsEmpty)
            return;

        if (CodeUnitWidth(encoding) == sizeof(ushort))
        {
            ScanUtf16(bytes, basePosition, ref state, ref sink, littleEndian: encoding == FileEncoding.Utf16);
            return;
        }

        for (var i = 0; i < bytes.Length; i++)
        {
            var current = bytes[i];
            // Resolve a pending CR against the next byte before skipping ordinary content.
            if (!state.HasPendingCarriageReturn && current != (byte)'\r' && current != (byte)'\n')
            {
                var next = bytes[(i + 1)..].IndexOfAny((byte)'\r', (byte)'\n');
                if (next < 0)
                    break;
                i += next + 1;
                current = bytes[i];
            }

            AcceptCodeUnit((char)current, checked(basePosition + i + 1L), sizeof(byte), ref state, ref sink);
        }
    }

    internal static void Finish<T>(FileEncoding encoding, ref State state, ref T sink) where T : struct, ISink
    {
        if (!state.HasPendingCarriageReturn)
            return;

        var end = state.PendingCarriageReturnOffset;
        sink.Add(checked(end - CodeUnitWidth(encoding)), end);
        state = state with { HasPendingCarriageReturn = false };
    }

    private static void ScanUtf16<T>(ReadOnlySpan<byte> bytes, long basePosition, ref State state, ref T sink,
        bool littleEndian) where T : struct, ISink
    {
        var start = 0;
        if (state.HasPendingByte)
        {
            var first = littleEndian
                ? (char)(state.PendingByte | (bytes[0] << 8))
                : (char)((state.PendingByte << 8) | bytes[0]);
            AcceptCodeUnit(first, checked(basePosition + 1), sizeof(ushort), ref state, ref sink);
            state = state with { HasPendingByte = false };
            start = 1;
        }

        // Cast only at code-unit boundaries. Search the delimiters in the buffer's byte order.
        var units = MemoryMarshal.Cast<byte, ushort>(bytes[start..]);
        var swap = littleEndian != BitConverter.IsLittleEndian;
        var cr = swap ? (ushort)0x0D00 : (ushort)'\r';
        var lf = swap ? (ushort)0x0A00 : (ushort)'\n';
        for (var i = 0; i < units.Length; i++)
        {
            var unit = units[i];
            if (!state.HasPendingCarriageReturn && unit != cr && unit != lf)
            {
                var next = units[(i + 1)..].IndexOfAny(cr, lf);
                if (next < 0)
                    break;
                i += next + 1;
                unit = units[i];
            }

            var value = (char)(swap ? BinaryPrimitives.ReverseEndianness(unit) : unit);
            AcceptCodeUnit(value, checked(basePosition + start + (i + 1L) * sizeof(ushort)), sizeof(ushort), ref state, ref sink);
        }

        if ((bytes.Length - start) % sizeof(ushort) != 0)
            state = state with { PendingByte = bytes[^1], HasPendingByte = true };
    }

    private static void AcceptCodeUnit<T>(char codeUnit, long end, int width, ref State state, ref T sink)
        where T : struct, ISink
    {
        if (state.HasPendingCarriageReturn)
        {
            var afterCr = state.PendingCarriageReturnOffset;
            state = state with { HasPendingCarriageReturn = false };
            sink.Add(checked(afterCr - width), codeUnit == '\n' ? end : afterCr);
            if (codeUnit == '\n')
                return;
        }

        if (codeUnit == '\r')
            state = state with { HasPendingCarriageReturn = true, PendingCarriageReturnOffset = end };
        else if (codeUnit == '\n')
            sink.Add(checked(end - width), end);
    }
}
