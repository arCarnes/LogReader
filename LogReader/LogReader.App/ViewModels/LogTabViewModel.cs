namespace LogReader.App.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogReader.App.Helpers;
using LogReader.App.Services;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;

public partial class LogTabViewModel : ObservableObject, IDisposable, IFileSessionClient
{
    private const int ScrollPositionViewportRefreshIntervalMs = 33;
    private const int SmallScrollPositionViewportRefreshIntervalMs = 16;
    private const int WarmSessionResumePollingMs = 250;

    public sealed partial class EncodingOptionItem : ObservableObject
    {
        public FileEncoding Value { get; init; }

        [ObservableProperty]
        private string _label = string.Empty;
    }

    private readonly FileSessionRegistry _sessionRegistry;
    private readonly bool _ownsSessionRegistry;
    private readonly LogViewportService _viewportService;
    private readonly LogFilterSession _filterSession = new();
    private readonly SemaphoreSlim _filterMutationGate = new(1, 1);
    private readonly ContextUiDispatcher _uiDispatcher;
    private readonly BulkObservableCollection<LogLineViewModel> _visibleLines = new();
    private readonly object _scrollPositionRefreshGate = new();
    private FileEncoding _lastResolvedAutoEncoding = FileEncoding.Utf8;
    private string _lastResolvedAutoEncodingStatusText = "Auto -> UTF-8 (fallback)";
    private AppSettings _settings;
    private int _viewportRefreshToken;
    private int? _queuedScrollPositionRefreshStartLine;
    private TaskCompletionSource? _scrollPositionRefreshDrainCompletion;
    private long _lastScrollPositionViewportRefreshStart;
    private bool _lastScrollWasSmall;
    private FileSessionLease _sessionLease;
    private FileSession _session;
    private long _filterMutationVersion;
    private long _autoScrollGeneration;
    private int _isDisposed;
    private int _shutdownStarted;
    private int _tailPollingIntervalMs = WarmSessionResumePollingMs;
    private bool _tailWhileHidden;
    private bool _viewportRefreshPending;
    private long _visibilityRevision;
    private long _deferredViewportRefreshRevision;

    internal event EventHandler? FilterSnapshotInvalidated;

