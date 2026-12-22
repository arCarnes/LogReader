namespace LogReader.Infrastructure.Services;

using System.Buffers;
using System.Diagnostics;
using System.Text;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;

public partial class ChunkedLogReaderService
{
    async Task<IInteractiveIndexBuild> IInteractiveLogReaderService.CreateIndexBuildAsync(
        string filePath, FileEncoding encoding, CancellationToken ct)
    {
        var build = new InteractiveIndexBuild(this, filePath, encoding);
        try
        {
            await build.StartAsync(ct).ConfigureAwait(false);
            return build;
        }
        catch
        {
            await build.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class InteractiveIndexBuild : IInteractiveIndexBuild
    {
        private const int LargeReadBufferSize = 1024 * 1024;
        private readonly ChunkedLogReaderService _owner;
        private readonly string _path;
        private readonly FileEncoding _encoding;
        private readonly InteractiveIndexDiagnostics? _diagnostics = InteractiveIndexDiagnostics.Current;
        private readonly BaselineIoDiagnostics? _baseline = BaselineIoDiagnostics.Current;
        private readonly IDisposable? _buildWork;
        private readonly byte[] _buffer = new byte[BufferSize];
        private readonly byte[] _prefix = new byte[64];
        private readonly byte[] _boundary = new byte[64];
        private int _prefixCount;
        private int _boundaryCount;
        private long _boundaryOffset;
        private long _observedLength;
        private DateTime _observedWriteTime;
        private FileStream? _stream;
        private LineIndex? _index;
        private ByteNewlineScanner.State _newlineState;
        private long _extent;
        private long _position;
        private DateTime _initialWriteTime;
        private int _attempt;
        private bool _complete;
        private bool _disposed;

        public InteractiveIndexBuild(ChunkedLogReaderService owner, string path, FileEncoding encoding)
        {
            (_owner, _path, _encoding) = (owner, path, encoding);
            _buildWork = _baseline?.StartWork("interactiveIndexBuild");
        }

        public InteractiveIndexProgress Progress => new(_position, _extent, _attempt, _complete);
        public bool CanResume => _index?.GenerationToken.IsKnown == true;

        public async Task StartAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (++_attempt > GenerationStabilityAttemptCount)
                throw new IOException("The file changed repeatedly while its line index was being built.");
            _baseline?.Record("interactiveIndexAttempt", _path);
            await SuspendAsync().ConfigureAwait(false);
            _index?.Dispose();
            _index = null;
            _stream = OpenScanStream();
            var snapshot = _owner.TryCaptureSnapshot(_stream);
            _extent = GetSnapshotLength(snapshot?.Length ?? _stream.Length, _encoding);
            _initialWriteTime = snapshot?.LastWriteTimeUtc ?? _owner.GetLastWriteTimeUtcOrDefault(_stream);
            _observedLength = snapshot?.Length ?? _stream.Length;
            _observedWriteTime = _initialWriteTime;
            _prefixCount = (int)Math.Min(_prefix.Length, _observedLength);
            if (!await ReadEvidenceAsync(_stream, _prefix.AsMemory(0, _prefixCount), 0, ct).ConfigureAwait(false))
                throw new IOException("The file changed while its index checkpoint was being captured.");
            _boundaryCount = 0;
            var preamble = await ProbePreambleAsync(_stream, _extent, _encoding, ct).ConfigureAwait(false);
            if (preamble.IsPartial)
                _extent = 0;
            _position = preamble.ContentOffset;
            _stream.Position = _position;
            _newlineState = new ByteNewlineScanner.State();
            _index = new LineIndex
            {
                FilePath = _path,
                GenerationToken = snapshot?.GenerationToken ?? _owner.GetGenerationTokenOrUnknown(_stream),
                LineOffsets = new MappedLineOffsets(int.MaxValue, spillDuringBuild: true, diagnostics: _diagnostics)
            };
            _index.LineOffsets.Add(_position);
        }

        private async ValueTask ResumeAsync(CancellationToken ct)
        {
            // The initial admitted handle needs the same continuity check as a reopened
            // handle: the file may have changed after creation but before the first scan.
            var reopened = _stream ?? OpenScanStream();
            _stream = reopened; // Own it even if metadata inspection throws before validation.
            var snapshot = _owner.TryCaptureSnapshot(reopened);
            var token = snapshot?.GenerationToken ?? _owner.GetGenerationTokenOrUnknown(reopened);
            var writeTime = snapshot?.LastWriteTimeUtc ?? _owner.GetLastWriteTimeUtcOrDefault(reopened);
            var length = snapshot?.Length ?? reopened.Length;
            var compatible = false;
            try
            {
                // Append-only logs can report timestamp drift on UNC shares. Recheck the boundary
                // when metadata changes, accepting in-place edits outside the two samples.
                compatible = _index!.GenerationToken.IsKnown && token == _index.GenerationToken && length >= _extent &&
                    (_prefixCount > 0 || length == 0) &&
                    await MatchesEvidenceAsync(reopened, _prefix.AsMemory(0, _prefixCount), 0, ct).ConfigureAwait(false) &&
                    (_observedWriteTime != default && writeTime == _observedWriteTime && length == _observedLength ||
                        await MatchesEvidenceAsync(reopened, _boundary.AsMemory(0, _boundaryCount), _boundaryOffset, ct).ConfigureAwait(false));
            }
            catch
            {
                _stream = null;
                await CloseScanStreamAsync(reopened).ConfigureAwait(false);
                throw;
            }
            if (compatible)
            {
                _stream = reopened;
                _stream.Position = _position;
                _observedLength = length;
                _observedWriteTime = writeTime;
                return;
            }
            _stream = null;
            await CloseScanStreamAsync(reopened).ConfigureAwait(false);
            await StartAsync(ct).ConfigureAwait(false);
        }

        internal static async Task<bool> ReadEvidenceAsync(FileStream stream, Memory<byte> evidence, long offset, CancellationToken ct,
            Action<int>? observeRead = null)
        {
            var diagnostics = BaselineIoDiagnostics.Current;
            var copied = 0;
            while (copied < evidence.Length)
            {
                var read = await RandomAccess.ReadAsync(stream.SafeFileHandle, evidence[copied..], offset + copied, ct).ConfigureAwait(false);
                diagnostics?.Read(observeRead == null ? "indexContinuity" : "previewContinuity",
                    stream.Name, offset + copied, read);
                observeRead?.Invoke(read);
                if (read == 0) return false;
                copied += read;
            }
            return true;
        }

        internal static async Task<bool> MatchesEvidenceAsync(FileStream stream, ReadOnlyMemory<byte> expected, long offset, CancellationToken ct,
            Action<int>? observeRead = null)
        {
            if (expected.Length == 0) return true;
            var actual = new byte[expected.Length];
            return await ReadEvidenceAsync(stream, actual, offset, ct, observeRead).ConfigureAwait(false) && actual.AsSpan().SequenceEqual(expected.Span);
        }

        public ValueTask<bool> AdvanceAsync(int maximumBytes, Func<bool> shouldYield, CancellationToken ct)
            => AdvanceAsync(maximumBytes, shouldYield, null, ct);

        public async ValueTask<bool> AdvanceAsync(int maximumBytes, Func<bool> shouldYield, Func<bool>? canReadLargeBlocks,
            CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (maximumBytes is < 1 or > InteractiveLogLoadLimits.UncontendedScanQuantumBytes)
                throw new ArgumentOutOfRangeException(nameof(maximumBytes));
            if (_complete)
                return true;
            ct.ThrowIfCancellationRequested();
            if (shouldYield())
                return false;
            var turnStarted = _diagnostics != null ? Stopwatch.GetTimestamp() : 0;
            byte[]? rented = null;
            try
            {
                await ResumeAsync(ct).ConfigureAwait(false);
                _diagnostics?.Record(InteractiveIndexOperation.ResumeValidation, turnStarted);
                var scanned = 0;
                // Rent only if the turn can use a larger buffer. Recheck before each read so contention
                // can shrink the next block and cap the rest of the turn at the standard budget.
                var turnLimit = maximumBytes;
                if (Math.Min(_extent - _position, turnLimit) > BufferSize && canReadLargeBlocks?.Invoke() == true)
                    rented = ArrayPool<byte>.Shared.Rent(LargeReadBufferSize);
                var buffer = rented ?? _buffer;
                while (_position < _extent && scanned < turnLimit)
                {
                    ct.ThrowIfCancellationRequested();
                    if (shouldYield())
                        return false;
                    var useLargeBlock = rented != null && canReadLargeBlocks?.Invoke() == true;
                    if (!useLargeBlock && canReadLargeBlocks != null && turnLimit > InteractiveLogLoadLimits.ScanQuantumBytes)
                    {
                        turnLimit = InteractiveLogLoadLimits.ScanQuantumBytes;
                        if (scanned >= turnLimit)
                            break;
                    }

                    var readLimit = useLargeBlock ? LargeReadBufferSize : BufferSize;
                    var readStarted = _diagnostics != null ? Stopwatch.GetTimestamp() : 0;
                    var read = await ReadWithinSnapshotAsync(_stream!, buffer.AsMemory(0,
                        Math.Min(readLimit, turnLimit - scanned)), _extent, ct, "interactiveIndexScan").ConfigureAwait(false);
                    _diagnostics?.Record(InteractiveIndexOperation.Read, readStarted, read);
                    if (read == 0)
                    {
                        await StartAsync(ct).ConfigureAwait(false);
                        return false;
                    }
                    var scanStarted = _diagnostics != null ? Stopwatch.GetTimestamp() : 0;
                    ScanNewlines(buffer, read, _encoding, _position, _index!.LineOffsets, ref _newlineState);
                    _diagnostics?.Record(InteractiveIndexOperation.NewlineScan, scanStarted);
                    _position += read;
                    _boundaryCount = Math.Min(read, _boundary.Length);
                    buffer.AsSpan(read - _boundaryCount, _boundaryCount).CopyTo(_boundary);
                    _boundaryOffset = _position - _boundaryCount;
                    scanned += read;
                }
            }
            finally
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented, clearArray: true);
                _diagnostics?.Record(InteractiveIndexOperation.ScanTurn, turnStarted);
            }
            if (_position < _extent)
                return false;
            if (_stream!.Length < _extent || !_owner.IsCurrentPathGeneration(_path, _index!.GenerationToken))
            {
                await StartAsync(ct).ConfigureAwait(false);
                return false;
            }
            FlushPendingNewline(_index.LineOffsets, _encoding, ref _newlineState);
            TrimTrailingEmptyLine(_index.LineOffsets, _position);
            TrimEmptyFileLine(_index.LineOffsets, _position);
            _index.FileSize = _position;
            _index.LastWriteTimeUtc = ResolveStableSnapshotTimestamp(_initialWriteTime,
                _owner.GetLastWriteTimeUtcOrDefault(_stream));
            _index.LineOffsets.CompleteBuild();
            _complete = true;
            _baseline?.Record("interactiveIndexCompleted", _path);
            await SuspendAsync().ConfigureAwait(false);
            return true;
        }

