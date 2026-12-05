namespace LogReader.App.Services;

using System.IO;
using LogReader.App.ViewModels;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;

internal enum TailingActivityState
{
    RestoredForeground,
    RestoredInactive,
    Minimized
}

internal sealed class TabWorkspaceService
{
    private const int ActiveTabTailPollingMs = 250;
    private const int BackgroundTabTailPollingMs = 2000;
    private const int BackgroundInactiveSelectedTabTailPollingMs = 5000;
    private const int BackgroundInactiveVisibleTabTailPollingMs = 15000;
    private const int PreviousDashboardTailPollingMs = 30000;
    private static readonly TimeSpan DefaultRecentTabStateRetention = TimeSpan.FromMinutes(2);

    internal sealed class PreparedTabOpen : IDisposable
    {
        private int _isCommitted;
        private int _isDisposed;
        private Task? _loadTask;
        private Task? _restorationTask;

        public PreparedTabOpen(
            LogTabViewModel tab,
            string filePath,
            string? scopeDashboardId,
            bool shouldStartPinned,
            bool shouldClearRecentState,
            RecentTabState? recentState = null)
        {
            Tab = tab;
            FilePath = filePath;
            ScopeDashboardId = scopeDashboardId;
            ShouldStartPinned = shouldStartPinned;
            ShouldClearRecentState = shouldClearRecentState;
            RecentState = recentState;
        }

        public LogTabViewModel Tab { get; }

        public string FilePath { get; }

        public string? ScopeDashboardId { get; }

        public bool ShouldStartPinned { get; }

        public bool ShouldClearRecentState { get; }
        internal RecentTabState? RecentState { get; }

        internal Task LoadAsync() => _loadTask ??= Tab.LoadAsync();

        internal Task RestoreAsync(Func<Task> restore) => _restorationTask ??= restore();

        public void MarkCommitted()
        {
            Interlocked.Exchange(ref _isCommitted, 1);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) != 0 ||
                Volatile.Read(ref _isCommitted) != 0)
            {
                return;
            }