    [ObservableProperty]
    private FileEncoding _encoding;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayStatusText))]
    [NotifyPropertyChangedFor(nameof(StatusFilePath))]
    private string _statusText = "Ready";

    [ObservableProperty]
    private bool _autoScrollEnabled = true;

    [ObservableProperty]
    private bool _isPinned;

    [ObservableProperty]
    private bool _isVisible = true;

    [ObservableProperty]
    private DateTime _lastVisibleAtUtc = DateTime.UtcNow;

    [ObservableProperty]
    private DateTime _lastHiddenAtUtc = DateTime.MinValue;

    [ObservableProperty]
    private int _navigateToLineNumber = -1;

    private int _scrollPosition;

    [ObservableProperty]
    private double _horizontalContentMinWidth;

    private string _fileId;
    private readonly string? _scopeDashboardId;

    public LogTabViewModel(
        string fileId,
        string filePath,
        ILogReaderService logReader,
        IFileTailService tailService,
        IEncodingDetectionService encodingDetectionService,
        AppSettings settings,
        bool skipInitialEncodingResolution = false)
        : this(
            fileId,
            filePath,
            logReader,
            tailService,
            encodingDetectionService,
            settings,
            skipInitialEncodingResolution,
            null,
            FileEncoding.Auto,
            null,
            null,
            new LogViewportCapacity())
    {
    }

    internal LogTabViewModel(
        string fileId,
        string filePath,
        ILogReaderService logReader,
        IFileTailService tailService,
        IEncodingDetectionService encodingDetectionService,
        AppSettings settings,
        bool skipInitialEncodingResolution,
        FileSessionRegistry? sessionRegistry,
        FileEncoding initialEncoding,
        string? scopeDashboardId,
        IUiDispatcher? uiDispatcher = null,
        LogViewportCapacity? viewportCapacity = null)
        : this(fileId, filePath, settings, skipInitialEncodingResolution,
            sessionRegistry ?? new FileSessionRegistry(logReader, tailService, encodingDetectionService, uiDispatcher),
            initialEncoding, scopeDashboardId, uiDispatcher, viewportCapacity, ownsSessionRegistry: sessionRegistry == null)
    {
    }

    internal LogTabViewModel(string fileId, string filePath, AppSettings settings, bool skipInitialEncodingResolution,
        FileSessionRegistry sessionRegistry, FileEncoding initialEncoding, string? scopeDashboardId, IUiDispatcher? uiDispatcher = null,
        LogViewportCapacity? viewportCapacity = null,
        ISearchService? searchService = null, bool ownsSessionRegistry = false)
    {
        _fileId = fileId;
        _scopeDashboardId = scopeDashboardId;
        FilePath = filePath;
        _settings = settings;
        _searchService = searchService;
        var fallbackDispatcher = uiDispatcher ?? WpfUiDispatcher.Instance;
        _uiDispatcher = new ContextUiDispatcher(fallbackDispatcher);
        _ownsSessionRegistry = ownsSessionRegistry;
        _sessionRegistry = sessionRegistry;
        _encoding = initialEncoding;
        _viewportService = new LogViewportService(this, _filterSession, viewportCapacity ?? new LogViewportCapacity());
        AutoEncodingOption = new EncodingOptionItem { Value = FileEncoding.Auto, Label = "Auto (UTF-8)" };
        EncodingOptions = new[]
        {
            AutoEncodingOption,
            new EncodingOptionItem { Value = FileEncoding.Utf8, Label = "UTF-8" },
            new EncodingOptionItem { Value = FileEncoding.Utf16, Label = "UTF-16" },
            new EncodingOptionItem { Value = FileEncoding.Utf16Be, Label = "UTF-16 BE" },
            new EncodingOptionItem { Value = FileEncoding.Ansi, Label = "ANSI" }
        };

        _sessionLease = _sessionRegistry.Acquire(FilePath, initialEncoding, ScopeDashboardId);
        _session = _sessionLease.Session;
        AttachToSession(_session, skipInitialEncodingResolution, raiseSessionSnapshot: true);
    }

    internal bool IsShuttingDown => Volatile.Read(ref _shutdownStarted) != 0;

    internal bool IsShutdownOrDisposed => IsShuttingDown || Volatile.Read(ref _isDisposed) != 0 || _session.IsShutdownOrDisposed;

    internal AppSettings CurrentSettings => _settings;

    internal string? ActiveFilterStatusText => _filterSession.ActiveFilterStatusText;

    internal bool HasNoLineIndex => _session.HasNoLineIndex;

    internal FileSession ActiveSession => _session;

    bool IFileSessionClient.IsSessionClientDisposed => IsShutdownOrDisposed;

    bool IFileSessionClient.IsSessionClientVisible => IsVisible;

    string? IFileSessionClient.DashboardScopeId => ScopeDashboardId;

    int? IFileSessionClient.TailPollingIntervalMs => IsVisible || _tailWhileHidden ? _tailPollingIntervalMs : null;

    public string TabInstanceId { get; } = Guid.NewGuid().ToString("N");

    public string FileId
    {
        get => _fileId;
        private set => SetProperty(ref _fileId, value);
    }

    public string FilePath { get; }

    public string? ScopeDashboardId => _scopeDashboardId;

    public bool IsAdHocScope => string.IsNullOrEmpty(ScopeDashboardId);

    [ObservableProperty]
    private string _closeWaitReason = string.Empty;

    public string FileName => Path.GetFileName(FilePath);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string? _customDisplayName;

    public string DisplayName => LogReader.Core.LogFileDisplayName.Resolve(CustomDisplayName, FilePath, FileId);


    public FileEncoding EffectiveEncoding => _session.EffectiveEncoding;

    public string EncodingStatusText => _session.EncodingStatusText;

    public int TotalLines
    {
        get => _session.TotalLines;
        set => _session.SetTotalLinesForTesting(value);
    }

    public long? FileSizeBytes => _session.FileSizeBytes;

    public DateTime? LastModifiedLocal => _session.LastModifiedLocal;

    public bool IsLoading => _session.IsLoading;

    public bool HasLoadError => _session.HasLoadError;

    public bool IsSuspended => _session.IsSuspended;

    public bool IsAutomaticReloadPaused => _session.IsAutomaticReloadPaused;

    public string DisplayStatusText => IsAutomaticReloadPaused
        ? _session.AutomaticReloadStatusText ?? StatusText
        : StatusText;

    public string StatusFilePath => DisplayStatusText.Contains(FilePath, StringComparison.OrdinalIgnoreCase)
        ? string.Empty
        : FilePath;

    public string? AutomaticReloadFailureDetail => _session.AutomaticReloadFailureDetail;

    public bool IsFileMissing => _session.IsFileMissing;

    public ObservableCollection<LogLineViewModel> VisibleLines => _visibleLines;

    private EncodingOptionItem AutoEncodingOption { get; }

    public IReadOnlyList<EncodingOptionItem> EncodingOptions { get; }

    public string SelectedEncodingDisplayLabel => Encoding == FileEncoding.Auto
        ? $"Auto ({EncodingHelper.GetEncodingDisplayName(_lastResolvedAutoEncoding)})"
        : EncodingHelper.GetEncodingDisplayName(Encoding);

    public int ViewportLineCount => _viewportService.ViewportLineCount;

    internal int ViewportStartLine => _viewportService.ViewportStartLine;

    internal int ViewportRefreshToken
    {
        get => _viewportRefreshToken;
        private set => SetProperty(ref _viewportRefreshToken, value);
    }

    public bool IsFilterActive => _filterSession.IsActive;

    public int FilteredLineCount => _filterSession.FilteredLineCount;

    public int DisplayLineCount => IsFilterActive ? _filterSession.DisplayLineCount : TotalLines;

    public int MaxScrollPosition => Math.Max(0, DisplayLineCount - _viewportService.ViewportLineCount);

    public int ScrollPosition
    {
        get => _scrollPosition;
        internal set
        {
            if (SetProperty(ref _scrollPosition, value))
                OnPropertyChanged(nameof(ScrollBarValue));
        }
    }

    public int ScrollBarValue => ScrollPosition;

    public int ScrollBarMaximum => UsesByteNavigation ? LogViewportService.ByteScrollMaximum : MaxScrollPosition;

    public int ScrollBarViewportSize => UsesByteNavigation ? 0 : ViewportLineCount;

    internal int SearchContentVersion => _session.SearchContentVersion;

    internal FileGenerationToken CurrentGenerationToken => _session.CurrentGenerationToken;

    public void UpdateSettings(AppSettings settings) => _settings = settings;

    internal void UpdateFileId(string fileId) => FileId = fileId;

    internal void UpdateViewportLineCount(int count)
        => _viewportService.UpdateViewportLineCount(count);

    internal Task<bool> SynchronizeViewportCapacityAsync()
        => _viewportService.SynchronizeViewportCapacityAsync();

    internal void GrowHorizontalContentMinWidth(double observedWidth)
    {
        if (double.IsNaN(observedWidth) ||
            double.IsInfinity(observedWidth) ||
            observedWidth <= HorizontalContentMinWidth)
        {
            return;
        }

        HorizontalContentMinWidth = observedWidth;
    }

    internal void ResetHorizontalContentMinWidth()
        => HorizontalContentMinWidth = 0;

    public Task<bool> RefreshViewportAsync()
        => _viewportService.RefreshViewportAsync();

    public async Task LoadAsync()
    {
        if (IsShutdownOrDisposed)
            return;

        ResetHorizontalContentMinWidth();
        var session = _session;
        var canReuseWarmSession = !HasLoadError && !IsLoading && session.HasReadableFile;
        if (canReuseWarmSession)
        {
            await session.ResumeTailingWithCatchUpAsync(WarmSessionResumePollingMs);
        }
        else
        {
            await SetStatusTextAsync(UsesByteNavigation ? "Opening log…" :
                Encoding == FileEncoding.Auto ? "Detecting encoding..." : "Building index...").ConfigureAwait(false);
            if (!IsAdHocScope || _interactiveContent)
                await session.EnsureInteractiveLoadAsync();
            else
                await session.LoadAsync();
        }

        if (IsShutdownOrDisposed || !ReferenceEquals(session, _session))
            return;

        if (HasLoadError)
        {
            if (!string.IsNullOrWhiteSpace(_session.LastErrorMessage))
                await SetStatusTextAsync($"Error: {_session.LastErrorMessage}").ConfigureAwait(false);
            return;
        }

        if (session.UsesByteNavigation)
        {
            await InvokeOnUiAsync(async () =>
            {
                if (_openingByteViewport is { } opening)
                {
                    await opening;
                    if (ReferenceEquals(_openingByteViewport, opening))
                        _openingByteViewport = null;
                }
                if (!ShowViewportContent)
                    await RefreshVisibleByteViewportAsync();
            }).ConfigureAwait(false);
            return;
        }

        var initialStart = IsFilterActive
            ? 0
            : Math.Max(0, TotalLines - _viewportService.ViewportLineCount);
        if (!IsAdHocScope || _interactiveContent)
            await LoadOrDeferDashboardViewportAsync(initialStart).ConfigureAwait(false);
        else
            await LoadViewportAsync(initialStart, _viewportService.ViewportLineCount).ConfigureAwait(false);
        await SetStatusTextAsync(
            IsFilterActive
                ? _filterSession.ActiveFilterStatusText ?? BuildActiveFilterFallbackStatusText()
                : $"{TotalLines:N0} lines").ConfigureAwait(false);
    }

    internal async Task AwaitDashboardLoadAsync(Task load, CancellationToken ct, Func<bool>? supersededByRollover = null)
    {
        ObserveBackgroundTask(load);
        using var cancellation = ct.Register(BeginShutdown);
        try { await load.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Rollover opens a different path. The registry still owns cleanup of the old session.
            // For transitions that may reopen this path, drain when no other scope owns the session.
            if (supersededByRollover?.Invoke() != true && !_session.HasAttachedClients)
                await load;
            throw;
        }
    }

    internal RecentTabState CaptureRecentState()
    {
        if ((_restoringDashboardContent || HasLoadError) && UnrestoredRecentState is { } saved)
        {
            return new RecentTabState
            {
                RequestedEncoding = saved.RequestedEncoding,
                IsPinned = IsPinned,
                ViewportStartLine = saved.ViewportStartLine,
                ByteAnchor = saved.ByteAnchor,
                NavigateToLineNumber = saved.NavigateToLineNumber,
                FilterSnapshot = saved.FilterSnapshot
            };
        }

        return new RecentTabState
        {
            RequestedEncoding = Encoding,
            IsPinned = IsPinned,
            ViewportStartLine = ViewportStartLine,
            ByteAnchor = UsesByteNavigation ? CaptureByteAnchor() : null,
            NavigateToLineNumber = NavigateToLineNumber,
            FilterSnapshot = _filterSession.CaptureSnapshot()
        };
    }

    internal LogFilterSession.FilterSnapshot? CaptureActiveFilterSnapshot()
        => _filterSession.CaptureSnapshot();

    internal async Task RestoreRecentStateAsync(RecentTabState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (UsesByteNavigation)
        {
            if (state.FilterSnapshot != null && !await RestoreFilterSnapshotAsync(state.FilterSnapshot, ct, state.ByteAnchor))
                return;
            await InvokeOnUiAsync(async () =>
            {
                ct.ThrowIfCancellationRequested();
                SetNavigateTargetLine(state.NavigateToLineNumber);
                if (state.FilterSnapshot == null)
                {
                    _pendingBytePosition = state.ByteAnchor is { } anchor ? new(Anchor: anchor) : null;
                    await RefreshVisibleByteViewportAsync(ct);
                }
            });
            return;
        }

        if (state.FilterSnapshot != null)
            await TryCommitFilterSnapshotAsync(state.FilterSnapshot, ct);

        var restoreViewportStart = AutoScrollEnabled
            ? Math.Max(0, DisplayLineCount - _viewportService.ViewportLineCount)
            : state.ViewportStartLine;
        if (!IsAdHocScope || _interactiveContent)
            await LoadOrDeferDashboardViewportAsync(restoreViewportStart, ct);
        else
            await LoadViewportAsync(restoreViewportStart, _viewportService.ViewportLineCount, ct);
        ct.ThrowIfCancellationRequested();
        if (IsShutdownOrDisposed)
            return;
        SetNavigateTargetLine(state.NavigateToLineNumber);
        StatusText = IsFilterActive
            ? _filterSession.ActiveFilterStatusText ?? BuildActiveFilterFallbackStatusText()
            : $"{TotalLines:N0} lines";
    }

    public Task<bool> LoadViewportAsync(int startLine, int count, CancellationToken ct = default)
        => _viewportService.LoadViewportAsync(startLine, count, ct);

    internal readonly record struct AutomaticViewportGuard(long Generation);

    internal AutomaticViewportGuard? CaptureAutomaticViewportGuard()
        => IsVisible && AutoScrollEnabled && !IsShutdownOrDisposed ? new(_autoScrollGeneration) : null;

    internal bool IsAutomaticViewportGuardValid(AutomaticViewportGuard? guard)
        => !IsShutdownOrDisposed && (guard == null || IsVisible &&
            AutoScrollEnabled && guard.Value.Generation == _autoScrollGeneration);

    internal Task<bool> LoadAutomaticViewportAsync(int startLine, int count, AutomaticViewportGuard guard, CancellationToken ct = default)
        => _viewportService.LoadViewportAsync(startLine, count, ct, guard);

    partial void OnAutoScrollEnabledChanged(bool value)
    {
        _autoScrollGeneration++;
        if (value)
        {
            CancelQueuedScrollPositionRefresh();
            ScrollPosition = ViewportStartLine;
        }

        OnPropertyChanged(nameof(ScrollBarValue));
    }

    internal void RaiseViewportPropertiesChanged()
    {
        OnPropertyChanged(nameof(ViewportLineCount));
        RaiseScrollMetricsChanged();
    }

    internal void RequestViewportRefresh()
        => ViewportRefreshToken++;

    internal Task RequestScrollTo(int startLine)
    {
        if (IsShutdownOrDisposed || AutoScrollEnabled)
            return Task.CompletedTask;

        if (UsesByteNavigation)
            return _viewportService.SeekByteFractionAsync(startLine);

        var clampedStartLine = Math.Max(0, Math.Min(MaxScrollPosition, startLine));
        ScrollPosition = clampedStartLine;
        return QueueScrollPositionRefresh(clampedStartLine);
    }

    internal Task RequestScrollBy(int lineDelta)
        => UsesByteNavigation ? AutoScrollEnabled ? Task.CompletedTask : _viewportService.StepByteRowsAsync(lineDelta)
            : RequestScrollTo(ScrollPosition + lineDelta);

    private Task QueueScrollPositionRefresh(int startLine)
    {
        TaskCompletionSource? completionToStart = null;
        Task completionTask;
        lock (_scrollPositionRefreshGate)
        {
            if (IsShutdownOrDisposed || AutoScrollEnabled)
                return Task.CompletedTask;

            _queuedScrollPositionRefreshStartLine = startLine;
            _viewportService.CancelPendingNavigation();
            if (_scrollPositionRefreshDrainCompletion == null)
            {
                _scrollPositionRefreshDrainCompletion = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                completionToStart = _scrollPositionRefreshDrainCompletion;
            }

            completionTask = _scrollPositionRefreshDrainCompletion.Task;
        }

        if (completionToStart != null)
        {
            ObserveBackgroundTask(completionToStart.Task);
            _ = DrainQueuedScrollPositionRefreshesAsync(completionToStart);
        }

        return completionTask;
    }

    private void CancelQueuedScrollPositionRefresh()
    {
        lock (_scrollPositionRefreshGate)
        {
            _queuedScrollPositionRefreshStartLine = null;
            _viewportService.CancelPendingNavigation();
        }
    }

    private async Task DrainQueuedScrollPositionRefreshesAsync(TaskCompletionSource completion)
    {
        try
        {
            while (true)
            {
                TimeSpan refreshDelay;
                lock (_scrollPositionRefreshGate)
                {
                    if (_queuedScrollPositionRefreshStartLine == null ||
                        IsShutdownOrDisposed ||
                        AutoScrollEnabled)
                    {
                        if (ReferenceEquals(_scrollPositionRefreshDrainCompletion, completion))
                            _scrollPositionRefreshDrainCompletion = null;

                        completion.TrySetResult();
                        return;
                    }

                    refreshDelay = GetScrollRefreshDelay(_queuedScrollPositionRefreshStartLine.Value);
                }

                if (refreshDelay > TimeSpan.Zero)
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, refreshDelay.TotalMilliseconds))).ConfigureAwait(false);

                Task? navigationTask = null;
                await InvokeOnUiAsync(() =>
                {
                    lock (_scrollPositionRefreshGate)
                    {
                        if (_queuedScrollPositionRefreshStartLine == null ||
                            IsShutdownOrDisposed ||
                            AutoScrollEnabled)
                        {
                            return;
                        }

                        var startLine = _queuedScrollPositionRefreshStartLine.Value;
                        // The target can change while the dispatcher or timer is pending.
                        if (GetScrollRefreshDelay(startLine) > TimeSpan.Zero)
                            return;

                        _queuedScrollPositionRefreshStartLine = null;
                        _lastScrollWasSmall = IsSmallScroll(startLine);
                        _lastScrollPositionViewportRefreshStart = Stopwatch.GetTimestamp();
                        navigationTask = _viewportService.ScrollToLineAsync(startLine);
                    }
                }).ConfigureAwait(false);

                if (navigationTask == null)
                    continue;

                await navigationTask.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            lock (_scrollPositionRefreshGate)
            {
                if (ReferenceEquals(_scrollPositionRefreshDrainCompletion, completion))
                {
                    _queuedScrollPositionRefreshStartLine = null;
                    _scrollPositionRefreshDrainCompletion = null;
                }
            }

            completion.TrySetException(ex);
        }
    }

    private bool IsSmallScroll(int startLine)
        => Math.Abs(startLine - ViewportStartLine) <= LogViewportService.InPlaceScrollShiftThreshold;

    private TimeSpan GetScrollRefreshDelay(int startLine)
    {
        if (_lastScrollPositionViewportRefreshStart == 0)
            return TimeSpan.Zero;

        var interval = IsSmallScroll(startLine) ? SmallScrollPositionViewportRefreshIntervalMs
            : _lastScrollWasSmall ? 0 : ScrollPositionViewportRefreshIntervalMs;
        return TimeSpan.FromMilliseconds(interval) - Stopwatch.GetElapsedTime(_lastScrollPositionViewportRefreshStart);
    }

    [RelayCommand(CanExecute = nameof(CanNavigateViewport))]
    private async Task JumpToTop()
    {
        CancelQueuedScrollPositionRefresh();
        if (UsesByteNavigation)
        {
            await _viewportService.JumpToByteBoundaryAsync(end: false);
            return;
        }
        if (await _viewportService.JumpToTopAsync())
            SetNavigateTargetLine(VisibleLines.FirstOrDefault()?.LineNumber ?? (IsFilterActive ? -1 : 1));
    }

    [RelayCommand(CanExecute = nameof(CanNavigateViewport))]
    private async Task JumpToBottom()
    {
        CancelQueuedScrollPositionRefresh();
        if (UsesByteNavigation)
        {
            await _viewportService.JumpToByteBoundaryAsync(end: true);
            return;
        }
        if (await _viewportService.JumpToBottomAsync())
            SetNavigateTargetLine(VisibleLines.LastOrDefault()?.LineNumber ?? (IsFilterActive ? -1 : TotalLines));
    }

    [RelayCommand]
    private Task RetryAutomaticTailing()
        => _session.RetryAutomaticTailingAsync();

    public Task NavigateToLineAsync(int lineNumber)
    {
        if (!CanNavigateViewport)
            return Task.CompletedTask;
        CancelQueuedScrollPositionRefresh();
        return UsesByteNavigation ? _viewportService.NavigateToByteLineAsync(lineNumber) :
            _viewportService.NavigateToLineAsync(lineNumber);
    }

    internal void CancelPendingLineNavigation() => _viewportService.CancelPendingNavigation();

    partial void OnEncodingChanged(FileEncoding value)
    {
        if (IsShutdownOrDisposed)
            return;

        ResetSelection();
        ObserveBackgroundTask(ApplyEncodingChangeAsync(value));
    }

    private async Task ApplyEncodingChangeAsync(FileEncoding value)
    {
        var clearedFilter = false;
        var shouldReload = false;
        FileSessionLease? previewLease = null;
        await _filterMutationGate.WaitAsync();
        try
        {
            if (IsShutdownOrDisposed || Encoding != value)
                return;

            if (IsFilterActive)
            {
                _filterSession.Clear();
                Interlocked.Increment(ref _filterMutationVersion);
                clearedFilter = true;
            }

            shouldReload = _session.HasReadableFile || _session.IsLoading || _encodingReloadPreviewLease != null ||
                (IsAdHocScope && _interactiveContent && _session.HasLoadError);
            var skipInitialEncodingResolution = shouldReload && value == FileEncoding.Auto;
            EncodingHelper.EncodingDecision? pendingAutoEncodingDecision = skipInitialEncodingResolution
                ? new EncodingHelper.EncodingDecision(
                    FileEncoding.Auto,
                    _lastResolvedAutoEncoding,
                    _lastResolvedAutoEncodingStatusText)
                : null;
            RebindSession(value, skipInitialEncodingResolution, raiseSessionSnapshot: !shouldReload, pendingAutoEncodingDecision);
            if (shouldReload && !UsesByteNavigation && IsAdHocScope && _interactiveContent)
            {
                previewLease = _sessionLease;
                BeginEncodingReloadPreview(previewLease);
            }
        }
        finally
        {
            _filterMutationGate.Release();
        }

        if (clearedFilter)
        {
            ResetHorizontalContentMinWidth();
            RaiseFilterPropertiesChanged();
            FilterSnapshotInvalidated?.Invoke(this, EventArgs.Empty);
        }

        OnPropertyChanged(nameof(EffectiveEncoding));
        OnPropertyChanged(nameof(SearchContentVersion));
        OnPropertyChanged(nameof(CurrentGenerationToken));
        OnPropertyChanged(nameof(SelectedEncodingDisplayLabel));

        if (!shouldReload)
            return;

        if (UsesByteNavigation)
            await LoadAsync();
        else
            await ReloadSessionAfterEncodingChangeAsync(previewLease);
    }

    public void OnBecameVisible()
        => OnBecameVisible(resumeTailing: true);

    internal void OnBecameVisible(bool resumeTailing)
    {
        if (IsShutdownOrDisposed)
            return;

        IsVisible = true;
        LastVisibleAtUtc = DateTime.UtcNow;
        if (resumeTailing)
            _session.ResumeTailing();
        if (_viewportRefreshPending)
            ObserveBackgroundTask(RefreshDeferredViewportAsync());
    }

    public void OnBecameHidden()
        => OnBecameHidden(suspendTailing: true);

    internal void OnBecameHidden(bool suspendTailing)
    {
        if (IsShutdownOrDisposed)
            return;

        if (!IsVisible)
            return;

        IsVisible = false;
        _visibilityRevision++;
        _autoScrollGeneration++;
        _viewportRefreshPending = true;
        _viewportService.DeferViewportUpdates();
        LastHiddenAtUtc = DateTime.UtcNow;
        if (suspendTailing)
            _session.SuspendTailingIfNoVisibleClients();
    }

    public void SuspendTailing()
    {
        if (IsVisible)
            _session.SuspendTailing();
        else
            _session.SuspendTailingIfNoVisibleClients();
    }

    public void ResumeTailing()
        => _session.ResumeTailing();

    public void ApplyVisibleTailingMode(int pollingIntervalMs)
    {
        _tailPollingIntervalMs = Math.Max(100, pollingIntervalMs);
        _session.ApplyVisibleTailingMode(pollingIntervalMs);
    }

    internal void SetTailingPolicy(int pollingIntervalMs, bool tailWhileHidden)
    {
        _tailPollingIntervalMs = Math.Max(100, pollingIntervalMs);
        _tailWhileHidden = tailWhileHidden;
    }

    private Task LoadOrDeferDashboardViewportAsync(int startLine, CancellationToken ct = default)
        => InvokeOnUiAsync(async () =>
        {
            if (IsShutdownOrDisposed)
                return;

            ct.ThrowIfCancellationRequested();
            if (IsVisible)
                await LoadViewportAsync(startLine, ViewportLineCount, ct);
            else
            {
                _viewportService.DeferViewportPosition(startLine);
                _viewportRefreshPending = true;
            }
        });

    private Task RefreshDeferredViewportAsync()
        => InvokeOnUiAsync(async () =>
        {
            if (IsShutdownOrDisposed || !IsVisible)
                return;

            _viewportRefreshPending = true;
            var visibilityRevision = _visibilityRevision;
            var refreshRevision = ++_deferredViewportRefreshRevision;
            if (!AutoScrollEnabled)
                await _viewportService.WaitForPendingNavigationAsync();
            if (IsShutdownOrDisposed || !IsVisible || _visibilityRevision != visibilityRevision ||
                _deferredViewportRefreshRevision != refreshRevision)
                return;

            if (UsesByteNavigation)
            {
                if (_viewportRefreshPending)
                    await RefreshVisibleByteViewportAsync();
                return;
            }

            var startLine = AutoScrollEnabled ? Math.Max(0, DisplayLineCount - ViewportLineCount) : ViewportStartLine;
            var applied = await _viewportService.LoadViewportAsync(startLine, ViewportLineCount,
                automaticGuard: CaptureAutomaticViewportGuard(), forceFullRead: true).ConfigureAwait(false);
            await InvokeOnUiAsync(() =>
            {
                if (applied && !IsShutdownOrDisposed && IsVisible && _visibilityRevision == visibilityRevision &&
                    _deferredViewportRefreshRevision == refreshRevision)
                    _viewportRefreshPending = false;
            }).ConfigureAwait(false);
        });

    private bool DeferViewportRefreshIfHidden()
    {
        if (IsVisible)
            return false;

        _viewportRefreshPending = true;
        return true;
    }

    public async Task ApplyFilterAsync(
        IReadOnlyList<int> matchingLineNumbers,
        string statusText,
        SearchRequest? filterRequest = null,
        bool hasParseableTimestamps = false,
        FilterLineSetMode lineSetMode = FilterLineSetMode.IncludeMatching)
    {
        ResetHorizontalContentMinWidth();
        await _filterMutationGate.WaitAsync();
        try
        {
            _filterSession.ApplyFilter(
                matchingLineNumbers,
                statusText,
                filterRequest,
                hasParseableTimestamps,
                TotalLines,
                lineSetMode);
            Interlocked.Increment(ref _filterMutationVersion);
        }
        finally
        {
            _filterMutationGate.Release();
        }

        RaiseFilterPropertiesChanged();
        await InvokeOnUiAsync(ResetSelection);
        await RefreshCommittedFilterAsync();
    }

    internal async Task<bool> TryCommitFilterSnapshotAsync(
        LogFilterSession.FilterSnapshot snapshot,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (UsesByteNavigation)
            return await TryCommitByteFilterSnapshotAsync(snapshot, ct).ConfigureAwait(false);

        var committed = false;
        var mutated = false;
        ExceptionDispatchInfo? commitError = null;
        await _filterMutationGate.WaitAsync(ct);
        try
        {
            var evaluatedThroughLine = Math.Max(
                0,
                snapshot.LastEvaluatedLine ??
                snapshot.TotalLinesAtSnapshot ??
                TotalLines);
            if (evaluatedThroughLine > TotalLines)
                await _session.UpdateLineIndexAsync(ct);

            var hasOutOfBoundaryMatch = snapshot.MatchingLineNumbers.Any(line => line > evaluatedThroughLine);
            if (!hasOutOfBoundaryMatch &&
                evaluatedThroughLine <= TotalLines &&
                IsFilterSnapshotCompatible(snapshot))
            {
                var priorSnapshot = _filterSession.CaptureSnapshot();
                try
                {
                    ResetHorizontalContentMinWidth();
                    _filterSession.RestoreSnapshot(LogFilterSession.CloneSnapshot(snapshot), TotalLines);
                    mutated = true;

                    var catchUpLineCount = TotalLines;
                    if (catchUpLineCount > evaluatedThroughLine)
                    {
                        var filterUpdate = await ProcessFilterThroughLineAsync(catchUpLineCount, ct);
                        if (filterUpdate == null)
                            throw new IOException("The filter could not catch up to the current file contents.");
                        if (filterUpdate.EvaluatedThroughLine < catchUpLineCount &&
                            !filterUpdate.IsEvaluationPaused)
                            throw new IOException("The filter could not read all appended file contents.");
                    }

                    if (IsFilterSnapshotCompatible(snapshot))
                    {
                        committed = true;
                    }
                    else
                    {
                        RestorePriorFilterAfterRejectedCommit(priorSnapshot);
                    }
                }
                catch (Exception ex)
                {
                    RestorePriorFilterAfterRejectedCommit(priorSnapshot);
                    commitError = ExceptionDispatchInfo.Capture(ex);
                }
            }
        }
        finally
        {
            if (mutated)
            {
                Interlocked.Increment(ref _filterMutationVersion);
            }

            _filterMutationGate.Release();
        }

        if (mutated)
            RaiseFilterPropertiesChanged();

        commitError?.Throw();

        if (committed)
            await InvokeOnUiAsync(ResetSelection);

        return committed;
    }

    internal bool IsGenerationCompatible(FileScanGenerationEvidence generationEvidence)
    {
        if (generationEvidence.Correlation == FileGenerationCorrelation.Stale)
            return false;

        return !generationEvidence.Token.IsKnown ||
               !CurrentGenerationToken.IsKnown ||
               generationEvidence.Token == CurrentGenerationToken;
    }

    internal bool IsFilterSnapshotCompatible(LogFilterSession.FilterSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (UsesByteNavigation)
            return IsByteFilterSnapshotCompatible(snapshot);

        if (!IsGenerationCompatible(snapshot.GenerationEvidence) ||
            snapshot.EvaluatedEncoding != FileEncoding.Auto &&
            snapshot.EvaluatedEncoding != EffectiveEncoding)
        {
            return false;
        }

        return !string.Equals(snapshot.CorrelatedTabInstanceId, TabInstanceId, StringComparison.Ordinal) ||
               snapshot.CorrelatedSearchContentVersion == SearchContentVersion;
    }

    internal async Task<bool> RestoreFilterSnapshotAsync(LogFilterSession.FilterSnapshot snapshot, CancellationToken ct = default,
        RecentByteAnchor? restoreAnchor = null)
    {
        if (UsesByteNavigation)
        {
            var restoreVersion = Volatile.Read(ref _filterMutationVersion);
            if (!IsByteFilterSnapshotCompatible(snapshot))
            {
                var rebuilt = await RebuildSavedByteFilterAsync(snapshot, ct);
                if (rebuilt == null)
                    return false;
                snapshot = rebuilt;
            }
            if (!await TryCommitByteFilterSnapshotAsync(snapshot, ct, restoreVersion, restoreAnchor))
                return false;
        }
        else if (!await TryCommitFilterSnapshotAsync(snapshot, ct))
            return false;

        await RefreshCommittedFilterAsync(ct);
        return true;
    }

    internal async Task RefreshCommittedFilterAsync(CancellationToken ct = default)
    {
        if (!IsFilterActive)
            return;

        if (UsesByteNavigation)
        {
            await InvokeOnUiAsync<Task<bool>>(() => RefreshVisibleByteViewportAsync(ct)).Unwrap();
            return;
        }

        ResetHorizontalContentMinWidth();

        var filterViewportStartLine = AutoScrollEnabled
            ? Math.Max(0, DisplayLineCount - _viewportService.ViewportLineCount)
            : 0;
        if (!IsAdHocScope || _interactiveContent)
        {
            await LoadOrDeferDashboardViewportAsync(filterViewportStartLine, ct);
            ct.ThrowIfCancellationRequested();
            await InvokeOnUiAsync(() =>
            {
                if (!IsShutdownOrDisposed)
                    SetNavigateTargetLine(_filterSession.GetDisplayLineNumberAt(ViewportStartLine) ?? -1);
            });
        }
        else
        {
            var viewportApplied = await LoadViewportAsync(filterViewportStartLine, _viewportService.ViewportLineCount, ct);
            if (viewportApplied)
                SetNavigateTargetLine(VisibleLines.FirstOrDefault()?.LineNumber ?? -1);
        }

        StatusText = IsFilterActive
            ? _filterSession.ActiveFilterStatusText ?? BuildActiveFilterFallbackStatusText()
            : $"{TotalLines:N0} lines";
    }

    private void RestorePriorFilterAfterRejectedCommit(LogFilterSession.FilterSnapshot? priorSnapshot)
    {
        if (priorSnapshot != null && IsFilterSnapshotCompatible(priorSnapshot))
            _filterSession.RestoreSnapshot(priorSnapshot, TotalLines);
        else
            _filterSession.Clear();
    }

    public Task ClearFilterAsync()
        => ClearFilterCoreAsync(requireIncompatibleSnapshot: false);

    private async Task ClearFilterCoreAsync(bool requireIncompatibleSnapshot)
    {
        var cleared = false;
        long publicationVersion = 0;
        await _filterMutationGate.WaitAsync();
        try
        {
            if (IsFilterActive || !requireIncompatibleSnapshot && IsAwaitingByteFilter)
            {
                if (requireIncompatibleSnapshot)
                {
                    var activeSnapshot = _filterSession.CaptureSnapshot();
                    if (activeSnapshot == null || IsFilterSnapshotCompatible(activeSnapshot))
                        return;
                }

                _filterSession.Clear();
                publicationVersion = Interlocked.Increment(ref _filterMutationVersion);
                cleared = true;
            }
        }
        finally
        {
            _filterMutationGate.Release();
        }

        if (!cleared)
            return;

        await InvokeOnUiAsync(async () =>
        {
            if (IsShutdownOrDisposed || Volatile.Read(ref _filterMutationVersion) != publicationVersion)
                return;

            ResetHorizontalContentMinWidth();
            ResetSelection();
            RaiseFilterPropertiesChanged();
            if (requireIncompatibleSnapshot)
                FilterSnapshotInvalidated?.Invoke(this, EventArgs.Empty);

            if (UsesByteNavigation)
            {
                if (!requireIncompatibleSnapshot && IsAwaitingByteFilter)
                {
                    UnrestoredRecentState = null;
                    SetDashboardContentRestoring(false);
                    OnPropertyChanged(nameof(PreviewStatusText));
                }
                _pendingBytePosition = !requireIncompatibleSnapshot && _unfilteredBytePosition is { } saved &&
                    _session.ReadableSnapshot is { } current && current.HasSameSourceAs(saved.Snapshot)
                    ? new(Offset: saved.Offset) : null;
                _unfilteredBytePosition = null;
                await RefreshVisibleByteViewportAsync();
                return;
            }

            if (!IsVisible)
            {
                _viewportRefreshPending = true;
                StatusText = $"{TotalLines:N0} lines";
                return;
            }

            var viewportApplied = await LoadViewportAsync(
                Math.Max(0, TotalLines - _viewportService.ViewportLineCount),
                _viewportService.ViewportLineCount);
            if (IsShutdownOrDisposed || Volatile.Read(ref _filterMutationVersion) != publicationVersion)
                return;

            if (viewportApplied)
                SetNavigateTargetLine(VisibleLines.FirstOrDefault()?.LineNumber ?? (TotalLines > 0 ? 1 : -1));

            StatusText = $"{TotalLines:N0} lines";
        }).ConfigureAwait(false);
    }

    private void ScheduleFilterCompatibilityCheck()
    {
        if (IsFilterActive && !IsShutdownOrDisposed)
            ObserveBackgroundTask(ClearFilterCoreAsync(requireIncompatibleSnapshot: true));
    }

    internal async Task ApplyTailFilterForAppendedLinesAsync(int updatedLineCount, CancellationToken ct)
    {
        var viewportState = await InvokeOnUiAsync(() =>
            (Guard: CaptureAutomaticViewportGuard(), WasHidden: !IsVisible,
                VisibilityRevision: _visibilityRevision)).ConfigureAwait(false);
        var guard = viewportState.Guard;
        LogFilterSession.FilterTailUpdateResult? filterUpdate;
        long publicationVersion;
        await _filterMutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsFilterActive)
                return;

            filterUpdate = await ProcessFilterThroughLineAsync(updatedLineCount, ct).ConfigureAwait(false);
            publicationVersion = Interlocked.Increment(ref _filterMutationVersion);
        }
        finally
        {
            _filterMutationGate.Release();
        }

        if (filterUpdate == null || IsShutdownOrDisposed)
            return;

        await InvokeOnUiAsync(async () =>
        {
            if (IsShutdownOrDisposed || Volatile.Read(ref _filterMutationVersion) != publicationVersion)
                return;

            StatusText = filterUpdate.StatusText;
            if (!filterUpdate.HasChanges)
                return;

            RaiseFilterPropertiesChanged();
            if (!IsVisible)
            {
                _viewportRefreshPending = true;
                return;
            }
            if (viewportState.WasHidden || viewportState.VisibilityRevision != _visibilityRevision)
            {
                await RefreshDeferredViewportAsync().ConfigureAwait(false);
                return;
            }
            if (guard == null || !IsAutomaticViewportGuardValid(guard))
                return;

            if (filterUpdate.HasCompleteAddedMatchingLines)
            {
                var updatedInPlace = TryAppendFilteredTailLinesToViewportInPlace(
                    filterUpdate.PreviousDisplayCount,
                    filterUpdate.AddedMatchingLines);
                if (updatedInPlace)
                    return;
            }

            _ = await LoadAutomaticViewportAsync(
                Math.Max(0, DisplayLineCount - _viewportService.ViewportLineCount),
                _viewportService.ViewportLineCount,
                guard.Value,
                ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private Task<LogFilterSession.FilterTailUpdateResult?> ProcessFilterThroughLineAsync(
        int updatedLineCount,
        CancellationToken ct)
        => _session.WithLineIndexLeaseAsync(
            async (lineIndex, effectiveEncoding, innerCt) =>
                await _filterSession.ProcessAppendedLinesAsync(
                    updatedLineCount,
                    lineIndex,
                    effectiveEncoding,
                    _session.ReadLinesOffUiAsync,
                    _viewportService.ViewportLineCount,
                    innerCt).ConfigureAwait(false),
            ct);

    private bool TryAppendFilteredTailLinesToViewportInPlace(
        int previousDisplayCount,
        IReadOnlyList<LogFilterSession.FilterTailMatch> addedMatchingLines)
        => _viewportService.TryAppendFilteredTailLinesToViewportInPlace(previousDisplayCount, addedMatchingLines);

    public Task ResumeTailingWithCatchUpAsync(int pollingIntervalMs)
    {
        _tailPollingIntervalMs = Math.Max(100, pollingIntervalMs);
        return _session.ResumeTailingWithCatchUpAsync(pollingIntervalMs);
    }

    internal Task<bool> MoveViewportToBottomAsync()
    {
        CancelQueuedScrollPositionRefresh();
        return UsesByteNavigation ? _viewportService.JumpToByteBoundaryAsync(end: true) : _viewportService.JumpToBottomAsync();
    }

    internal async Task<bool> MoveViewportToBottomAsync(AutomaticViewportGuard automaticGuard)
    {
        Task<bool>? request = null;
        await InvokeOnUiAsync(() =>
        {
            if (!IsAutomaticViewportGuardValid(automaticGuard))
                return;

            CancelQueuedScrollPositionRefresh();
            request = UsesByteNavigation ? _viewportService.JumpToByteBoundaryAsync(end: true, automaticGuard: automaticGuard) :
                _viewportService.MoveAutomaticallyToBottomAsync(automaticGuard);
        }).ConfigureAwait(false);
        return request != null && await request.ConfigureAwait(false);
    }

    internal void SetNavigateTargetLine(int lineNumber)
    {
        SelectSingleLine(lineNumber);
        NavigateToLineNumber = -1;
        if (lineNumber > 0)
            NavigateToLineNumber = lineNumber;
    }

    internal int? GetAdjacentDisplayLineNumber(int lineNumber, int direction)
    {
        if (direction == 0)
            return lineNumber;

        var currentDisplayIndex = GetDisplayIndexForLineNumber(lineNumber);
        if (currentDisplayIndex == null)
            return null;

        return GetDisplayLineNumberAt(currentDisplayIndex.Value + Math.Sign(direction));
    }

    internal void ApplyVisibleLines(IReadOnlyList<LogLineViewModel> nextVisibleLines, int displayShift = 0)
    {
        var previousStart = Math.Max(0, displayShift);
        var nextStart = Math.Max(0, -displayShift);
        var overlap = Math.Min(_visibleLines.Count - previousStart, nextVisibleLines.Count - nextStart);
        if (displayShift == 0 || overlap <= 0 || !MatchesOverlap())
        {
            MutateVisibleLines(() => _visibleLines.ReplaceAll(nextVisibleLines));
            return;
        }

        MutateVisibleLines(() =>
        {
            for (var i = 0; i < previousStart; i++)
                _visibleLines.RemoveAt(0);
            while (_visibleLines.Count > overlap)
                _visibleLines.RemoveAt(_visibleLines.Count - 1);

            for (var i = 0; i < nextStart; i++)
                _visibleLines.Insert(i, nextVisibleLines[i]);
            for (var i = nextStart + overlap; i < nextVisibleLines.Count; i++)
                _visibleLines.Add(nextVisibleLines[i]);
        });

        bool MatchesOverlap()
        {
            for (var i = 0; i < overlap; i++)
            {
                var current = _visibleLines[previousStart + i];
                var next = nextVisibleLines[nextStart + i];
                if (current.LineNumber != next.LineNumber || current.Text != next.Text || current.SourceBounds != next.SourceBounds ||
                    current.PhysicalLineNumber != next.PhysicalLineNumber || current.FilteredRank != next.FilteredRank ||
                    current.HighlightColor != next.HighlightColor || current.TextColor != next.TextColor)
                    return false;
            }

            return true;
        }
    }

    internal Task<IReadOnlyList<string>> ReadLinesOffUiAsync(
        LineIndex lineIndex,
        int startLine,
        int count,
        FileEncoding encoding,
        CancellationToken ct)
        => _session.ReadLinesOffUiAsync(lineIndex, startLine, count, encoding, ct);

    internal Task<string> ReadLineOffUiAsync(
        LineIndex lineIndex,
        int lineNumber,
        FileEncoding encoding,
        CancellationToken ct)
        => _session.ReadLineOffUiAsync(lineIndex, lineNumber, encoding, ct);

    internal Task<TResult?> WithLineIndexLeaseAsync<TResult>(
        Func<LineIndex, FileEncoding, CancellationToken, Task<TResult>> action,
        CancellationToken ct = default)
        => _session.WithLineIndexLeaseAsync(action, ct);

    internal Task<bool> WithLineIndexLeaseAsync(
        Func<LineIndex, FileEncoding, CancellationToken, Task> action,
        CancellationToken ct = default)
        => _session.WithLineIndexLeaseAsync(action, ct);

    internal Task<int?> UpdateLineIndexLineCountAsync(CancellationToken ct)
        => _session.UpdateLineIndexLineCountAsync(ct);

    internal Task ResetLineIndexAsync()
        => _session.ResetLineIndexAsync();

    internal async Task ResetFilterForRotationAsync(CancellationToken ct)
    {
        await _filterMutationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _filterSession.ResetForRotation();
            Interlocked.Increment(ref _filterMutationVersion);
        }
        finally
        {
            _filterMutationGate.Release();
        }

        await InvokeOnUiAsync(() =>
        {
            ResetHorizontalContentMinWidth();
            ResetSelection();
            RaiseFilterPropertiesChanged();
            FilterSnapshotInvalidated?.Invoke(this, EventArgs.Empty);
        }).ConfigureAwait(false);
    }

    internal void BeginShutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
            return;

        SetViewportSelected(false);

        Interlocked.Increment(ref _selectionLifecycleRevision);
        _selectedLineNumbers.Clear();
        SelectionAnchor = SelectionCaret = null;
        EndSelectionExtension();
        CancelQueuedScrollPositionRefresh();
        DetachFromSession(_session);
    }

    void IFileSessionClient.SetStatusText(string statusText)
    {
        if (IsShutdownOrDisposed)
            return;

        SetStatusTextFromAnyThread(statusText);
    }

    async Task IFileSessionClient.HandleSessionContentAdvancedAsync(int previousTotalLines, int updatedLineCount, CancellationToken ct)
    {
        if (IsShutdownOrDisposed)
            return;

        if (IsFilterActive)
        {
            await ApplyTailFilterForAppendedLinesAsync(updatedLineCount, ct).ConfigureAwait(false);
            return;
        }

        var filterMutationVersion = Volatile.Read(ref _filterMutationVersion);
        if (await InvokeOnUiAsync(DeferViewportRefreshIfHidden).ConfigureAwait(false))
        {
            await SetUnfilteredStatusTextAsync($"{TotalLines:N0} lines", filterMutationVersion).ConfigureAwait(false);
            return;
        }
        var guard = await InvokeOnUiAsync(CaptureAutomaticViewportGuard).ConfigureAwait(false);
        if (guard != null)
        {
            var outcome = await _viewportService.TryAppendTailLinesToViewportAsync(previousTotalLines, updatedLineCount, guard.Value, ct).ConfigureAwait(false);
            if (outcome.Outcome == LogViewportService.TailAppendOutcome.NeedsReload)
                await _viewportService.LoadViewportAsync(Math.Max(0, TotalLines - ViewportLineCount), ViewportLineCount,
                    ct, guard.Value, outcome.RequestVersion).ConfigureAwait(false);
        }

        await SetUnfilteredStatusTextAsync($"{TotalLines:N0} lines", filterMutationVersion).ConfigureAwait(false);
    }

    async Task IFileSessionClient.HandleSessionReloadedAsync(CancellationToken ct)
    {
        if (IsShutdownOrDisposed)
            return;

        await InvokeOnUiAsync(() =>
        {
            ResetHorizontalContentMinWidth();
            ResetSelection();
        }).ConfigureAwait(false);
        if (IsFilterActive)
            await ResetFilterForRotationAsync(ct).ConfigureAwait(false);

        var filterMutationVersion = Volatile.Read(ref _filterMutationVersion);
        if (await InvokeOnUiAsync(DeferViewportRefreshIfHidden).ConfigureAwait(false))
        {
            await SetUnfilteredStatusTextAsync($"{TotalLines:N0} lines", filterMutationVersion).ConfigureAwait(false);
            return;
        }
        await LoadViewportAsync(Math.Max(0, TotalLines - ViewportLineCount), ViewportLineCount, ct).ConfigureAwait(false);
        await SetUnfilteredStatusTextAsync($"{TotalLines:N0} lines", filterMutationVersion).ConfigureAwait(false);
        await InvokeOnUiAsync(RequestViewportRefresh).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
            return;

        BeginShutdown();
        _viewportService.Dispose();
        DetachFromSession(_session);
        _sessionLease.Dispose();
        if (_ownsSessionRegistry)
            _sessionRegistry.Dispose();
    }

    private void AttachToSession(FileSession session, bool skipInitialEncodingResolution, bool raiseSessionSnapshot)
    {
        _selectionGenerationToken = session.CurrentGenerationToken;
        session.AttachClient(this);
        session.PropertyChanged += Session_PropertyChanged;
        if (!skipInitialEncodingResolution)
            session.EnsureInitialEncodingResolved();

        CaptureResolvedAutoEncoding(session);
        UpdateAutoEncodingLabel();
        if (raiseSessionSnapshot)
            RaiseSessionBackedPropertyChanges();
    }

    private void DetachFromSession(FileSession session)
    {
        session.PropertyChanged -= Session_PropertyChanged;
        session.DetachClient(this);
    }

    private void RebindSession(
        FileEncoding requestedEncoding,
        bool skipInitialEncodingResolution,
        bool raiseSessionSnapshot,
        EncodingHelper.EncodingDecision? pendingAutoEncodingDecision = null)
    {
        var previousLease = _sessionLease;
        var previousSession = _session;

        ResetSelection();
        if (previousSession.UsesByteNavigation)
        {
            ResetBytePositions();
            _viewportService.ResetByteViewport();
        }
        DetachFromSession(previousSession);

        _sessionLease = _sessionRegistry.Acquire(FilePath, requestedEncoding, ScopeDashboardId);
        _session = _sessionLease.Session;
        if (pendingAutoEncodingDecision is { } pendingDecision)
            _session.SeedPendingEncodingDisplay(pendingDecision);

        AttachToSession(_session, skipInitialEncodingResolution, raiseSessionSnapshot);

        previousLease.Dispose();
    }

    private void Session_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, _session))
            return;

        switch (e.PropertyName)
        {
            case nameof(FileSession.EffectiveEncoding):
                InvalidatePreviewIfBuildChanged();
                CaptureResolvedAutoEncoding(_session);
                UpdateAutoEncodingLabel();
                OnPropertyChanged(nameof(EffectiveEncoding));
                OnPropertyChanged(nameof(SelectedEncodingDisplayLabel));
                ScheduleFilterCompatibilityCheck();
                break;
            case nameof(FileSession.EncodingStatusText):
                CaptureResolvedAutoEncoding(_session);
                UpdateAutoEncodingLabel();
                OnPropertyChanged(nameof(SelectedEncodingDisplayLabel));
                OnPropertyChanged(nameof(EncodingStatusText));
                break;
            case nameof(FileSession.TotalLines):
                OnPropertyChanged(nameof(TotalLines));
                OnPropertyChanged(nameof(DisplayLineCount));
                RaiseScrollMetricsChanged();
                break;
            case nameof(FileSession.FileSizeBytes):
                OnPropertyChanged(nameof(FileSizeBytes));
                break;
            case nameof(FileSession.LastModifiedLocal):
                OnPropertyChanged(nameof(LastModifiedLocal));
                break;
            case nameof(FileSession.IsLoading):
                if (UsesByteNavigation)
                {
                    OnPropertyChanged(nameof(IsLoading));
                    OnPropertyChanged(nameof(LoadingProgressText));
                    NotifyByteReadinessChanged();
                    break;
                }
                if (IsAdHocScope && _interactiveContent && IsLoading && _previewSelected && _previewCts == null)
                    SetIndexedPreviewSelected(true);
                OnPropertyChanged(nameof(IsLoading));
                OnPropertyChanged(nameof(IsIndexReady));
                if (!_restoringDashboardContent)
                    OnPropertyChanged(nameof(HasPreview));
                OnPropertyChanged(nameof(ShowIndexedContent));
                NotifyIndexedViewportVisibilityChanged();
                OnPropertyChanged(nameof(IsOpenReady));
                OnPropertyChanged(nameof(IsWaitingForContent));
                NotifyNavigationCommandsChanged();
                OnPropertyChanged(nameof(LoadingProgressText));
                OnPropertyChanged(nameof(LoadingProgressValue));
                break;
            case nameof(FileSession.IndexProgress):
            case nameof(FileSession.LoadPhase):
                InvalidatePreviewIfBuildChanged();
                OnPropertyChanged(nameof(LoadingProgressText));
                OnPropertyChanged(nameof(LoadingProgressValue));
                if (e.PropertyName == nameof(FileSession.LoadPhase) && UsesByteNavigation)
                    NotifyByteReadinessChanged();
                break;
            case nameof(FileSession.HasLoadError):
                if (_session.HasLoadError && !string.IsNullOrWhiteSpace(_session.LastErrorMessage))
                    SetStatusTextFromAnyThread($"Error: {_session.LastErrorMessage}");
                OnPropertyChanged(nameof(HasLoadError));
                if (UsesByteNavigation)
                {
                    NotifyByteReadinessChanged();
                    break;
                }
                OnPropertyChanged(nameof(IsOpenReady));
                NotifyIndexedViewportVisibilityChanged();
                OnPropertyChanged(nameof(CanChangeEncoding));
                OnPropertyChanged(nameof(HasPreview));
                OnPropertyChanged(nameof(IsWaitingForContent));
                break;
            case nameof(FileSession.LastErrorMessage):
                if (_session.HasLoadError && !string.IsNullOrWhiteSpace(_session.LastErrorMessage))
                    SetStatusTextFromAnyThread($"Error: {_session.LastErrorMessage}");
                break;
            case nameof(FileSession.IsSuspended):
                OnPropertyChanged(nameof(IsSuspended));
                break;
            case nameof(FileSession.IsAutomaticReloadPaused):
                OnPropertyChanged(nameof(IsAutomaticReloadPaused));
                OnPropertyChanged(nameof(DisplayStatusText));
                OnPropertyChanged(nameof(StatusFilePath));
                break;
            case nameof(FileSession.AutomaticReloadStatusText):
                OnPropertyChanged(nameof(DisplayStatusText));
                OnPropertyChanged(nameof(StatusFilePath));
                if (UsesByteNavigation && _session.AutomaticReloadStatusText == null)
                    NotifyByteViewportChanged();
                break;
            case nameof(FileSession.AutomaticReloadFailureDetail):
                OnPropertyChanged(nameof(AutomaticReloadFailureDetail));
                break;
            case nameof(FileSession.IsFileMissing):
                OnPropertyChanged(nameof(IsFileMissing));
                break;
            case nameof(FileSession.SearchContentVersion):
                ResetSelection();
                OnPropertyChanged(nameof(SearchContentVersion));
                ScheduleFilterCompatibilityCheck();
                break;
            case nameof(FileSession.CurrentGenerationToken):
                HandleSelectionGenerationChanged();
                OnPropertyChanged(nameof(CurrentGenerationToken));
                ScheduleFilterCompatibilityCheck();
                break;
            case nameof(FileSession.PendingByteAppend):
                if (_publishedByteViewportVisible && !IsViewportVisible)
                    NotifyByteViewportChanged();
                break;
            case nameof(FileSession.ReadableSnapshot):
                NotifyByteReadinessChanged();
                if (IsLoading && CanReadByteViewport && _openingByteViewport == null)
                {
                    _openingByteViewport = RefreshVisibleByteViewportAsync();
                    ObserveBackgroundTask(_openingByteViewport);
                }
                break;
        }
    }

    private void RaiseSessionBackedPropertyChanges()
    {
        OnPropertyChanged(nameof(EffectiveEncoding));
        OnPropertyChanged(nameof(EncodingStatusText));
        OnPropertyChanged(nameof(TotalLines));
        OnPropertyChanged(nameof(FileSizeBytes));
        OnPropertyChanged(nameof(LastModifiedLocal));
        OnPropertyChanged(nameof(IsLoading));
        if (UsesByteNavigation)
            NotifyByteReadinessChanged();
        else
        {
            OnPropertyChanged(nameof(IsOpenReady));
            NotifyIndexedViewportVisibilityChanged();
        }
        OnPropertyChanged(nameof(HasLoadError));
        OnPropertyChanged(nameof(IsSuspended));
        OnPropertyChanged(nameof(IsAutomaticReloadPaused));
        OnPropertyChanged(nameof(DisplayStatusText));
        OnPropertyChanged(nameof(StatusFilePath));
        OnPropertyChanged(nameof(AutomaticReloadFailureDetail));
        OnPropertyChanged(nameof(IsFileMissing));
        OnPropertyChanged(nameof(SearchContentVersion));
        OnPropertyChanged(nameof(CurrentGenerationToken));
        OnPropertyChanged(nameof(SelectedEncodingDisplayLabel));
        OnPropertyChanged(nameof(DisplayLineCount));
        RaiseScrollMetricsChanged();
    }

    private void UpdateAutoEncodingLabel()
    {
        AutoEncodingOption.Label = $"Auto ({EncodingHelper.GetEncodingDisplayName(_lastResolvedAutoEncoding)})";
    }

    private void CaptureResolvedAutoEncoding(FileSession session)
    {
        if (session.RequestedEncoding != FileEncoding.Auto)
            return;

        _lastResolvedAutoEncoding = session.EffectiveEncoding;
        _lastResolvedAutoEncodingStatusText = session.EncodingStatusText;
    }

    private void RaiseFilterPropertiesChanged()
    {
        OnPropertyChanged(nameof(IsFilterActive));
        OnPropertyChanged(nameof(FilteredLineCount));
        OnPropertyChanged(nameof(DisplayLineCount));
        RaiseScrollMetricsChanged();
    }

    private void RaiseScrollMetricsChanged()
    {
        OnPropertyChanged(nameof(MaxScrollPosition));
        RaiseScrollBarPropertiesChanged();
    }

    private void RaiseScrollBarPropertiesChanged()
    {
        OnPropertyChanged(nameof(ScrollBarMaximum));
        OnPropertyChanged(nameof(ScrollBarViewportSize));
        OnPropertyChanged(nameof(ScrollBarValue));
    }

    private int? GetDisplayIndexForLineNumber(int lineNumber)
    {
        if (lineNumber <= 0)
            return null;

        if (!IsFilterActive)
            return lineNumber <= TotalLines ? lineNumber - 1 : null;

        return _filterSession.GetDisplayIndexForLineNumber(lineNumber);
    }

    private int? GetDisplayLineNumberAt(int displayIndex)
    {
        if (displayIndex < 0 || displayIndex >= DisplayLineCount)
            return null;

        if (!IsFilterActive)
            return displayIndex + 1;

        return _filterSession.GetDisplayLineNumberAt(displayIndex);
    }

    private string BuildActiveFilterFallbackStatusText()
        => $"Filter active: {DisplayLineCount:N0} matching lines.";

    private Task SetStatusTextAsync(string statusText)
        => InvokeOnUiAsync(() => StatusText = statusText);

    private Task SetUnfilteredStatusTextAsync(string statusText, long expectedFilterMutationVersion)
        => InvokeOnUiAsync(() =>
        {
            if (!IsFilterActive && Volatile.Read(ref _filterMutationVersion) == expectedFilterMutationVersion)
                StatusText = statusText;
        });

    private static void ObserveBackgroundTask(Task task)
    {
        if (task.IsCompleted)
            return;

        _ = task.ContinueWith(
            static completedTask => _ = completedTask.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void SetStatusTextFromAnyThread(string statusText)
    {
        if (_uiDispatcher.CheckAccess())
        {
            StatusText = statusText;
            return;
        }

        _ = InvokeOnUiAsync(() => StatusText = statusText);
    }

    private async Task ReloadSessionAfterEncodingChangeAsync(FileSessionLease? previewLease)
    {
        try
        {
            await LoadAsync().ConfigureAwait(false);
        }
        finally
        {
            await InvokeOnUiAsync(async () =>
            {
                if (previewLease != null)
                    await CompletePreviewTransitionAsync(previewLease);
                OnPropertyChanged(nameof(IsLoading));
            }).ConfigureAwait(false);
        }
    }

    internal Task InvokeOnUiAsync(Action action)
        => _uiDispatcher.InvokeAsync(action);

    internal Task<T> InvokeOnUiAsync<T>(Func<T> action)
        => _uiDispatcher.InvokeAsync(action);

    internal Task InvokeOnUiAsync(Func<Task> action)
        => _uiDispatcher.InvokeAsync(action);
}