        public async ValueTask SuspendAsync()
        {
            var stream = _stream;
            if (stream == null)
                return;
            _stream = null;
            await CloseScanStreamAsync(stream).ConfigureAwait(false);
        }

        private async ValueTask CloseScanStreamAsync(FileStream stream)
        {
            var closeStarted = _diagnostics != null ? Stopwatch.GetTimestamp() : 0;
            await stream.DisposeAsync().ConfigureAwait(false);
            _diagnostics?.Record(InteractiveIndexOperation.Close, closeStarted);
        }

        private FileStream OpenScanStream()
        {
            var started = _diagnostics != null ? Stopwatch.GetTimestamp() : 0;
            var stream = OpenReadStream(_path, FileOptions.Asynchronous | FileOptions.SequentialScan);
            _baseline?.Record("interactiveIndexOpen", _path);
            _diagnostics?.Record(InteractiveIndexOperation.Open, started);
            return stream;
        }

        public LineIndex TakeCompletedIndex()
        {
            if (!_complete || _index == null)
                throw new InvalidOperationException("The interactive index is not complete or was already taken.");
            var index = _index;
            _index = null;
            return index;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            using var work = _buildWork;
            try { await SuspendAsync().ConfigureAwait(false); }
            finally
            {
                _index?.Dispose();
                _index = null;
            }
        }
    }

    async Task<RecentLogPreview> IInteractiveLogReaderService.ReadRecentPreviewAsync(
        string filePath, FileEncoding encoding, CancellationToken ct)
    {
        using var work = BaselineIoDiagnostics.Current?.StartWork("preview");
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, LogReadShare, bufferSize: 1,
            options: FileOptions.Asynchronous | FileOptions.RandomAccess);
        var snapshot = TryCaptureSnapshot(stream);
        var token = snapshot?.GenerationToken ?? GetGenerationTokenOrUnknown(stream);
        var initialLength = snapshot?.Length ?? stream.Length;
        var extent = GetSnapshotLength(initialLength, encoding);
        var bytesRead = 0;
        void ObserveRead(int count)
        {
            bytesRead += count;
            _previewReadObserver?.Invoke(count);
        }
        RecentLogPreview Unavailable(string reason)
            => new(Array.Empty<RecentLogPreviewLine>(), token, extent, encoding, bytesRead, reason);
        if (!token.IsKnown)
            return Unavailable("Recent lines preview unavailable: the file identity could not be verified.");
        var prefix = new byte[(int)Math.Min(64, initialLength)];
        if (!await InteractiveIndexBuild.ReadEvidenceAsync(stream, prefix, 0, ct, ObserveRead).ConfigureAwait(false))
            return Unavailable("Recent lines preview unavailable: the file changed during capture.");

        async Task<bool> MatchesCurrentPreviewAsync(ReadOnlyMemory<byte> boundary = default, long boundaryOffset = 0)
        {
            ct.ThrowIfCancellationRequested();
            using var current = OpenReadStream(filePath, FileOptions.RandomAccess);
            var metadata = TryCaptureSnapshot(current);
            // A timestamp change alone is unreliable on UNC shares. Check the captured bytes.
            return (metadata?.GenerationToken ?? GetGenerationTokenOrUnknown(current)) == token &&
                   (metadata?.Length ?? current.Length) >= initialLength &&
                   await InteractiveIndexBuild.MatchesEvidenceAsync(current, prefix, 0, ct, ObserveRead).ConfigureAwait(false) &&
                   await InteractiveIndexBuild.MatchesEvidenceAsync(current, boundary, boundaryOffset, ct, ObserveRead).ConfigureAwait(false);
        }

        var preamble = await ProbePreambleAsync(stream, extent, encoding, ct, ObserveRead, "previewPreamble").ConfigureAwait(false);
        if (preamble.IsPartial || extent <= preamble.ContentOffset)
        {
            if (!await MatchesCurrentPreviewAsync().ConfigureAwait(false))
                return Unavailable("Recent lines preview unavailable: the file changed during capture.");
            return new(Array.Empty<RecentLogPreviewLine>(), token, extent, encoding, bytesRead);
        }
        var width = encoding is FileEncoding.Utf16 or FileEncoding.Utf16Be ? 2 : 1;
        var start = Math.Max(preamble.ContentOffset, extent - InteractiveLogLoadLimits.PreviewBytes);
        if (width == 2 && (start & 1) != 0)
            start++;
        var inspectStart = start > preamble.ContentOffset ? start - width : start;
        var length = checked((int)(extent - inspectStart));
        using var rented = MemoryPool<byte>.Shared.Rent(length);
        var buffer = rented.Memory[..length];
        stream.Position = inspectStart;
        var copied = 0;
        while (copied < buffer.Length)
        {
            var read = await ReadSourceAsync(stream, buffer[copied..], ct, "previewWindow").ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException("The file ended during preview capture.");
            ObserveRead(read);
            copied += read;
        }
        var boundaryCount = Math.Min(64, buffer.Length);
        var boundary = buffer[^boundaryCount..];
        var boundaryOffset = extent - boundaryCount;
        static int CodeUnit(ReadOnlySpan<byte> bytes, int offset, FileEncoding encoding, int width)
            => width == 1 ? bytes[offset] : encoding == FileEncoding.Utf16
                ? bytes[offset] | bytes[offset + 1] << 8 : bytes[offset] << 8 | bytes[offset + 1];
        var bytes = buffer.Span;
        var first = checked((int)(start - inspectStart));
        var skipLeading = start > preamble.ContentOffset && CodeUnit(bytes, 0, encoding, width) is not ('\r' or '\n');
        if (start > preamble.ContentOffset && CodeUnit(bytes, 0, encoding, width) == '\r' && CodeUnit(bytes, first, encoding, width) == '\n')
            first += width;
        var spans = new Queue<(int Start, int End)>();
        var lineStart = first;
        for (var offset = first; offset < buffer.Length; offset += width)
        {
            if ((offset & 65535) == 0)
                ct.ThrowIfCancellationRequested();
            var code = CodeUnit(bytes, offset, encoding, width);
            if (code is not ('\r' or '\n'))
                continue;
            if (!skipLeading)
                spans.Enqueue((lineStart, offset));
            skipLeading = false;
            if (code == '\r' && offset + width < buffer.Length && CodeUnit(bytes, offset + width, encoding, width) == '\n')
                offset += width;
            lineStart = offset + width;
            if (spans.Count > InteractiveLogLoadLimits.PreviewLines)
                spans.Dequeue();
        }
        if (lineStart < buffer.Length && !skipLeading)
        {
            spans.Enqueue((lineStart, buffer.Length));
            if (spans.Count > InteractiveLogLoadLimits.PreviewLines)
                spans.Dequeue();
        }
        if (spans.Count == 0)
            return Unavailable("Recent lines preview unavailable: no complete line fits in the preview window.");
        var decoder = EncodingHelper.GetEncoding(encoding).GetDecoder();
        var characterBuffer = new char[InteractiveLogLoadLimits.PreviewLineCharacters + 1];
        var lines = new List<RecentLogPreviewLine>();
        var remaining = InteractiveLogLoadLimits.PreviewCharacters;
        foreach (var span in spans.Reverse())
        {
            if (remaining == 0)
                break;
            var limit = Math.Min(remaining, InteractiveLogLoadLimits.PreviewLineCharacters);
            var characters = characterBuffer.AsSpan(0, limit + 1);
            decoder.Reset();
            decoder.Convert(bytes[span.Start..span.End], characters,
                flush: true, out var bytesUsed, out var charsUsed, out var complete);
            var retained = Math.Min(limit, charsUsed);
            if (retained > 0 && char.IsHighSurrogate(characters[retained - 1]))
                retained--;
            var text = new string(characters[..retained]);
            lines.Add(new RecentLogPreviewLine(inspectStart + span.Start, text,
                !complete || bytesUsed < span.End - span.Start || charsUsed > retained));
            remaining -= retained;
        }
        lines.Reverse();
        if (!await MatchesCurrentPreviewAsync(boundary, boundaryOffset).ConfigureAwait(false))
            return Unavailable("Recent lines preview unavailable: the file changed during decoding.");
        return new RecentLogPreview(lines.AsReadOnly(), token, extent, encoding, bytesRead);
    }
}