            Tab.BeginShutdown();
            Tab.Dispose();
        }
    }

    private readonly ITabWorkspaceHost _host;
    private readonly LogFileCatalogService _fileCatalogService;
    private readonly ILogReaderService _logReader;
    private readonly IFileTailService _tailService;
    private readonly IEncodingDetectionService _encodingDetectionService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly FileSessionRegistry _fileSessionRegistry;
    private readonly LogViewportCapacity _viewportCapacity = new();
    private readonly Dictionary<RecentTabStateKey, RecentTabStateEntry> _recentClosedTabs = new();
    private readonly Dictionary<RecentTabStateKey, Task<PreparedTabOpen?>> _dashboardPlaceholderCreations = new();
    private readonly Dictionary<string, long> _tabOpenOrder = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _tabPinOrder = new(StringComparer.Ordinal);
    private long _nextTabOpenOrder;
    private long _nextTabPinOrder;
    private TailingActivityState _tailingActivityState;

    public TabWorkspaceService(
        ITabWorkspaceHost host,
        ILogFileRepository fileRepo,
        ILogReaderService logReader,
        IFileTailService tailService,
        IEncodingDetectionService encodingDetectionService,
        LogFileCatalogService? fileCatalogService = null,
        IUiDispatcher? uiDispatcher = null)
    {
        _host = host;
        _fileCatalogService = fileCatalogService ?? new LogFileCatalogService(fileRepo);
        _logReader = logReader;
        _tailService = tailService;
        _encodingDetectionService = encodingDetectionService;
        _uiDispatcher = uiDispatcher ?? WpfUiDispatcher.Instance;
        _fileSessionRegistry = new FileSessionRegistry(logReader, tailService, encodingDetectionService, _uiDispatcher);
    }

    internal IReadOnlyDictionary<string, long> OpenOrderSnapshot => _tabOpenOrder;

    internal IReadOnlyDictionary<string, long> PinOrderSnapshot => _tabPinOrder;

    internal TimeSpan RecentTabStateRetention { get; set; } = DefaultRecentTabStateRetention;

    internal Task ShutdownTask => _fileSessionRegistry.ShutdownTask;

    internal void SetForegroundDashboard(string? dashboardId) => _fileSessionRegistry.LoadScheduler.SetForeground(dashboardId);

    internal void BeginDashboardLoadCycle(string dashboardId) => _fileSessionRegistry.LoadScheduler.BeginCycle(dashboardId);

    internal TimeSpan FileSessionWarmRetention
    {
        get => _fileSessionRegistry.WarmRetentionDuration;
        set => _fileSessionRegistry.WarmRetentionDuration = value;
    }

    public LogTabViewModel? FindOpenTab(string filePath, string? scopeDashboardId)
    {
        return _host.Tabs.FirstOrDefault(tab =>
            string.Equals(tab.FilePath, filePath, StringComparison.OrdinalIgnoreCase) &&
            MatchesScope(tab, scopeDashboardId));
    }

    public IReadOnlyList<LogTabViewModel> OrderTabsForDisplay(IEnumerable<LogTabViewModel> scopedTabs)
    {
        var tabList = scopedTabs.ToList();
        var pinnedLane = tabList
            .Where(t => t.IsPinned)
            .OrderBy(GetPinSortKey)
            .ThenBy(GetOpenSortKey);
        var unpinnedLane = tabList
            .Where(t => !t.IsPinned)
            .OrderBy(GetOpenSortKey);
        return pinnedLane.Concat(unpinnedLane).ToList();
    }

    public IReadOnlyList<LogTabViewModel> OrderTabsForDashboardDisplay(
        IEnumerable<LogTabViewModel> scopedTabs,
        IEnumerable<string> orderedMembers,
        bool orderByPath = false)
    {
        var tabList = scopedTabs.ToList();
        var comparer = orderByPath ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var memberOrder = orderedMembers
            .Where(member => !string.IsNullOrWhiteSpace(member))
            .Distinct(comparer)
            .Select((member, index) => new { member, index })
            .ToDictionary(item => item.member, item => item.index, comparer);

        int GetMemberOrder(LogTabViewModel tab)
            => memberOrder.GetValueOrDefault(orderByPath ? tab.FilePath : tab.FileId, int.MaxValue);

        var pinnedLane = tabList
            .Where(t => t.IsPinned)
            .OrderBy(GetMemberOrder)
            .ThenBy(GetPinSortKey)
            .ThenBy(GetOpenSortKey);
        var unpinnedLane = tabList
            .Where(t => !t.IsPinned)
            .OrderBy(GetMemberOrder)
            .ThenBy(GetOpenSortKey);
        return pinnedLane.Concat(unpinnedLane).ToList();
    }

    public async Task OpenFilePathAsync(
        string filePath,
        string? scopeDashboardId,
        AppSettings settings,
        bool reloadIfLoadError = false,
        bool activateTab = true,
        bool deferVisibilityRefresh = false,
        CancellationToken ct = default,
        Func<bool>? supersededByRollover = null)
    {
        if (_host.IsShuttingDown)
            return;

        ct.ThrowIfCancellationRequested();
        var existing = FindOpenTab(filePath, scopeDashboardId);
        if (existing != null)
        {
            if (activateTab)
                _host.SelectedTab = existing;

            if (reloadIfLoadError && existing.HasLoadError)
            {
                ct.ThrowIfCancellationRequested();
                var load = existing.LoadAsync();
                if (supersededByRollover == null)
                    await load;
                else
                    await existing.AwaitDashboardLoadAsync(load, ct, supersededByRollover);
                ct.ThrowIfCancellationRequested();
            }

            return;
        }

        await OpenFileInternalAsync(
            filePath,
            scopeDashboardId,
            settings,
            FileEncoding.Auto,
            activateTab: activateTab,
            updateVisibilityAfterAdd: !deferVisibilityRefresh,
            ct: ct,
            supersededByRollover: supersededByRollover);
    }

    public async Task CloseTabAsync(LogTabViewModel? tab)
    {
        if (tab == null)
            return;

        CacheRecentTabState(tab);
        tab.Dispose();
        RemoveTabOrdering(tab);
        _host.Tabs.Remove(tab);
        if (_host.SelectedTab == tab)
            _host.SelectedTab = _host.GetFilteredTabsSnapshot().FirstOrDefault();

        await Task.CompletedTask;
    }

    public async Task CloseAllTabsAsync()
    {
        foreach (var tab in _host.Tabs.Where(tab => MatchesScope(tab, _host.CurrentScopeDashboardId)).ToList())
        {
            CacheRecentTabState(tab);
            tab.Dispose();
            RemoveTabOrdering(tab);
            _host.Tabs.Remove(tab);
        }

        if (_host.SelectedTab != null && !_host.Tabs.Contains(_host.SelectedTab))
            _host.SelectedTab = _host.GetFilteredTabsSnapshot().FirstOrDefault();

        await Task.CompletedTask;
    }

    public async Task CloseOtherTabsAsync(LogTabViewModel keepTab)
    {
        foreach (var tab in _host.Tabs.Where(tab => tab != keepTab && MatchesScope(tab, keepTab.ScopeDashboardId)).ToList())
        {
            CacheRecentTabState(tab);
            tab.Dispose();
            RemoveTabOrdering(tab);
            _host.Tabs.Remove(tab);
        }

        _host.SelectedTab = keepTab;
        await Task.CompletedTask;
    }

    public async Task CloseAllButPinnedAsync()
    {
        foreach (var tab in _host.Tabs
                     .Where(tab => !tab.IsPinned && MatchesScope(tab, _host.CurrentScopeDashboardId))
                     .ToList())
        {
            CacheRecentTabState(tab);
            tab.Dispose();
            RemoveTabOrdering(tab);
            _host.Tabs.Remove(tab);
        }

        if (_host.SelectedTab != null && !_host.Tabs.Contains(_host.SelectedTab))
            _host.SelectedTab = _host.GetFilteredTabsSnapshot().FirstOrDefault();

        await Task.CompletedTask;
    }

    internal IReadOnlyDictionary<string, RecentTabState> CaptureScopeTabStates(
        string? scopeDashboardId,
        bool preserveFilterSnapshots)
    {
        var capturedStates = new Dictionary<string, RecentTabState>(StringComparer.OrdinalIgnoreCase);
        foreach (var tab in _host.Tabs.Where(tab => MatchesScope(tab, scopeDashboardId)))
        {
            capturedStates[tab.FilePath] = CloneRecentTabState(
                tab.CaptureRecentState(),
                preserveFilterSnapshots);
        }

        return capturedStates;
    }

    internal Task FlushScopeTabsAsync(string? scopeDashboardId)
    {
        foreach (var tab in _host.Tabs.Where(tab => MatchesScope(tab, scopeDashboardId)).ToList())
        {
            if (_host.SelectedTab == tab)
                _host.SelectedTab = null;

            CacheRecentTabState(tab);
            tab.Dispose();
            RemoveTabOrdering(tab);
            _host.Tabs.Remove(tab);
        }

        ClearRecentTabStateForScope(scopeDashboardId);
        if (_host.SelectedTab != null && !_host.Tabs.Contains(_host.SelectedTab))
            _host.SelectedTab = _host.GetFilteredTabsSnapshot().FirstOrDefault();

        return Task.CompletedTask;
    }

    internal void SeedRecentTabStatesForScope(
        string? scopeDashboardId,
        IReadOnlyDictionary<string, RecentTabState> recentStates,
        IEnumerable<string> allowedFilePaths)
    {
        ClearRecentTabStateForScope(scopeDashboardId);
        if (recentStates.Count == 0)
            return;

        var allowedPaths = allowedFilePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (allowedPaths.Count == 0)
            return;

        var capturedAtUtc = DateTime.UtcNow;
        foreach (var (filePath, state) in recentStates)
        {
            var normalizedPath = Path.GetFullPath(filePath);
            if (!allowedPaths.Contains(normalizedPath))
                continue;

            _recentClosedTabs[new RecentTabStateKey(normalizedPath, scopeDashboardId)] = new RecentTabStateEntry(
                CloneRecentTabState(state, preserveFilterSnapshots: false),
                capturedAtUtc);
        }
    }

    public void TogglePinTab(LogTabViewModel tab)
    {
        tab.IsPinned = !tab.IsPinned;
        if (tab.IsPinned)
            _tabPinOrder[tab.TabInstanceId] = ++_nextTabPinOrder;
        else
            _tabPinOrder.Remove(tab.TabInstanceId);
    }

    internal void PreservePinOrder(LogTabViewModel source, LogTabViewModel replacement)
    {
        _tabPinOrder[replacement.TabInstanceId] = Math.Min(GetPinSortKey(source), GetPinSortKey(replacement));
        replacement.IsPinned = true;
    }

    public void UpdateTabVisibilityStates()
    {
        UpdateTabVisibilityStates(_host.GetFilteredTabsSnapshot());
    }

    public void UpdateTabVisibilityStates(IReadOnlyCollection<LogTabViewModel> filteredTabs)
    {
        if (_host.IsShuttingDown)
            return;

        var visibleIds = filteredTabs.Select(tab => tab.TabInstanceId).ToHashSet(StringComparer.Ordinal);
        foreach (var tab in _host.Tabs)
        {
            if (visibleIds.Contains(tab.TabInstanceId))
                tab.OnBecameVisible(resumeTailing: false);
            else
                tab.OnBecameHidden(suspendTailing: false);
        }

        UpdateVisibleTabTailingModes();
    }

    public void UpdateVisibleTabTailingModes()
    {
        if (_host.IsShuttingDown)
            return;

        var selectedTabPollingMs = _tailingActivityState == TailingActivityState.Minimized
            ? BackgroundInactiveSelectedTabTailPollingMs
            : ActiveTabTailPollingMs;
        var visibleTabPollingMs = _tailingActivityState == TailingActivityState.RestoredForeground
            ? BackgroundTabTailPollingMs
            : BackgroundInactiveVisibleTabTailPollingMs;
        foreach (var tab in _host.Tabs)
        {
            var tailWhileHidden = !tab.IsAdHocScope &&
                !string.Equals(tab.ScopeDashboardId, _host.CurrentScopeDashboardId, StringComparison.Ordinal);
            var pollingMs = !tab.IsVisible ? PreviousDashboardTailPollingMs :
                tab == _host.SelectedTab ? selectedTabPollingMs : visibleTabPollingMs;
            tab.SetTailingPolicy(pollingMs, tailWhileHidden);
        }

        foreach (var session in _host.Tabs.Select(tab => tab.ActiveSession).Distinct())
            session.RefreshTailingPolicy();
    }

    internal void SetBackgroundTailingThrottle(bool enabled)
        => SetTailingActivityState(enabled ? TailingActivityState.Minimized : TailingActivityState.RestoredForeground);

    internal void SetTailingActivityState(TailingActivityState state)
    {
        if (_tailingActivityState == state)
            return;

        _tailingActivityState = state;
        UpdateVisibleTabTailingModes();
    }

    public async Task RebindOpenTabsAsync()
    {
        var tabs = _host.Tabs.ToArray();
        var recoveredFiles = await _fileCatalogService.GetByIdsAsync(tabs.Where(tab => tab.ScopeDashboardId != null)
            .Select(tab => tab.FileId));
        foreach (var tab in tabs)
        {
            var previousFileId = tab.FileId;
            if (tab.ScopeDashboardId != null && recoveredFiles.GetValueOrDefault(previousFileId)?.DailyFilename != null)
                continue;
            var entry = await _fileCatalogService.RegisterOpenAsync(tab.FilePath, DateTime.UtcNow);
            if (string.Equals(previousFileId, entry.Id, StringComparison.Ordinal))
                continue;

            tab.UpdateFileId(entry.Id);
        }
    }

    public bool RunLifecycleMaintenance()
    {
        PruneExpiredRecentTabStates();
        _fileSessionRegistry.SweepExpiredSessions();

        if (_host.IsShuttingDown || _host.Tabs.Count == 0)
            return false;

        UpdateVisibleTabTailingModes();

        return false;
    }

    internal FileEncoding? TryGetRecentRequestedEncoding(string filePath, string? scopeDashboardId)
    {
        PruneExpiredRecentTabStates();
        return _recentClosedTabs.TryGetValue(new RecentTabStateKey(filePath, scopeDashboardId), out var entry)
            ? entry.State.RequestedEncoding
            : null;
    }

    internal void UpdateRecentTabFilterSnapshot(string filePath, string? scopeDashboardId, LogFilterSession.FilterSnapshot? snapshot)
    {
        var key = new RecentTabStateKey(filePath, scopeDashboardId);
        if (!_recentClosedTabs.TryGetValue(key, out var entry))
            return;

        var state = entry.State;
        _recentClosedTabs[key] = new RecentTabStateEntry(
            new RecentTabState
            {
                RequestedEncoding = state.RequestedEncoding,
                IsPinned = state.IsPinned,
                ViewportStartLine = state.ViewportStartLine,
                NavigateToLineNumber = state.NavigateToLineNumber,
                FilterSnapshot = snapshot == null ? null : LogFilterSession.CloneSnapshot(snapshot)
            },
            entry.CapturedAtUtc);
    }

    public void Dispose()
    {
        _recentClosedTabs.Clear();
        _fileSessionRegistry.Dispose();
    }

    private async Task OpenFileInternalAsync(
        string filePath,
        string? scopeDashboardId,
        AppSettings settings,
        FileEncoding encoding,
        bool isPinned = false,
        bool activateTab = true,
        bool updateVisibilityAfterAdd = true,
        CancellationToken ct = default,
        Func<bool>? supersededByRollover = null)
    {
        if (scopeDashboardId != null)
        {
            using var placeholder = await CreateDashboardPlaceholderAsync(filePath, scopeDashboardId, settings, ct);
            if (placeholder == null)
                return;
            var tab = placeholder.Tab;
            try
            {
                await tab.AwaitDashboardLoadAsync(placeholder.LoadAsync(), ct, supersededByRollover);
                ct.ThrowIfCancellationRequested();
                if (tab.HasLoadError)
                    await tab.SetDashboardLoadFailureAsync(tab.ActiveSession.LastErrorMessage ?? tab.DisplayStatusText);
                else
                    await CompleteDeferredFileOpenAsync(placeholder, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await tab.SetDashboardLoadFailureAsync(ex.Message);
            }
            catch
            {
                tab.Dispose();
                RemoveTabOrdering(tab);
                _host.Tabs.Remove(tab);
                throw;
            }
            return;
        }

        using var prepared = await PrepareFileOpenAsync(
            filePath,
            scopeDashboardId,
            settings,
            encoding,
            isPinned,
            ct);
        if (prepared == null)
            return;

        await FinalizePreparedFileOpenAsync(prepared, activateTab, updateVisibilityAfterAdd, ct);
    }

    internal Task<PreparedTabOpen?> CreateDashboardPlaceholderAsync(
        string filePath, string dashboardId, AppSettings settings, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = new RecentTabStateKey(Path.GetFullPath(filePath), dashboardId);
        if (_dashboardPlaceholderCreations.TryGetValue(key, out var pending))
            return pending.WaitAsync(ct);

        var completion = new TaskCompletionSource<PreparedTabOpen?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dashboardPlaceholderCreations.Add(key, completion.Task);
        _ = CreateAsync();
        return completion.Task;

        async Task CreateAsync()
        {
            PreparedTabOpen? prepared = null;
            try
            {
                prepared = await PrepareFileOpenAsync(filePath, dashboardId, settings, FileEncoding.Auto, ct: ct, deferLoad: true);
                if (prepared != null)
                    await FinalizePreparedFileOpenAsync(prepared, activateTab: false, ct: ct, deferMaterialization: true);
                completion.TrySetResult(prepared);
            }
            catch (OperationCanceledException)
            {
                prepared?.Dispose();
                completion.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                prepared?.Dispose();
                completion.TrySetException(ex);
            }
            finally { _dashboardPlaceholderCreations.Remove(key); }
        }
    }

    internal async Task<PreparedTabOpen?> PrepareFileOpenAsync(
        string filePath,
        string? scopeDashboardId,
        AppSettings settings,
        FileEncoding encoding,
        bool isPinned = false,
        CancellationToken ct = default,
        bool deferLoad = false)
    {
        if (_host.IsShuttingDown)
            return null;

        ct.ThrowIfCancellationRequested();
        var followed = scopeDashboardId == null ? null : _host.FindFollowedDashboardMember(scopeDashboardId, filePath);
        var entry = followed == null ? await _fileCatalogService.RegisterOpenAsync(filePath, DateTime.UtcNow) : null;
        var recentState = GetRecentTabState(filePath, scopeDashboardId);
        var initialEncoding = recentState?.RequestedEncoding ?? encoding;
        var shouldStartPinned = isPinned || recentState?.IsPinned == true;

        var tab = new LogTabViewModel(
            followed?.FileId ?? entry!.Id,
            filePath,
            _logReader,
            _tailService,
            _encodingDetectionService,
            settings,
            skipInitialEncodingResolution: true,
            _fileSessionRegistry,
            initialEncoding,
            scopeDashboardId,
            _uiDispatcher,
            _viewportCapacity)
        {
            CustomDisplayName = followed?.CustomDisplayName ?? entry?.DisplayName,
            AutoScrollEnabled = _host.GlobalAutoScrollEnabled,
            IsPinned = shouldStartPinned
        };

        var prepared = new PreparedTabOpen(
            tab,
            filePath,
            scopeDashboardId,
            shouldStartPinned,
            recentState != null,
            recentState);
        if (deferLoad)
        {
            tab.SetDashboardContentRestoring(true, recentState?.FilterSnapshot != null || _host.HasStoredFilterState(tab));
            return prepared;
        }
        var cancellationRegistration = ct.CanBeCanceled
            ? ct.Register(static state => ((LogTabViewModel)state!).BeginShutdown(), tab)
            : default;
        try
        {
            await tab.LoadAsync().WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (recentState != null)
                await tab.RestoreRecentStateAsync(recentState, ct).WaitAsync(ct);

            if (_host.IsShuttingDown)
            {
                prepared.Dispose();
                return null;
            }

            ct.ThrowIfCancellationRequested();
            return prepared;
        }
        catch
        {
            prepared.Dispose();
            throw;
        }
        finally
        {
            cancellationRegistration.Dispose();
        }
    }

    internal async Task FinalizePreparedFileOpenAsync(
        PreparedTabOpen prepared,
        bool activateTab = true,
        bool updateVisibilityAfterAdd = true,
        CancellationToken ct = default,
        bool deferMaterialization = false)
    {
        ArgumentNullException.ThrowIfNull(prepared);

        if (_host.IsShuttingDown)
            return;

        ct.ThrowIfCancellationRequested();
        var tab = prepared.Tab;

        _tabOpenOrder[tab.TabInstanceId] = ++_nextTabOpenOrder;
        if (prepared.ShouldStartPinned)
            _tabPinOrder[tab.TabInstanceId] = ++_nextTabPinOrder;

        try
        {
            _host.Tabs.Add(tab);
            if (!deferMaterialization)
                await _host.MaterializeStoredFilterStateAsync(tab, ct).WaitAsync(ct);
            if (!deferMaterialization && prepared.ShouldClearRecentState)
                ClearRecentTabState(prepared.FilePath, prepared.ScopeDashboardId);

            if (activateTab)
                _host.SelectedTab = tab;

            if (updateVisibilityAfterAdd)
                UpdateTabVisibilityStates();

            prepared.MarkCommitted();
        }
        catch
        {
            _host.Tabs.Remove(tab);
            _tabOpenOrder.Remove(tab.TabInstanceId);
            _tabPinOrder.Remove(tab.TabInstanceId);
            throw;
        }
    }

    internal Task CompleteDeferredFileOpenAsync(PreparedTabOpen prepared, CancellationToken ct)
        => prepared.RestoreAsync(() => CompleteDeferredFileOpenCoreAsync(prepared, ct)).WaitAsync(ct);

    private async Task CompleteDeferredFileOpenCoreAsync(PreparedTabOpen prepared, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_host.IsShuttingDown || prepared.Tab.IsShutdownOrDisposed || !_host.Tabs.Contains(prepared.Tab))
            return;
        if (prepared.RecentState != null)
            await prepared.Tab.RestoreRecentStateAsync(prepared.RecentState, ct).WaitAsync(ct);
        await _host.MaterializeStoredFilterStateAsync(prepared.Tab, ct).WaitAsync(ct);
        if (prepared.ShouldClearRecentState)
            ClearRecentTabState(prepared.FilePath, prepared.ScopeDashboardId);
        await prepared.Tab.CompletePreviewTransitionAsync();
    }

    private long GetOpenSortKey(LogTabViewModel tab)
    {
        if (_tabOpenOrder.TryGetValue(tab.TabInstanceId, out var order))
            return order;

        var assigned = ++_nextTabOpenOrder;
        _tabOpenOrder[tab.TabInstanceId] = assigned;
        return assigned;
    }

    private long GetPinSortKey(LogTabViewModel tab)
    {
        if (!tab.IsPinned)
            return long.MaxValue;

        if (_tabPinOrder.TryGetValue(tab.TabInstanceId, out var order))
            return order;

        var assigned = ++_nextTabPinOrder;
        _tabPinOrder[tab.TabInstanceId] = assigned;
        return assigned;
    }

    private void RemoveTabOrdering(LogTabViewModel tab)
    {
        _tabOpenOrder.Remove(tab.TabInstanceId);
        _tabPinOrder.Remove(tab.TabInstanceId);
    }

    private static bool MatchesScope(LogTabViewModel tab, string? scopeDashboardId)
    {
        return string.Equals(tab.ScopeDashboardId, scopeDashboardId, StringComparison.Ordinal);
    }

    private void CacheRecentTabState(LogTabViewModel tab)
    {
        _host.CaptureStoredFilterStateBeforeTabClose(tab);
        var key = new RecentTabStateKey(tab.FilePath, tab.ScopeDashboardId);
        if (RecentTabStateRetention <= TimeSpan.Zero)
        {
            _recentClosedTabs.Remove(key);
            return;
        }

        _recentClosedTabs[key] = new RecentTabStateEntry(
            tab.CaptureRecentState(),
            DateTime.UtcNow);
    }

    private static RecentTabState CloneRecentTabState(RecentTabState state, bool preserveFilterSnapshots)
    {
        return new RecentTabState
        {
            RequestedEncoding = state.RequestedEncoding,
            IsPinned = state.IsPinned,
            ViewportStartLine = state.ViewportStartLine,
            NavigateToLineNumber = state.NavigateToLineNumber,
            FilterSnapshot = preserveFilterSnapshots && state.FilterSnapshot != null
                ? LogFilterSession.CloneSnapshot(state.FilterSnapshot)
                : null
        };
    }

    private RecentTabState? GetRecentTabState(string filePath, string? scopeDashboardId)
    {
        PruneExpiredRecentTabStates();
        return _recentClosedTabs.TryGetValue(new RecentTabStateKey(filePath, scopeDashboardId), out var entry)
            ? entry.State
            : null;
    }

    private void ClearRecentTabState(string filePath, string? scopeDashboardId)
        => _recentClosedTabs.Remove(new RecentTabStateKey(filePath, scopeDashboardId));

    private void ClearRecentTabStateForScope(string? scopeDashboardId)
    {
        foreach (var key in _recentClosedTabs.Keys
                     .Where(key => string.Equals(key.ScopeDashboardId, scopeDashboardId ?? string.Empty, StringComparison.Ordinal))
                     .ToList())
        {
            _recentClosedTabs.Remove(key);
        }
    }

    private void PruneExpiredRecentTabStates()
    {
        if (_recentClosedTabs.Count == 0)
            return;

        var now = DateTime.UtcNow;
        foreach (var (key, entry) in _recentClosedTabs.ToList())
        {
            if (now - entry.CapturedAtUtc < RecentTabStateRetention)
                continue;

            _recentClosedTabs.Remove(key);
        }
    }

    private sealed class RecentTabStateEntry
    {
        public RecentTabStateEntry(RecentTabState state, DateTime capturedAtUtc)
        {
            State = state;
            CapturedAtUtc = capturedAtUtc;
        }

        public RecentTabState State { get; }

        public DateTime CapturedAtUtc { get; }
    }
}
