namespace LogReader.App.Services;

using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using LogReader.App.Helpers;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

internal interface IFileSessionClient
{
    string? DashboardScopeId => null;
    bool IsSessionClientDisposed { get; }

    bool IsSessionClientVisible { get; }

    int? TailPollingIntervalMs => null;

    Task HandleSessionContentAdvancedAsync(int previousTotalLines, int updatedLineCount, CancellationToken ct);

    Task HandleSessionReloadedAsync(CancellationToken ct);
    Task HandleSessionByteContentChangedAsync(ByteSnapshotAdvance update, CancellationToken ct) => Task.CompletedTask;

    void SetStatusText(string statusText);
}

internal readonly record struct LineIndexUpdateResult(
    int PreviousLineCount,
    int UpdatedLineCount,
    bool IsGenerationReset);

internal enum FileLoadPhase { Pending, Resolving, Queued, Indexing, Indexed, Failed, Readable }

internal sealed partial class FileSession : ObservableObject, IDisposable
{
    private readonly ILogReaderService _logReader;
    private readonly IEncodingDetectionService _encodingDetectionService;
    private readonly ContextUiDispatcher _uiDispatcher;
    private readonly DashboardLoadScheduler? _loadScheduler;
    private readonly Func<string, DateTime?> _lastModifiedLocalProvider;
    private readonly object _interactiveLoadGate = new();
    private Task? _interactiveLoadTask;
    private readonly object _operationGate = new();
    private readonly HashSet<Task> _activeLoadOperations = new();
    private bool _interactiveLoading;
    private TaskCompletionSource<FileEncoding>? _encodingReady;
    private readonly AsyncReadWriteGate _sourceGate = new();
    private readonly LogTailCoordinator _tailCoordinator;
    private readonly object _clientGate = new();
    private readonly List<IFileSessionClient> _clients = new();

    private LineIndex? _lineIndex;
    private CancellationTokenSource? _loadCts;
    private Task? _sourceDisposeTask;
    private int _isDisposed;
    private int _shutdownStarted;

    [ObservableProperty]
    private FileEncoding _effectiveEncoding = FileEncoding.Utf8;

    [ObservableProperty]
    private string _encodingStatusText = "Auto -> UTF-8 (fallback)";

    [ObservableProperty]
    private int _totalLines;

    [ObservableProperty]
    private long? _fileSizeBytes;

    [ObservableProperty]
    private DateTime? _lastModifiedLocal;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private FileLoadPhase _loadPhase;

    [ObservableProperty]
    private bool _hasLoadError;

    [ObservableProperty]
    private bool _isSuspended = true;

    [ObservableProperty]
    private bool _isAutomaticReloadPaused;

    [ObservableProperty]
    private string? _automaticReloadStatusText;

    [ObservableProperty]
    private string? _automaticReloadFailureDetail;

    [ObservableProperty]
    private bool _isFileMissing;

    [ObservableProperty]
    private int _searchContentVersion;

    [ObservableProperty]
    private string? _lastErrorMessage;

    internal FileSession(
        FileSessionKey key,
        ILogReaderService logReader,
        IFileTailService tailService,
        IEncodingDetectionService encodingDetectionService,
        IUiDispatcher? uiDispatcher = null,
        TimeProvider? timeProvider = null,
        DashboardLoadScheduler? loadScheduler = null,
        Func<string, DateTime?>? lastModifiedLocalProvider = null,
        ByteWindowPageCache? byteWindowCache = null)
    {
        Key = key;
        _logReader = logReader;
        _encodingDetectionService = encodingDetectionService;
        _uiDispatcher = new ContextUiDispatcher(uiDispatcher ?? WpfUiDispatcher.Instance);
        _loadScheduler = loadScheduler;
        _lastModifiedLocalProvider = lastModifiedLocalProvider ?? GetLastModifiedLocal;
        _byteWindowCache = byteWindowCache;
        _tailCoordinator = new LogTailCoordinator(this, tailService, timeProvider ?? TimeProvider.System);
    }

    public FileSessionKey Key { get; }

    public string FilePath => Key.FilePath;

    public FileEncoding RequestedEncoding => Key.RequestedEncoding;

    private bool SupportsInteractiveLoading => _loadScheduler != null && (UsesByteNavigation || _logReader is IInteractiveLogReaderService);

    internal InteractiveIndexProgress IndexProgress { get; private set; }

    internal Task ShutdownTask
    {
        get
        {
            lock (_operationGate)
                return Task.WhenAll(DrainLoadOperationsAsync(_activeLoadOperations.ToArray()),
                    _sourceDisposeTask ?? Task.CompletedTask);
        }
    }

