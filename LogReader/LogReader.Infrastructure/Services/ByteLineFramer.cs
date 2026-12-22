namespace LogReader.Infrastructure.Services;

using LogReader.Core.Models;

/// <summary>Frames consecutive blocks from a verified row start within one captured extent.</summary>
internal sealed class ByteLineFramer
{
    private readonly FileEncoding _encoding;
    private ByteNewlineScanner.State _delimiters;
    private long _rowStart;
    private bool _finished;

    internal ByteLineFramer(FileEncoding encoding, long start)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        _encoding = encoding;
        _rowStart = NextReadPosition = start;
    }

    internal long NextReadPosition { get; private set; }

    internal void Scan(ReadOnlySpan<byte> bytes, Action<ByteLineBounds> emit)
    {
        if (_finished)
            throw new InvalidOperationException("The captured extent has already been framed.");

        var end = checked(NextReadPosition + bytes.Length);
        var sink = new RowSink(_rowStart, emit);
        ByteNewlineScanner.Scan(bytes, _encoding, NextReadPosition, ref _delimiters, ref sink);
        _rowStart = sink.RowStart;
        NextReadPosition = end;
    }

    internal void Finish(Action<ByteLineBounds> emit)
    {
        if (_finished)
            throw new InvalidOperationException("The captured extent has already been framed.");
        _finished = true;

        var sink = new RowSink(_rowStart, emit);
        ByteNewlineScanner.Finish(_encoding, ref _delimiters, ref sink);
        var end = _delimiters.HasPendingByte ? checked(NextReadPosition - 1) : NextReadPosition;
        if (sink.RowStart < end)
            sink.Add(end, end);
    }

    private struct RowSink(long start, Action<ByteLineBounds> emit) : ByteNewlineScanner.ISink
    {
        public long RowStart { get; private set; } = start;

        public void Add(long contentEnd, long nextStart)
        {
            emit(new(RowStart, contentEnd, nextStart));
            RowStart = nextStart;
        }
    }
}
