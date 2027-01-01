namespace LogReader.Infrastructure.Services;

using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using LogReader.Core;
using LogReader.Core.Models;

internal interface IByteLogSource
{
    ByteLogSnapshot Snapshot { get; }
    ValueTask<int> ReadAsync(Memory<byte> bytes, long offset, CancellationToken ct);
    ValueTask ValidateAsync(CancellationToken ct);
}

/// <summary>Owns the read-only handle and continuity evidence for one captured extent.</summary>
internal sealed class ByteLogFile : IByteLogSource, IDisposable, IAsyncDisposable
{
    private const int EncodingSampleBytes = 4096;
    private const int EvidenceBytes = 64;
    private const FileShare Sharing = FileShare.ReadWrite | FileShare.Delete;
    private readonly FileStream _handle;
    private readonly string _path;
    private readonly byte[] _prefix;
    private readonly byte[] _suffix;
    private readonly bool _exactPhysicalLines;
    private readonly DateTime _capturedWriteTime;

    private ByteLogFile(string path, FileStream handle, ByteLogSnapshot snapshot, byte[] prefix, byte[] suffix,
        bool exactPhysicalLines, DateTime capturedWriteTime)
        => (_path, _handle, Snapshot, _prefix, _suffix, _exactPhysicalLines, _capturedWriteTime) =
            (path, handle, snapshot, prefix, suffix, exactPhysicalLines, capturedWriteTime);

    public ByteLogSnapshot Snapshot { get; }

