namespace LogReader.App.Services;

using System.IO;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal readonly record struct ByteSnapshotAdvance(ByteLogSnapshot Previous, ByteLogSnapshot Current, DateTime? LastModifiedLocal,
    bool IsGenerationReset);

internal sealed partial class FileSession
{
    private ByteLogFile? _byteSource;
    private readonly ByteWindowPageCache? _byteWindowCache;
    private long _sourceRevision;
    private long _publishedByteRevision;

    internal bool UsesByteNavigation => _byteWindowCache != null;
    internal ByteLogSnapshot? ReadableSnapshot => Volatile.Read(ref _byteSource)?.Snapshot;
    internal ByteSnapshotAdvance? PendingByteAppend { get; private set; }
    internal bool HasReadableFile => UsesByteNavigation ? ReadableSnapshot.HasValue : !HasNoLineIndex;

    internal Task<ByteLogWindow> ReadByteWindowAsync(ByteWindowRequest request, CancellationToken ct)
        => ReadByteSourceAsync((source, token) => ByteWindowReader.ReadAsync(source, request, token, _byteWindowCache), ct);

    internal Task<ByteLogWindow> ReadFilteredByteWindowAsync(ByteFilterMap map, long rank, int count, CancellationToken ct,
        ByteLogWindow? previous = null, long previousRank = 0, bool reusePages = false)
        => ReadByteSourceAsync((source, token) => ByteFilteredWindowReader.ReadAsync(source, map, rank, count, token,
            reusePages ? _byteWindowCache : null, previous, previousRank), ct);

    internal Task<ByteLogWindow> ContinueByteWindowAsync(ByteWindowFragment fragment, int count, CancellationToken ct)
        => ReadByteSourceAsync((source, token) => ByteWindowReader.ContinueForwardAsync(source, fragment, count, token,
            _byteWindowCache), ct);

    internal Task<ByteLogWindow> ReadByteWindowAtLineAsync(int lineNumber, int count, CancellationToken ct)
        => ReadByteSourceAsync(async (source, token) =>
        {
            ByteLineBounds? target = null;
            var scan = await ByteSequentialScan.ReadBoundsAsync(source, source.Snapshot.PreambleLength,
                firstPhysicalNumber: 1, maximumRows: lineNumber, (bounds, number) =>
                {
                    if (number == lineNumber)
                        target = bounds;
                }, maximumCheckpointBytes: null, token).ConfigureAwait(false);
            var request = target is { } row ? new ByteWindowRequest(ByteWindowDirection.Forward, row.Start, count)
                : new ByteWindowRequest(ByteWindowDirection.End, 0, count);
            var window = await ByteWindowReader.ReadAsync(source, request, token, _byteWindowCache).ConfigureAwait(false);
            var first = target.HasValue ? lineNumber : scan.Progress.RowsEvaluated - window.Rows.Count + 1;
            return window with { Rows = window.Rows.Select((line, index) => line with { PhysicalLineNumber = checked(first + index) }).ToArray() };
        }, ct);

    internal async Task<T> ReadByteSourceAsync<T>(Func<IByteLogSource, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        using var gate = await _sourceGate.EnterReadAsync(ct).ConfigureAwait(false);
        var source = _byteSource;
        if (IsShutdownOrDisposed || source == null)
            throw new IOException("The log has no readable byte snapshot.");

        using var admission = _loadScheduler == null ? null :
            await _loadScheduler.AcquireAsync(FilePath, GetLoadScopes, preview: true, ct).ConfigureAwait(false);
        return await Task.Run(() => read(source, ct), ct).ConfigureAwait(false);
    }

