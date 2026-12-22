namespace LogReader.Infrastructure.Services;

using LogReader.Core.Models;

internal sealed class SnapshotReadStream : Stream
{
    private readonly Stream _inner;
    private readonly long _length;
    private readonly BaselineIoDiagnostics? _diagnostics = BaselineIoDiagnostics.Current;
    private readonly string _source;
    private readonly string _operation;

    public SnapshotReadStream(FileStream inner, long length, string operation)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (!inner.CanRead)
            throw new ArgumentException("The stream must be readable.", nameof(inner));
        if (!inner.CanSeek)
            throw new ArgumentException("The stream must be seekable.", nameof(inner));
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));

        _inner = inner;
        _length = length;
        _source = inner.Name;
        _operation = operation;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;

    public override long Position
    {
        get => _inner.Position;
        set
        {
            if (value < 0 || value > _length)
                throw new ArgumentOutOfRangeException(nameof(value));

            _inner.Position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var position = _diagnostics == null ? 0 : Position;
        var read = _inner.Read(buffer, offset, LimitReadCount(count));
        _diagnostics?.Read(_operation, _source, position, read);
        return read;
    }

    public override int Read(Span<byte> buffer)
    {
        var position = _diagnostics == null ? 0 : Position;
        var read = _inner.Read(buffer[..LimitReadCount(buffer.Length)]);
        _diagnostics?.Read(_operation, _source, position, read);
        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
        => _diagnostics == null
            ? _inner.ReadAsync(buffer, offset, LimitReadCount(count), cancellationToken)
            : ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
        => _diagnostics == null
            ? _inner.ReadAsync(buffer[..LimitReadCount(buffer.Length)], cancellationToken)
            : ReadObservedAsync(buffer, cancellationToken);

    public override int ReadByte()
    {
        var position = Position;
        if (position >= _length)
            return -1;
        var value = _inner.ReadByte();
        _diagnostics?.Read(_operation, _source, position, value < 0 ? 0 : 1);
        return value;
    }

    private async ValueTask<int> ReadObservedAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var offset = Position;
        var read = await _inner.ReadAsync(buffer[..LimitReadCount(buffer.Length)], ct).ConfigureAwait(false);
        _diagnostics!.Read(_operation, _source, offset, read);
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(_length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        Position = target;
        return target;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value)
        => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
        => throw new NotSupportedException();

    private int LimitReadCount(int requestedCount)
    {
        if (requestedCount < 0)
            throw new ArgumentOutOfRangeException(nameof(requestedCount));

        var remaining = _length - Position;
        return remaining <= 0
            ? 0
            : (int)Math.Min(requestedCount, remaining);
    }
}