    internal static async Task<ByteLogFile> OpenAsync(string path, FileEncoding requestedEncoding, long revision, CancellationToken ct,
        bool sequential = false, bool exactPhysicalLines = false)
    {
        ct.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(path);
        var handle = OpenHandle(fullPath, sequential);
        try
        {
            return await CaptureAsync(fullPath, handle, ReadMetadata(handle), requestedEncoding, revision, exactPhysicalLines, ct)
                .ConfigureAwait(false);
        }
        catch
        {
            await handle.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<(ByteLogFile? File, bool IsGenerationReset)> RefreshAsync(FileEncoding requestedEncoding,
        long revision, FileChangeHint hint, CancellationToken ct, bool sequential = false, bool reopen = false)
    {
        ct.ThrowIfCancellationRequested();
        FileStream? pending = OpenHandle(_path, sequential);
        try
        {
            var current = ReadMetadata(pending);
            var knownIdentity = Snapshot.Generation.IsKnown && current.GenerationToken.IsKnown;
            var reset = hint != FileChangeHint.None || current.Length < Snapshot.RawLength ||
                knownIdentity && current.GenerationToken != Snapshot.Generation;

            if (!reset)
            {
                reset = !await MatchesEvidenceAsync(pending, ct).ConfigureAwait(false);
                if (!reset && !reopen && current.Length == Snapshot.RawLength)
                    return (null, false);
                // Reopening an identity-unknown path cannot prove continuity with the original handle.
                reset |= !knownIdentity;
            }

            var encoding = reset || Snapshot.RawLength == 0 ? requestedEncoding : Snapshot.Encoding;
            var file = await CaptureAsync(_path, pending, current, encoding, revision, _exactPhysicalLines, ct)
                .ConfigureAwait(false);
            pending = null;
            return (file, reset);
        }
        finally
        {
            if (pending != null)
                await pending.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<ByteLogFile> CaptureAsync(string fullPath, FileStream handle, FileHandleSnapshot metadata,
        FileEncoding requestedEncoding, long revision, bool exactPhysicalLines, CancellationToken ct)
    {
        byte[]? prefix = null;
        byte[]? suffix = null;
        byte[]? head = null;
        try
        {
            var automatic = requestedEncoding == FileEncoding.Auto;
            var headLength = (int)Math.Min(metadata.Length, automatic ? EncodingSampleBytes : EvidenceBytes);
            head = ArrayPool<byte>.Shared.Rent(headLength);
            await ReadFullyAsync(ReadAsync, head.AsMemory(0, headLength), 0, ct).ConfigureAwait(false);
            var encoding = automatic
                ? EncodingHelper.ResolveAutoEncodingDecision(head.AsSpan(0, headLength), headLength == metadata.Length, FileEncoding.Utf8).ResolvedEncoding
                : requestedEncoding;
            var expectedPreamble = GetPreamble(encoding);
            var preamble = head.AsSpan(0, headLength).StartsWith(expectedPreamble) ? expectedPreamble.Length : 0;
            prefix = head.AsSpan(0, Math.Min(headLength, EvidenceBytes)).ToArray();
            var suffixStart = Math.Max(0, metadata.Length - EvidenceBytes);
            suffix = new byte[checked((int)(metadata.Length - suffixStart))];
            var overlap = checked((int)Math.Max(0, headLength - suffixStart));
            if (overlap > 0)
                head.AsSpan(checked((int)suffixStart), overlap).CopyTo(suffix);
            await ReadFullyAsync(ReadAsync, suffix.AsMemory(overlap), checked(suffixStart + overlap), ct).ConfigureAwait(false);
            var decodableEnd = exactPhysicalLines
                ? GetPhysicalEnd(encoding, metadata.Length, head.AsSpan(0, headLength))
                : GetDecodableEnd(encoding, preamble, metadata.Length, suffix);
            var snapshot = new ByteLogSnapshot(metadata.GenerationToken, revision, encoding, preamble, metadata.Length, decodableEnd);
            var file = new ByteLogFile(fullPath, handle, snapshot, prefix, suffix, exactPhysicalLines, metadata.LastWriteTimeUtc);
            await file.ValidateAsync(ct).ConfigureAwait(false);
            return file;
        }
        catch
        {
            if (prefix != null) Array.Clear(prefix);
            if (suffix != null) Array.Clear(suffix);
            throw;
        }
        finally
        {
            if (head != null) ArrayPool<byte>.Shared.Return(head, clearArray: true);
        }

        ValueTask<int> ReadAsync(Memory<byte> bytes, long offset, CancellationToken token)
            => ReadMeasuredAsync(handle, fullPath, "byteCapture", bytes, offset, token);
    }

    public ValueTask<int> ReadAsync(Memory<byte> bytes, long offset, CancellationToken ct)
        => ReadPayloadAsync("bytePayload", bytes, offset, ct);

    internal IByteLogSource MeasureReadsAs(string operation)
        => BaselineIoDiagnostics.Current == null ? this : new MeasuredSource(this, operation);

    private ValueTask<int> ReadPayloadAsync(string operation, Memory<byte> bytes, long offset, CancellationToken ct)
    {
        if (offset < 0 || offset > Snapshot.RawLength || bytes.Length > Snapshot.RawLength - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), "The read must stay within the captured extent.");
        return ReadMeasuredAsync(_handle, _path, operation, bytes, offset, ct);
    }

    private sealed class MeasuredSource(ByteLogFile file, string operation) : IByteLogSource
    {
        public ByteLogSnapshot Snapshot => file.Snapshot;
        public ValueTask<int> ReadAsync(Memory<byte> bytes, long offset, CancellationToken ct)
            => file.ReadPayloadAsync(operation, bytes, offset, ct);
        public ValueTask ValidateAsync(CancellationToken ct) => file.ValidateAsync(ct);
    }

    internal bool HasUnverifiedChanges()
    {
        var current = ReadMetadata(_handle);
        ValidateMetadata(current);
        return !Snapshot.Generation.IsKnown || current.Length != Snapshot.RawLength ||
            current.LastWriteTimeUtc != _capturedWriteTime;
    }

    public async ValueTask ValidateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateMetadata(ReadMetadata(_handle));

        // Stable-log reads assume append-only writes outside these bounded samples. Timestamp drift is common on SMB.
        if (!await MatchesEvidenceAsync(_handle, ct).ConfigureAwait(false))
            throw new IOException("The log contents changed inside the captured extent.");

        // Identity-unknown views remain on this original handle. They cannot authorize reopening saved positions.
        if (Snapshot.Generation.IsKnown)
        {
            using var currentPath = OpenHandle(_path);
            ValidateMetadata(ReadMetadata(currentPath));
        }
    }

    private async ValueTask<bool> MatchesEvidenceAsync(FileStream handle, CancellationToken ct)
    {
        var evidence = ArrayPool<byte>.Shared.Rent(EvidenceBytes);
        try
        {
            if (!await CompareAsync(_prefix, 0).ConfigureAwait(false))
                return false;
            return Snapshot.RawLength == _prefix.Length ||
                await CompareAsync(_suffix, checked(Snapshot.RawLength - _suffix.Length)).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(evidence, clearArray: true);
        }

        async ValueTask<bool> CompareAsync(byte[] expected, long offset)
        {
            await ReadFullyAsync((bytes, position, token) => ReadMeasuredAsync(handle, _path, "byteContinuity", bytes, position, token),
                evidence.AsMemory(0, expected.Length), offset, ct).ConfigureAwait(false);
            return evidence.AsSpan(0, expected.Length).SequenceEqual(expected);
        }
    }

    private static ValueTask<int> ReadMeasuredAsync(FileStream handle, string path, string operation, Memory<byte> bytes,
        long offset, CancellationToken ct)
    {
        var diagnostics = BaselineIoDiagnostics.Current;
        var read = RandomAccess.ReadAsync(handle.SafeFileHandle, bytes, offset, ct);
        return diagnostics == null ? read : RecordAsync(read, diagnostics);

        async ValueTask<int> RecordAsync(ValueTask<int> pending, BaselineIoDiagnostics measurement)
        {
            int count;
            try
            {
                if (operation == "bytePayload" && measurement.OnBytePayloadReadIssued is { } observe)
                    await observe().ConfigureAwait(false);
            }
            finally
            {
                // Keep the caller's buffer alive until the issued OS read has settled.
                count = await pending.ConfigureAwait(false);
                measurement.Read(operation, path, offset, count);
            }
            return count;
        }
    }

    public ValueTask DisposeAsync()
    {
        Array.Clear(_prefix);
        Array.Clear(_suffix);
        return _handle.DisposeAsync();
    }

    public void Dispose()
    {
        Array.Clear(_prefix);
        Array.Clear(_suffix);
        _handle.Dispose();
    }

    internal static async ValueTask ReadFullyAsync(Func<Memory<byte>, long, CancellationToken, ValueTask<int>> read,
        Memory<byte> bytes, long offset, CancellationToken ct)
    {
        while (!bytes.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            var count = await read(bytes, offset, ct).ConfigureAwait(false);
            if (count <= 0 || count > bytes.Length)
                throw new IOException("The log ended before the captured range could be read.");
            offset = checked(offset + count);
            bytes = bytes[count..];
        }
    }

    private void ValidateMetadata(FileHandleSnapshot current)
    {
        if (current.Length < Snapshot.RawLength || Snapshot.Generation.IsKnown && current.GenerationToken != Snapshot.Generation)
            throw new IOException("The log generation changed after its extent was captured.");
    }

    private static FileHandleSnapshot ReadMetadata(FileStream handle)
        => FileGenerationTokenProvider.TryCaptureSnapshot(handle) ?? new(FileGenerationToken.Unknown, handle.Length, default);

    private static FileStream OpenHandle(string path, bool sequential = false)
        => new(path, FileMode.Open, FileAccess.Read, Sharing, bufferSize: 1,
            options: FileOptions.Asynchronous | (sequential ? FileOptions.SequentialScan : FileOptions.RandomAccess));

    private static ReadOnlySpan<byte> GetPreamble(FileEncoding encoding) => encoding switch
    {
        FileEncoding.Utf8 or FileEncoding.Utf8Bom => [0xEF, 0xBB, 0xBF],
        FileEncoding.Utf16 => [0xFF, 0xFE],
        FileEncoding.Utf16Be => [0xFE, 0xFF],
        _ => []
    };

    private static long GetPhysicalEnd(FileEncoding encoding, long length, ReadOnlySpan<byte> prefix)
    {
        // Exact reads preserve the indexed API's replacement fallback for incomplete EOF characters.
        var preamble = GetPreamble(encoding);
        if (length < preamble.Length && preamble.StartsWith(prefix))
            return 0;
        return ByteNewlineScanner.CodeUnitWidth(encoding) == 2 ? length & ~1L : length;
    }

    private static long GetDecodableEnd(FileEncoding encoding, int preamble, long length, ReadOnlySpan<byte> suffix)
    {
        if (encoding is FileEncoding.Utf16 or FileEncoding.Utf16Be)
        {
            var aligned = length & ~1L;
            if (aligned <= preamble)
                return aligned;

            var finalUnit = suffix.Slice(suffix.Length - 2 - (int)(length - aligned), 2);
            var codeUnit = encoding == FileEncoding.Utf16
                ? BinaryPrimitives.ReadUInt16LittleEndian(finalUnit)
                : BinaryPrimitives.ReadUInt16BigEndian(finalUnit);
            return char.IsHighSurrogate((char)codeUnit) ? aligned - 2 : aligned;
        }

        if (encoding is not (FileEncoding.Utf8 or FileEncoding.Utf8Bom) || length <= preamble)
            return length;

        var tail = suffix[^((int)Math.Min(4, length - preamble))..];
        var leading = tail.Length - 1;
        while (leading > 0 && (tail[leading] & 0xC0) == 0x80)
            leading--;
        var finalSequence = tail[leading..];
        return Rune.DecodeFromUtf8(finalSequence, out _, out _) == OperationStatus.NeedMoreData
            ? length - finalSequence.Length
            : length;
    }
}