    internal async Task<ByteSnapshotAdvance?> AdvanceByteSourceAsync(FileChangeHint hint, CancellationToken ct, bool reopen = false)
    {
        var diagnostics = BaselineIoDiagnostics.Current;
        using var work = diagnostics?.StartWork("byteTailUpdate");
        ByteLogFile? pending = null;
        try
        {
            ByteLogFile previous;
            bool reset;
            DateTime? lastModified;
            using (await _sourceGate.EnterReadAsync(ct).ConfigureAwait(false))
            {
                if (IsShutdownOrDisposed || _byteSource == null)
                    return null;
                previous = _byteSource;
                using var admission = _loadScheduler == null ? null :
                    await _loadScheduler.AcquireAsync(FilePath, GetLoadScopes, preview: false, ct).ConfigureAwait(false);
                (pending, reset) = await Task.Run(() => previous.RefreshAsync(RequestedEncoding,
                    Interlocked.Increment(ref _sourceRevision), hint, ct, reopen: reopen), ct).ConfigureAwait(false);
                if (pending == null)
                    return null;
                lastModified = await Task.Run(() => _lastModifiedLocalProvider(FilePath), ct).ConfigureAwait(false);
            }

            var current = pending;
            using (await _sourceGate.EnterWriteAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (IsShutdownOrDisposed || !ReferenceEquals(_byteSource, previous))
                    return null;
                reset |= current.Snapshot.Encoding != previous.Snapshot.Encoding ||
                    current.Snapshot.PreambleLength != previous.Snapshot.PreambleLength;
                if (reset)
                    _byteWindowCache?.Remove(previous);
                else
                    _byteWindowCache?.Advance(previous, current);
                Interlocked.Exchange(ref _byteSource, current);
                pending = null;
            }
            await previous.DisposeAsync().ConfigureAwait(false);
            diagnostics?.Record(reset ? "byteTailReset" : "byteTailAdvance", FilePath);
            return new(previous.Snapshot, current.Snapshot, lastModified, reset);
        }
        finally
        {
            if (pending != null)
                await pending.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal Task PublishByteTailAsync(ByteSnapshotAdvance update, Func<Task> notifyClients)
        => InvokeOnSessionContextAsync(async () =>
        {
            // Only a verified append can keep the preceding window on screen during delivery.
            if (!update.IsGenerationReset)
                PendingByteAppend = update;
            try
            {
                if (Volatile.Read(ref _byteSource) is { } source && source.Snapshot == update.Current)
                    PublishByteSource(source, update.LastModifiedLocal, update.Previous.Generation, update.IsGenerationReset);
                await notifyClients();
            }
            finally
            {
                if (PendingByteAppend != null)
                {
                    PendingByteAppend = null;
                    OnPropertyChanged(nameof(PendingByteAppend));
                }
            }
        });

    private async Task<FileEncoding> LoadByteSourceAsync(CancellationToken ct)
    {
        ByteLogFile? pending = null;
        DateTime? lastModified;
        try
        {
            using (var admission = _loadScheduler == null ? null :
                await _loadScheduler.AcquireAsync(FilePath, GetLoadScopes, preview: false, ct).ConfigureAwait(false))
            {
                pending = await Task.Run(() => ByteLogFile.OpenAsync(FilePath, RequestedEncoding,
                    Interlocked.Increment(ref _sourceRevision), ct), ct).ConfigureAwait(false);
                lastModified = await Task.Run(() => _lastModifiedLocalProvider(FilePath), ct).ConfigureAwait(false);
            }

            var completed = pending;
            ByteLogFile? retired;
            using (await _sourceGate.EnterWriteAsync(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                if (IsShutdownOrDisposed)
                    throw new OperationCanceledException(ct);

                retired = Interlocked.Exchange(ref _byteSource, completed);
                pending = null;
            }

            var previousGeneration = retired?.Snapshot.Generation ?? FileGenerationToken.Unknown;
            if (retired != null)
            {
                _byteWindowCache?.Remove(retired);
                await retired.DisposeAsync().ConfigureAwait(false);
            }

            await InvokeOnSessionContextAsync(() =>
                PublishByteSource(completed, lastModified, previousGeneration, reset: retired != null, opened: true)).ConfigureAwait(false);
            return completed.Snapshot.Encoding;
        }
        finally
        {
            if (pending != null)
                await pending.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void PublishByteSource(ByteLogFile source, DateTime? lastModified, FileGenerationToken previousGeneration, bool reset,
        bool opened = false)
    {
        if (IsShutdownOrDisposed || !ReferenceEquals(Volatile.Read(ref _byteSource), source) ||
            _publishedByteRevision == source.Snapshot.Revision)
            return;

        var snapshot = source.Snapshot;
        if (RequestedEncoding == FileEncoding.Auto)
            ApplyEncodingDecision(new(RequestedEncoding, snapshot.Encoding,
                $"Auto -> {EncodingHelper.GetEncodingDisplayName(snapshot.Encoding)}"));
        else
            ApplyEncodingDecision(EncodingHelper.ResolveManualEncodingDecision(RequestedEncoding));

        FileSizeBytes = snapshot.RawLength;
        LastModifiedLocal = lastModified;
        IsFileMissing = false;
        if (previousGeneration != snapshot.Generation)
            OnPropertyChanged(nameof(CurrentGenerationToken));
        if (reset)
            SearchContentVersion++;
        if (opened)
            LoadPhase = FileLoadPhase.Readable;
        OnPropertyChanged(nameof(ReadableSnapshot));
        _publishedByteRevision = snapshot.Revision;
    }

    private async ValueTask DisposeByteSourceAsync()
    {
        var retired = Interlocked.Exchange(ref _byteSource, null);
        if (retired != null)
        {
            _byteWindowCache?.Remove(retired);
            await retired.DisposeAsync().ConfigureAwait(false);
        }
    }
}
