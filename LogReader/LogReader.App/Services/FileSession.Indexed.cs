namespace LogReader.App.Services;

using System.IO;
using LogReader.App.Helpers;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal sealed partial class FileSession
{
    private async Task LoadIndexedSourceAsync(TaskCompletionSource<FileEncoding> encodingReady,
        bool startLoadedTailing, CancellationToken loadToken)
    {
        LineIndex? retiredIndex = null;
        LineIndex? newIndex = null;
        var priorGenerationToken = CurrentGenerationToken;
        try
        {
            var encodingDecision = await ResolveEffectiveEncodingAsync(loadToken).ConfigureAwait(false);
            var resolvedEncoding = encodingDecision.ResolvedEncoding;
            await PublishEncodingDecisionAsync(encodingDecision).ConfigureAwait(false);
            encodingReady.TrySetResult(resolvedEncoding);
            await InvokeOnSessionContextAsync(() => LoadPhase = FileLoadPhase.Queued).ConfigureAwait(false);

            using (await _sourceGate.EnterWriteAsync(loadToken).ConfigureAwait(false))
            {
                retiredIndex = _lineIndex;
                _lineIndex = null;
            }

            await PublishCurrentGenerationTokenChangedAsync(
                priorGenerationToken,
                FileGenerationToken.Unknown).ConfigureAwait(false);

            retiredIndex?.Dispose();
            retiredIndex = null;

            newIndex = await BuildIndexOffUiAsync(resolvedEncoding, loadToken).ConfigureAwait(false);
            loadToken.ThrowIfCancellationRequested();
            var totalLines = newIndex.LineCount;
            var fileSizeBytes = newIndex.FileSize;
            var lastModifiedLocal = _lastModifiedLocalProvider(FilePath);
            var completedIndex = newIndex;
            using (await _sourceGate.EnterWriteAsync(loadToken).ConfigureAwait(false))
            {
                _lineIndex = completedIndex;
            }
            newIndex = null;
            await InvokeOnSessionContextAsync(() =>
            {
                if (IsShutdownOrDisposed || !ReferenceEquals(Volatile.Read(ref _lineIndex), completedIndex))
                    return;

                // Publish the index together with its metadata so a visible placeholder does
                // not refresh the file row and viewport between separate dispatcher calls.
                if (completedIndex.GenerationToken.IsKnown)
                    OnPropertyChanged(nameof(CurrentGenerationToken));
                TotalLines = totalLines;
                FileSizeBytes = fileSizeBytes;
                LastModifiedLocal = lastModifiedLocal;
                IsFileMissing = false;
            }).ConfigureAwait(false);
            loadToken.ThrowIfCancellationRequested();

            if (IsShutdownOrDisposed)
            {
                await InvokeOnSessionContextAsync(() => IsSuspended = true).ConfigureAwait(false);
                return;
            }

            if (startLoadedTailing)
                await _tailCoordinator.StartLoadedTailingAsync().ConfigureAwait(false);
        }
        finally
        {
            retiredIndex?.Dispose();
            newIndex?.Dispose();
        }
    }

    internal Task<RecentLogPreview?> ReadRecentPreviewAsync(CancellationToken ct)
        => TrackLoadOperation(ReadRecentPreviewCoreAsync(ct));

    private async Task<RecentLogPreview?> ReadRecentPreviewCoreAsync(CancellationToken ct)
    {
        if (UsesByteNavigation || !SupportsInteractiveLoading)
            return null;
        FileEncoding encoding;
        if (_encodingReady is { } ready && IsLoading)
        {
            await ready.Task.WaitAsync(ct).ConfigureAwait(false);
            encoding = EffectiveEncoding;
        }
        else
            encoding = (await ResolveEffectiveEncodingAsync(ct, preview: true).ConfigureAwait(false)).ResolvedEncoding;
        return await Task.Run(async () =>
        {
            using var lease = await _loadScheduler!.AcquireAsync(FilePath, GetLoadScopes, preview: true, ct).ConfigureAwait(false);
            return await ((IInteractiveLogReaderService)_logReader).ReadRecentPreviewAsync(FilePath, encoding, ct).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    internal Task<IReadOnlyList<string>> ReadLinesOffUiAsync(
        LineIndex lineIndex,
        int startLine,
        int count,
        FileEncoding encoding,
        CancellationToken ct)
        => Task.Run(async () =>
            await _logReader.ReadLinesAsync(FilePath, lineIndex, startLine, count, encoding, ct).ConfigureAwait(false), ct);

    internal Task<IReadOnlyList<string>?> ReadSelectedLinesOffUiAsync(
        LineIndex index, IReadOnlyList<int> lineNumbers, FileEncoding encoding, Func<bool> isCurrent, CancellationToken ct)
        => Task.Run<IReadOnlyList<string>?>(async () =>
        {
            if (_logReader is IIndexedLineSelectionReader reader)
                return await reader.ReadSelectedLinesAsync(FilePath, index, lineNumbers, encoding, isCurrent, ct).ConfigureAwait(false);

            var result = new string[lineNumbers.Count];
            for (var first = 0; first < lineNumbers.Count;)
            {
                ct.ThrowIfCancellationRequested();
                if (!isCurrent())
                    return null;

                var next = first + 1;
                while (next < lineNumbers.Count && lineNumbers[next] == lineNumbers[next - 1] + 1)
                    next++;

                var lines = await _logReader.ReadLinesAsync(
                    FilePath, index, lineNumbers[first] - 1, next - first, encoding, ct).ConfigureAwait(false);
                for (var i = first; i < next; i++)
                    result[i] = i - first < lines.Count ? lines[i - first] : string.Empty;

                first = next;
            }

            return isCurrent() ? result : null;
        }, ct);

    internal Task<string> ReadLineOffUiAsync(
        LineIndex lineIndex,
        int lineNumber,
        FileEncoding encoding,
        CancellationToken ct)
        => Task.Run(async () =>
            await _logReader.ReadLineAsync(FilePath, lineIndex, lineNumber, encoding, ct).ConfigureAwait(false), ct);

    internal async Task<TResult?> WithLineIndexLeaseAsync<TResult>(
        Func<LineIndex, FileEncoding, CancellationToken, Task<TResult>> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        using var lease = await AcquireLineIndexLeaseAsync(ct).ConfigureAwait(false);
        if (lease == null)
            return default;

        return await action(lease.LineIndex, lease.Encoding, ct).ConfigureAwait(false);
    }

    internal async Task<bool> WithLineIndexLeaseAsync(
        Func<LineIndex, FileEncoding, CancellationToken, Task> action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        using var lease = await AcquireLineIndexLeaseAsync(ct).ConfigureAwait(false);
        if (lease == null)
            return false;

        await action(lease.LineIndex, lease.Encoding, ct).ConfigureAwait(false);
        return true;
    }

    internal async Task<int?> UpdateLineIndexLineCountAsync(CancellationToken ct)
        => (await UpdateLineIndexAsync(ct).ConfigureAwait(false))?.UpdatedLineCount;

    internal async Task<LineIndexUpdateResult?> UpdateLineIndexAsync(
        CancellationToken ct,
        FileChangeHint changeHint = FileChangeHint.None)
    {
        int updatedLineCount;
        int previousLineCount;
        var isGenerationReset = false;
        long? fileSizeBytes = null;
        DateTime? lastModifiedLocal = null;
        LineIndex? retiredIndex = null;
        var previousGenerationToken = FileGenerationToken.Unknown;
        var updatedGenerationToken = FileGenerationToken.Unknown;
        using (await _sourceGate.EnterWriteAsync(ct).ConfigureAwait(false))
        {
            if (_lineIndex == null)
                return null;

            var encoding = EffectiveEncoding;
            var existingIndex = _lineIndex;
            previousGenerationToken = existingIndex.GenerationToken;
            previousLineCount = existingIndex.LineCount;
            var updatedIndex = await UpdateIndexOffUiAsync(
                existingIndex,
                encoding,
                changeHint,
                ct).ConfigureAwait(false);
            isGenerationReset = !ReferenceEquals(existingIndex, updatedIndex) && updatedIndex.ReplacesPriorGeneration;
            if (!ReferenceEquals(existingIndex, updatedIndex))
            {
                retiredIndex = existingIndex;
            }

            _lineIndex = updatedIndex;
            updatedGenerationToken = updatedIndex.GenerationToken;
            updatedLineCount = updatedIndex.LineCount;
            fileSizeBytes = updatedIndex.FileSize;
            lastModifiedLocal = _lastModifiedLocalProvider(FilePath);
        }

        retiredIndex?.Dispose();

        await PublishCurrentGenerationTokenChangedAsync(
            previousGenerationToken,
            updatedGenerationToken).ConfigureAwait(false);
        await PublishFileMetadataAsync(fileSizeBytes.Value, lastModifiedLocal).ConfigureAwait(false);
        if (isGenerationReset)
        {
            await PublishSearchContentVersionIncrementAsync().ConfigureAwait(false);
            await PublishTotalLinesAsync(updatedLineCount).ConfigureAwait(false);
            return new LineIndexUpdateResult(previousLineCount, updatedLineCount, true);
        }

        if (updatedLineCount == previousLineCount)
            return null;

        await PublishTotalLinesAsync(updatedLineCount).ConfigureAwait(false);
        return new LineIndexUpdateResult(previousLineCount, updatedLineCount, false);
    }

    internal async Task ResetLineIndexAsync()
    {
        LineIndex? retiredIndex;
        var previousGenerationToken = FileGenerationToken.Unknown;
        using (await _sourceGate.EnterWriteAsync(CancellationToken.None).ConfigureAwait(false))
        {
            retiredIndex = _lineIndex;
            previousGenerationToken = retiredIndex?.GenerationToken ?? FileGenerationToken.Unknown;
            _lineIndex = null;
        }

        retiredIndex?.Dispose();
        await PublishCurrentGenerationTokenChangedAsync(
            previousGenerationToken,
            FileGenerationToken.Unknown).ConfigureAwait(false);
        await PublishSearchContentVersionIncrementAsync().ConfigureAwait(false);
    }

    private Task<LineIndex> BuildIndexOffUiAsync(FileEncoding encoding, CancellationToken ct)
        => Task.Run(async () =>
        {
            if (!_interactiveLoading || !SupportsInteractiveLoading)
            {
                using var admission = _loadScheduler != null && (_interactiveLoading || GetLoadScopes().Count > 0)
                    ? await _loadScheduler.AcquireAsync(FilePath, GetLoadScopes, preview: false, ct).ConfigureAwait(false)
                    : null;
                await InvokeOnSessionContextAsync(() => LoadPhase = FileLoadPhase.Indexing).ConfigureAwait(false);
                // Retain admission until the reader itself returns, even when it ignores cancellation.
                return await _logReader.BuildIndexAsync(FilePath, encoding, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            var allowLargeLocalReads = DashboardLoadScheduler.IsFixedLocalPath(FilePath);
            IInteractiveIndexBuild? build = null;
            var lastPublished = 0L;
            var lastAttempt = 0;
            var encodingChanges = 0;
            try
            {
                var diagnostics = InteractiveIndexDiagnostics.Current;
                while (true)
                {
                    bool completed;
                    var created = false;
                    var fallback = false;
                    var waitStarted = diagnostics != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    using (var lease = await _loadScheduler!.AcquireAsync(FilePath, GetLoadScopes, preview: false, ct,
                        allowLargeLocalReads).ConfigureAwait(false))
                    {
                        diagnostics?.Record(InteractiveIndexOperation.AdmissionWait, waitStarted);
                        try
                        {
                            if (build == null)
                            {
                                build = await ((IInteractiveLogReaderService)_logReader).CreateIndexBuildAsync(FilePath, encoding, ct).ConfigureAwait(false);
                                created = true;
                                if (!build.CanResume)
                                {
                                    await build.DisposeAsync().ConfigureAwait(false);
                                    build = null;
                                    fallback = true;
                                }
                            }
                            var turnBytes = !created && lease.CanReadLargeBlocks()
                                ? InteractiveLogLoadLimits.UncontendedScanQuantumBytes
                                : InteractiveLogLoadLimits.ScanQuantumBytes;
                            completed = !created && build != null && await build.AdvanceAsync(turnBytes,
                                lease.ShouldYield, lease.CanReadLargeBlocks, ct).ConfigureAwait(false);
                            if (!completed && build != null)
                                await build.SuspendAsync().ConfigureAwait(false);
                        }
                        catch (Exception failure)
                        {
                            // Failed advances may still own an open handle. Drain disposal
                            // before returning this lease to another preview or index quantum.
                            var failedBuild = build;
                            build = null;
                            if (failedBuild != null)
                            {
                                try { await failedBuild.DisposeAsync().ConfigureAwait(false); }
                                catch (Exception cleanupFailure)
                                {
                                    throw new AggregateException("Interactive indexing and cleanup failed.", failure, cleanupFailure);
                                }
                            }
                            throw;
                        }
                    }
                    if (fallback)
                    {
                        await InvokeOnSessionContextAsync(() => LoadPhase = FileLoadPhase.Indexing).ConfigureAwait(false);
                        using var lease = await _loadScheduler!.AcquireAsync(FilePath, GetLoadScopes, preview: false, ct).ConfigureAwait(false);
                        return await _logReader.BuildIndexAsync(FilePath, encoding, ct).ConfigureAwait(false);
                    }
                    var progress = build!.Progress;
                    if (progress.Attempt > lastAttempt && lastAttempt > 0 && RequestedEncoding == FileEncoding.Auto)
                    {
                        var decision = await ResolveEffectiveEncodingAsync(ct).ConfigureAwait(false);
                        if (decision.ResolvedEncoding != encoding)
                        {
                            if (++encodingChanges >= 2)
                                throw new IOException("The file encoding changed repeatedly while indexing.");
                            encoding = decision.ResolvedEncoding;
                            await build.DisposeAsync().ConfigureAwait(false);
                            build = null;
                            await PublishEncodingDecisionAsync(decision).ConfigureAwait(false);
                            lastAttempt = 0;
                            continue;
                        }
                    }
                    var now = Environment.TickCount64;
                    if (completed || progress.Attempt != lastAttempt || now - lastPublished >= InteractiveLogLoadLimits.ProgressIntervalMilliseconds)
                    {
                        await InvokeOnSessionContextAsync(() =>
                        {
                            if (!ct.IsCancellationRequested && !IsShutdownOrDisposed)
                            {
                                IndexProgress = progress;
                                LoadPhase = FileLoadPhase.Indexing;
                                OnPropertyChanged(nameof(IndexProgress));
                            }
                        }).ConfigureAwait(false);
                        lastPublished = now;
                        lastAttempt = progress.Attempt;
                    }
                    if (completed)
                        return build.TakeCompletedIndex();
                }
            }
            finally
            {
                if (build != null)
                    await build.DisposeAsync().ConfigureAwait(false);
            }
        }, ct);

    private Task<LineIndex> UpdateIndexOffUiAsync(
        LineIndex lineIndex,
        FileEncoding encoding,
        FileChangeHint changeHint,
        CancellationToken ct)
        => Task.Run(async () =>
            await _logReader.UpdateIndexAsync(
                FilePath,
                lineIndex,
                encoding,
                changeHint,
                ct).ConfigureAwait(false), ct);

    private async Task<LineIndexLease?> AcquireLineIndexLeaseAsync(CancellationToken ct)
    {
        var releaser = await _sourceGate.EnterReadAsync(ct).ConfigureAwait(false);
        try
        {
            var lineIndex = Volatile.Read(ref _lineIndex);
            if (lineIndex == null)
            {
                releaser.Dispose();
                return null;
            }

            return new LineIndexLease(releaser, lineIndex, EffectiveEncoding);
        }
        catch
        {
            releaser.Dispose();
            throw;
        }
    }

    private sealed class LineIndexLease : IDisposable
    {
        private AsyncReadWriteGate.Releaser _releaser;

        public LineIndexLease(AsyncReadWriteGate.Releaser releaser, LineIndex lineIndex, FileEncoding encoding)
        {
            _releaser = releaser;
            LineIndex = lineIndex;
            Encoding = encoding;
        }

        public LineIndex LineIndex { get; }

        public FileEncoding Encoding { get; }

        public void Dispose()
        {
            _releaser.Dispose();
            _releaser = default;
        }
    }
}