    private static Task DrainLoadOperationsAsync(Task[] operations)
        => Task.WhenAll(operations.Select(DrainLoadOperationAsync));

    private static async Task DrainLoadOperationAsync(Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException) { }
    }

    private T TrackLoadOperation<T>(T task) where T : Task
    {
        lock (_operationGate)
            _activeLoadOperations.Add(task);
        _ = task.ContinueWith(completed =>
        {
            lock (_operationGate)
                _activeLoadOperations.Remove(completed);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    internal Task EnsureInteractiveLoadAsync()
    {
        lock (_interactiveLoadGate)
        {
            if (_interactiveLoadTask is { IsCompleted: false } && _loadCts?.IsCancellationRequested != true)
                return _interactiveLoadTask;
            _interactiveLoading = true;
            _interactiveLoadTask = LoadAsync();
            ObserveBackgroundTask(_interactiveLoadTask);
            return _interactiveLoadTask;
        }
    }

    internal Task WaitForInteractiveLoadAsync(CancellationToken ct)
    {
        lock (_interactiveLoadGate)
            return _interactiveLoadTask?.WaitAsync(ct) ?? Task.CompletedTask;
    }

    private IReadOnlyList<string> GetLoadScopes()
    {
        lock (_clientGate)
            return _clients.Where(client => !client.IsSessionClientDisposed &&
                    (client.DashboardScopeId != null || SupportsInteractiveLoading))
                .Select(client => client.DashboardScopeId ?? DashboardLoadScheduler.AdHocScope)
                .Distinct(StringComparer.Ordinal).ToArray();
    }

    internal async Task<TResult> RunInteractiveReadAsync<TResult>(Func<Task<TResult>> action, CancellationToken ct)
    {
        if (_loadScheduler == null)
            return await action();
        using var lease = await _loadScheduler.AcquireAsync(FilePath, GetLoadScopes, preview: false, ct);
        return await action();
    }

    internal Task SetDashboardLoadFailureAsync(string message) => PublishLoadFailureAsync(message);

    internal bool HasAttachedClients
    {
        get
        {
            lock (_clientGate)
                return _clients.Any(client => !client.IsSessionClientDisposed);
        }
    }

    internal bool IsShuttingDown => Volatile.Read(ref _shutdownStarted) != 0;

    internal bool IsShutdownOrDisposed => IsShuttingDown || Volatile.Read(ref _isDisposed) != 0;

    internal bool HasNoLineIndex => Volatile.Read(ref _lineIndex) == null;

    internal bool HasClientsForTailing => HasTailingClients();

    internal SemaphoreSlim DebugLineIndexLock => _sourceGate.WriteLock;

    internal Task? DebugLineIndexDisposeTask
    {
        get => Volatile.Read(ref _sourceDisposeTask);
        set => Volatile.Write(ref _sourceDisposeTask, value);
    }

    internal LineIndex? DebugLineIndex => Volatile.Read(ref _lineIndex);

    internal FileGenerationToken CurrentGenerationToken
        => ReadableSnapshot?.Generation ?? Volatile.Read(ref _lineIndex)?.GenerationToken ?? FileGenerationToken.Unknown;

    internal int DebugIsDisposed => Volatile.Read(ref _isDisposed);

    public void EnsureInitialEncodingResolved()
    {
        if (UsesByteNavigation || IsShutdownOrDisposed)
            return;

        TryCaptureSessionContext();
        ApplyEncodingDecision(ResolveEncodingDecision());
    }

    internal void SeedPendingEncodingDisplay(EncodingHelper.EncodingDecision decision)
    {
        if (HasReadableFile || IsLoading)
            return;

        ApplyEncodingDecision(decision);
    }

    public void AttachClient(IFileSessionClient client)
    {
        TryCaptureSessionContext();

        lock (_clientGate)
        {
            foreach (var existing in _clients)
            {
                if (ReferenceEquals(existing, client))
                    return;
            }

            _clients.Add(client);
        }
    }

    public void DetachClient(IFileSessionClient client)
    {
        var remainingClientCount = 0;
        var hasTailingClients = false;
        lock (_clientGate)
        {
            for (var i = _clients.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_clients[i], client))
                    _clients.RemoveAt(i);
            }

            remainingClientCount = _clients.Count;
            hasTailingClients = HasTailingClientsUnsafe();
        }

        if (remainingClientCount == 0)
        {
            if (!IsShutdownOrDisposed)
                PauseWithoutClients();
            return;
        }

        if (!hasTailingClients && !IsShutdownOrDisposed)
            _tailCoordinator.SuspendTailing();
        else if (!IsShutdownOrDisposed)
            RefreshTailingPolicy();
    }

    private int _refreshOnNextOpen;

    internal void RequireRefreshOnNextOpen()
        => Interlocked.Exchange(ref _refreshOnNextOpen, 1);

    internal Task ResumeForOpenAsync(int pollingIntervalMs)
        => Interlocked.Exchange(ref _refreshOnNextOpen, 0) == 0
            ? ResumeTailingWithCatchUpAsync(pollingIntervalMs)
            : _tailCoordinator.RefreshForOpenAsync(pollingIntervalMs);

    public Task ResumeTailingWithCatchUpAsync(int pollingIntervalMs)
        => _tailCoordinator.ResumeTailingWithCatchUpAsync(pollingIntervalMs);

    public void ResumeTailing()
        => _tailCoordinator.ResumeTailing();

    public Task RetryAutomaticTailingAsync()
        => _tailCoordinator.RetryAutomaticTailingAsync();

    public void SuspendTailing()
        => _tailCoordinator.SuspendTailing();

    public void SuspendTailingIfNoVisibleClients()
    {
        if (HasVisibleClients())
            return;

        _tailCoordinator.SuspendTailing();
    }

    public void ApplyVisibleTailingMode(int pollingIntervalMs)
        => _tailCoordinator.ApplyVisibleTailingMode(pollingIntervalMs);

    internal void RefreshTailingPolicy()
    {
        if (!HasTailingClients())
            _tailCoordinator.SuspendTailing();
        else
            _tailCoordinator.ResumeTailing();
    }

    internal int? GetClientTailPollingIntervalMs()
    {
        lock (_clientGate)
        {
            int? interval = null;
            foreach (var client in _clients)
            {
                if (client.IsSessionClientDisposed || client.TailPollingIntervalMs is not { } requested)
                    continue;
                interval = interval is { } current ? Math.Min(current, requested) : requested;
            }
            return interval;
        }
    }

    private bool HasTailingClients()
    {
        lock (_clientGate)
            return HasTailingClientsUnsafe();
    }

    private bool HasTailingClientsUnsafe()
        => _clients.Any(client => !client.IsSessionClientDisposed &&
            (client.IsSessionClientVisible || client.TailPollingIntervalMs != null));

    private bool HasVisibleClients()
    {
        lock (_clientGate)
            return HasVisibleClientsUnsafe();
    }

    private bool HasVisibleClientsUnsafe()
    {
        foreach (var client in _clients)
        {
            if (client.IsSessionClientDisposed || !client.IsSessionClientVisible)
                continue;

            return true;
        }

        return false;
    }

    public Task LoadAsync(bool startLoadedTailing = true)
    {
        var task = TrackLoadOperation(RunLoadAsync(startLoadedTailing));
        ObserveBackgroundTask(task);
        return task;
    }

    private async Task RunLoadAsync(bool startLoadedTailing)
    {
        using var work = BaselineIoDiagnostics.Current?.StartWork("fileSessionLoad");
        if (IsShutdownOrDisposed)
            return;

        TryCaptureSessionContext();

        _loadCts?.Cancel();
        // The superseded load still reads its token after asynchronous publication.
        // Its own finally block owns disposal once that load has finished.
        var cts = new CancellationTokenSource();
        var loadToken = cts.Token;
        _loadCts = cts;
        var encodingReady = new TaskCompletionSource<FileEncoding>(TaskCreationOptions.RunContinuationsAsynchronously);
        _encodingReady = encodingReady;

        await PublishLoadStartedAsync().ConfigureAwait(false);

        try
        {
            if (UsesByteNavigation)
            {
                encodingReady.TrySetResult(await LoadByteSourceAsync(loadToken).ConfigureAwait(false));
                if (startLoadedTailing && HasClientsForTailing)
                    await _tailCoordinator.StartLoadedTailingAsync().ConfigureAwait(false);
                return;
            }

            await LoadIndexedSourceAsync(encodingReady, startLoadedTailing, loadToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            await PublishLoadFailureAsync(ex.Message, loadToken).ConfigureAwait(false);
        }
        finally
        {
            encodingReady.TrySetCanceled();
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
                await PublishLoadCompletedAsync().ConfigureAwait(false);
            }

            cts.Dispose();
        }
    }

    internal Task<FileTailBaseline?> ReadTailBaselineAsync(CancellationToken ct)
        => UsesByteNavigation
            ? Task.FromResult<FileTailBaseline?>(ReadableSnapshot is { } bytes ? new(bytes.RawLength, bytes.Generation) : null)
            : WithLineIndexLeaseAsync<FileTailBaseline?>(
                (index, _, _) => Task.FromResult<FileTailBaseline?>(new(index.FileSize, index.GenerationToken)), ct);

    internal async Task ResetAutomaticReloadDelayAsync()
    {
        using (await _sourceGate.EnterWriteAsync(CancellationToken.None).ConfigureAwait(false))
            _lineIndex?.ResetAutomaticReloadDelay();
    }

    internal void SetTotalLinesForTesting(int value)
        => TotalLines = value;

    internal void BeginShutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
            return;

        _loadCts?.Cancel();
        _tailCoordinator.BeginShutdown();
        _ = InvokeOnSessionContextAsync(() => IsLoading = false);
    }

    internal IReadOnlyList<IFileSessionClient> GetClientSnapshots()
    {
        lock (_clientGate)
            return _clients.ToArray();
    }

    internal Task InvokeOnSessionContextAsync(Action action)
        => _uiDispatcher.InvokeAsync(action);

    internal Task InvokeOnSessionContextAsync(Func<Task> action)
        => _uiDispatcher.InvokeAsync(action);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
            return;

        BeginShutdown();
        _tailCoordinator.Dispose();
        _ = EnsureSourceDisposedTask();
    }

    private void TryCaptureSessionContext() => _uiDispatcher.CaptureCurrentContextIfUnset();

    private EncodingHelper.EncodingDecision ResolveEncodingDecision()
        => RequestedEncoding == FileEncoding.Auto
            ? _encodingDetectionService.ResolveEncodingDecision(FilePath, RequestedEncoding)
            : EncodingHelper.ResolveManualEncodingDecision(RequestedEncoding);

    private async Task<EncodingHelper.EncodingDecision> ResolveEffectiveEncodingAsync(CancellationToken ct, bool preview = false)
    {
        if (RequestedEncoding == FileEncoding.Auto && _loadScheduler != null && (_interactiveLoading || GetLoadScopes().Count > 0))
        {
            using var lease = await _loadScheduler!.AcquireAsync(FilePath, GetLoadScopes, preview, ct).ConfigureAwait(false);
            // The synchronous detector may be inside an OS read. Retain admission until it returns.
            var decision = await Task.Run(() => _encodingDetectionService.ResolveEncodingDecision(FilePath, RequestedEncoding)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return decision;
        }
        return RequestedEncoding == FileEncoding.Auto
            ? await Task.Run(() => _encodingDetectionService.ResolveEncodingDecision(FilePath, RequestedEncoding)).WaitAsync(ct).ConfigureAwait(false)
            : EncodingHelper.ResolveManualEncodingDecision(RequestedEncoding);
    }

    private void ApplyEncodingDecision(EncodingHelper.EncodingDecision decision)
    {
        EffectiveEncoding = decision.ResolvedEncoding;
        EncodingStatusText = decision.StatusText;
    }

    private void PauseWithoutClients()
    {
        _loadCts?.Cancel();
        _tailCoordinator.SuspendTailing();
        _ = InvokeOnSessionContextAsync(() => IsLoading = false);
    }

    private Task EnsureSourceDisposedTask()
    {
        var existingTask = Volatile.Read(ref _sourceDisposeTask);
        if (existingTask != null)
            return existingTask;

        var createdTask = DisposeSourceAsync();
        var publishedTask = Interlocked.CompareExchange(ref _sourceDisposeTask, createdTask, null) ?? createdTask;
        if (ReferenceEquals(publishedTask, createdTask))
            ObserveBackgroundTask(createdTask);

        return publishedTask;
    }

    private async Task DisposeSourceAsync()
    {
        var previousGenerationToken = FileGenerationToken.Unknown;
        using (await _sourceGate.EnterWriteAsync(CancellationToken.None).ConfigureAwait(false))
        {
            previousGenerationToken = CurrentGenerationToken;
            if (UsesByteNavigation)
                await DisposeByteSourceAsync().ConfigureAwait(false);
            else
            {
                _lineIndex?.Dispose();
                _lineIndex = null;
            }
        }

        await PublishCurrentGenerationTokenChangedAsync(
            previousGenerationToken,
            FileGenerationToken.Unknown).ConfigureAwait(false);
        if (UsesByteNavigation)
            await InvokeOnSessionContextAsync(() => OnPropertyChanged(nameof(ReadableSnapshot))).ConfigureAwait(false);
    }

    private Task PublishLoadStartedAsync()
        => InvokeOnSessionContextAsync(() =>
        {
            IsLoading = true;
            LoadPhase = FileLoadPhase.Resolving;
            if (!UsesByteNavigation)
            {
                IndexProgress = default;
                OnPropertyChanged(nameof(IndexProgress));
            }
            HasLoadError = false;
            LastErrorMessage = null;
        });

    private Task PublishLoadCompletedAsync()
        => InvokeOnSessionContextAsync(() =>
        {
            IsLoading = false;
            LoadPhase = HasLoadError ? FileLoadPhase.Failed : ReadableSnapshot.HasValue ? FileLoadPhase.Readable :
                HasNoLineIndex ? FileLoadPhase.Pending : FileLoadPhase.Indexed;
        });

    private Task PublishLoadFailureAsync(string errorMessage, CancellationToken loadToken = default)
        => InvokeOnSessionContextAsync(() =>
        {
            if (IsShutdownOrDisposed || loadToken.IsCancellationRequested)
                return;
            LastErrorMessage = errorMessage;
            HasLoadError = true;
        });

    private Task PublishEncodingDecisionAsync(EncodingHelper.EncodingDecision decision)
        => InvokeOnSessionContextAsync(() => ApplyEncodingDecision(decision));

    private Task PublishTotalLinesAsync(int totalLines)
        => InvokeOnSessionContextAsync(() => TotalLines = totalLines);

    private Task PublishFileMetadataAsync(long fileSizeBytes, DateTime? lastModifiedLocal)
        => InvokeOnSessionContextAsync(() =>
        {
            FileSizeBytes = fileSizeBytes;
            LastModifiedLocal = lastModifiedLocal;
        });

    internal Task PublishFileMissingAsync(bool isFileMissing)
        => InvokeOnSessionContextAsync(() => IsFileMissing = isFileMissing);

    private Task PublishSearchContentVersionIncrementAsync()
        => InvokeOnSessionContextAsync(() => SearchContentVersion++);

    private Task PublishCurrentGenerationTokenChangedAsync(
        FileGenerationToken previousToken,
        FileGenerationToken currentToken)
    {
        return previousToken == currentToken
            ? Task.CompletedTask
            : InvokeOnSessionContextAsync(() => OnPropertyChanged(nameof(CurrentGenerationToken)));
    }

    private static DateTime? GetLastModifiedLocal(string filePath)
    {
        BaselineIoDiagnostics.Current?.Record("sessionLastModifiedProbe", filePath);
        try
        {
            if (!File.Exists(filePath))
                return null;

            return File.GetLastWriteTime(filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void ObserveBackgroundTask(Task task)
    {
        if (task.IsCompleted)
        {
            if (task.IsFaulted) _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static completedTask => _ = completedTask.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private sealed class AsyncReadWriteGate
    {
        private readonly SemaphoreSlim _readerMutex = new(1, 1);
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private int _readerCount;

        public SemaphoreSlim WriteLock => _writeLock;

        public async Task<Releaser> EnterReadAsync(CancellationToken ct)
        {
            await _readerMutex.WaitAsync(ct).ConfigureAwait(false);
            var writerLockHeld = false;
            try
            {
                if (_readerCount == 0)
                {
                    await _writeLock.WaitAsync(ct).ConfigureAwait(false);
                    writerLockHeld = true;
                }

                _readerCount++;
                writerLockHeld = false;
                return new Releaser(this, isRead: true);
            }
            catch
            {
                if (writerLockHeld)
                    _writeLock.Release();

                throw;
            }
            finally
            {
                _readerMutex.Release();
            }
        }

        public async Task<Releaser> EnterWriteAsync(CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            return new Releaser(this, isRead: false);
        }

        private void ExitRead()
        {
            _readerMutex.Wait();
            try
            {
                _readerCount--;
                if (_readerCount == 0)
                    _writeLock.Release();
            }
            finally
            {
                _readerMutex.Release();
            }
        }

        private void ExitWrite() => _writeLock.Release();

        internal struct Releaser : IDisposable
        {
            private readonly AsyncReadWriteGate? _owner;
            private readonly bool _isRead;

            public Releaser(AsyncReadWriteGate owner, bool isRead)
            {
                _owner = owner;
                _isRead = isRead;
            }

            public void Dispose()
            {
                if (_owner == null)
                    return;

                if (_isRead)
                    _owner.ExitRead();
                else
                    _owner.ExitWrite();
            }
        }
    }
}
