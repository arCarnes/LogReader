namespace LogReader.App.ViewModels;

using System.Collections.Specialized;
using System.ComponentModel;
using LogReader.App.Services;
using LogReader.Core.Models;

public partial class MainViewModel
{
    internal void EnsureSelectedTabInCurrentScope()
    {
        var scopedTabs = GetFilteredTabsSnapshot();
        if (scopedTabs.Count == 0)
        {
            SelectedTab = null;
            return;
        }

        if (SelectedTab == null || !scopedTabs.Contains(SelectedTab))
            SelectedTab = scopedTabs[0];
    }

    internal void EnsureTabVisibleInCurrentScope(LogTabViewModel tab)
    {
        if (GetFilteredTabsSnapshot().Contains(tab))
            return;

        if (string.Equals(tab.ScopeDashboardId, ActiveDashboardId, StringComparison.Ordinal))
            return;

        if (!string.IsNullOrEmpty(tab.ScopeDashboardId))
        {
            var dashboard = Groups.FirstOrDefault(group => string.Equals(group.Id, tab.ScopeDashboardId, StringComparison.Ordinal));
            if (dashboard != null)
            {
                SelectDashboard(dashboard);
                ActiveDashboardId = dashboard.Id;
                NotifyFilteredTabsChanged();
                return;
            }
        }

        ActivateAdHocScope();
    }

    private void ClearActiveDashboardWhenNoTabsRemain()
    {
        if (IsDashboardLoading)
            return;

        if (Tabs.Count > 0)
            return;

        if (string.IsNullOrEmpty(ActiveDashboardId) && Groups.All(g => !g.IsSelected))
            return;

        ActivateAdHocScope();
    }

    private void ClearActiveDashboardWhenNoScopedTabsRemain()
    {
        if (string.IsNullOrEmpty(ActiveDashboardId))
            return;

        if (IsCurrentDashboardLoading)
            return;

        if (BuildFilteredTabsSnapshot().Count > 0)
            return;

        ActivateAdHocScopeCore();
    }

    public HashSet<string> ResolveFileIds(LogGroupViewModel group)
        => _dashboardWorkspace.ResolveFileIds(group);

    private void Tabs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (IsShuttingDown)
            return;

        UpdateTabSubscriptions(e);

        if (!_tabCollectionRefreshCoordinator.TryHandleCollectionChanged(
                e,
                _dashboardActivation.HasActiveModifiers,
                out var request))
        {
            return;
        }

        if (request != null)
            _ = QueueTabMemberRefreshRequest(request);

        NotifyFilteredTabsChanged();
    }

    internal void BeginTabCollectionNotificationSuppression()
    {
        _tabCollectionRefreshCoordinator.Begin();
    }

    internal void EndTabCollectionNotificationSuppression()
        => _ = EndTabCollectionNotificationSuppressionAsync();

    internal Task EndTabCollectionNotificationSuppressionAsync()
    {
        var request = _tabCollectionRefreshCoordinator.End(_dashboardActivation.HasActiveModifiers);
        if (request == null)
            return Task.CompletedTask;

        var refreshTask = QueueTabMemberRefreshRequest(request);
        NotifyFilteredTabsChanged();
        return DrainTabMemberRefreshAsync(refreshTask);
    }

    private Task QueueTabMemberRefreshRequest(TabMemberRefreshRequest request)
    {
        if (!request.RequiresFullRefresh)
        {
            var trackedChangedFilePaths = request.ChangedFilePaths
                .Where(entry => Groups.Any(group =>
                    group.Kind == LogGroupKind.Dashboard &&
                    (group.Model.FileIds.Contains(entry.Key) || group.MemberFiles.Any(member =>
                        string.Equals(member.FilePath, entry.Value, StringComparison.OrdinalIgnoreCase)))))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            if (trackedChangedFilePaths.Count == 0 && request.DashboardIds is not { Count: > 0 })
                return Task.CompletedTask;

            request = new TabMemberRefreshRequest(false, trackedChangedFilePaths, request.DashboardIds);
        }

        return _tabMemberRefreshScheduler.Queue(request);
    }

    internal Task DrainDashboardMemberRefreshAsync()
        => Task.WhenAll(_dashboardActivation.DrainMembershipRefreshAsync(), _tabMemberRefreshScheduler.DrainQueuedRefreshesAsync());

    private Task RunTabMemberRefreshAsync(TabMemberRefreshRequest request, CancellationToken ct)
    {
        return RunRecoverableBackgroundCommandCoreAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (request.RequiresFullRefresh)
                await _dashboardActivation.RefreshAllMemberFilesAsync(ct);
            else if (request.DashboardIds is { Count: > 0 })
                await _dashboardActivation.RefreshQueuedMembersAsync(request, ct);
            else
                await _dashboardActivation.RefreshMemberFilesForFileIdsAsync(request.ChangedFilePaths, ct);
            ct.ThrowIfCancellationRequested();
        });
    }

    private static async Task DrainTabMemberRefreshAsync(Task refreshTask)
    {
        try
        {
            await refreshTask;
        }
        catch
        {
            // These refreshes historically ran in the background. Waiting for them must not
            // replace a primary open/close/import failure or turn metadata refresh into one.
        }
    }

    private void UpdateTabSubscriptions(NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
        {
            foreach (var tab in e.OldItems.OfType<LogTabViewModel>())
                tab.PropertyChanged -= Tab_PropertyChanged;
        }

        if (e.NewItems != null)
        {
            foreach (var tab in e.NewItems.OfType<LogTabViewModel>())
            {
                if (tab.ScopeDashboardId is { } dashboardId)
                    tab.CloseWaitReason = Groups.FirstOrDefault(group => group.Id == dashboardId)?.TransitionStatus ?? string.Empty;
                tab.PropertyChanged -= Tab_PropertyChanged;
                tab.PropertyChanged += Tab_PropertyChanged;
            }
        }

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var tab in Tabs)
            {
                tab.PropertyChanged -= Tab_PropertyChanged;
                tab.PropertyChanged += Tab_PropertyChanged;
            }
        }
    }

    private void Tab_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LogTabViewModel.IsPinned))
            NotifyFilteredTabsChanged();

        if (sender is not LogTabViewModel tab)
            return;

        if (e.PropertyName == nameof(LogTabViewModel.IsAutomaticReloadPaused) &&
            tab.ScopeDashboardId is { } dashboardId && Groups.FirstOrDefault(group => group.Id == dashboardId) is { } dashboard)
            _dashboardActivation.RefreshSettledLoadProgress(dashboard);

        if (e.PropertyName == nameof(LogTabViewModel.IsAwaitingByteFilter))
            SearchPanel.RefreshLoadFreezeState();

        if (e.PropertyName is nameof(LogTabViewModel.IsIndexReady) or
            nameof(LogTabViewModel.IsOpenReady) or nameof(LogTabViewModel.IsLoading) or nameof(LogTabViewModel.HasLoadError))
        {
            SearchPanel.RefreshLoadFreezeState();
            FilterPanel.RefreshLoadFreezeState();
        }

        if (e.PropertyName == nameof(LogTabViewModel.CustomDisplayName))
            OnPropertyChanged(nameof(AdHocMemberFiles));

        if (e.PropertyName == nameof(LogTabViewModel.ViewportRefreshToken))
            ClearDashboardMemberBatchSelection();

        if (e.PropertyName == nameof(LogTabViewModel.FileSizeBytes))
        {
            _dashboardActivation.UpdateMemberFileSize(tab);
            OnPropertyChanged(nameof(AdHocMemberFiles));
        }
        else if (e.PropertyName is nameof(LogTabViewModel.FileId) or
            nameof(LogTabViewModel.HasLoadError))
        {
            OnPropertyChanged(nameof(AdHocMemberFiles));
            var request = new TabMemberRefreshRequest(
                false,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [tab.FileId] = tab.FilePath
                });
            _ = QueueTabMemberRefreshRequest(request);
        }
    }

    private IReadOnlyList<LogTabViewModel> GetAdHocTabs()
    {
        if (_dashboardActivation.TryGetAdHocEffectivePaths(out var adHocEffectivePaths))
        {
            return _tabWorkspace.OrderTabsForDisplay(
                Tabs.Where(tab => tab.IsAdHocScope && adHocEffectivePaths.Contains(tab.FilePath)));
        }

        return _tabWorkspace.OrderTabsForDisplay(GetNormalAdHocTabs());
    }

    private IReadOnlyList<LogTabViewModel> GetNormalAdHocTabs()
        => Tabs
            .Where(tab => tab.IsAdHocScope)
            .ToList();

    private IReadOnlyList<LogTabViewModel> GetTabsForCurrentScope()
    {
        if (string.IsNullOrEmpty(ActiveDashboardId))
            return GetNormalAdHocTabs();

        return Tabs
            .Where(tab => string.Equals(tab.ScopeDashboardId, ActiveDashboardId, StringComparison.Ordinal))
            .ToList();
    }

    private string GetAdHocScopeLabel()
    {
        var modifierLabel = _dashboardActivation.GetAdHocModifierLabel();
        return string.IsNullOrWhiteSpace(modifierLabel)
            ? "Ad Hoc"
            : $"Ad Hoc [{modifierLabel}]";
    }

    private async Task OpenPathsInCurrentScopeAsync(IEnumerable<string> filePaths)
    {
        var paths = filePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
            return;

        using (var loadingLease = BeginWorkspaceLoading(BuildOpenFilesLoadingStatus(processedCount: 0, paths.Count)))
        {
            BeginTabCollectionNotificationSuppression();
            try
            {
                for (var i = 0; i < paths.Count; i++)
                {
                    await OpenFilePathInScopeAsync(
                        paths[i],
                        ActiveDashboardId,
                        reloadIfLoadError: true,
                        activateTab: false,
                        deferVisibilityRefresh: true);
                    loadingLease.SetStatus(BuildOpenFilesLoadingStatus(i + 1, paths.Count));
                }
            }
            finally
            {
                await EndTabCollectionNotificationSuppressionAsync();
            }
        }

        EnsureSelectedTabInCurrentScope();
    }

    internal void NotifyFilteredTabsChanged()
    {
        var filteredTabs = BuildFilteredTabsSnapshot();
        _filteredTabsSnapshot = filteredTabs;
        _tabWorkspace.UpdateTabVisibilityStates(filteredTabs);
        OnPropertyChanged(nameof(FilteredTabs));
        OnPropertyChanged(nameof(IsCurrentScopeEmpty));
        OnPropertyChanged(nameof(ShouldShowEmptyState));
        NotifyScopeMetadataChanged();

        if (SelectedTab != null && !filteredTabs.Contains(SelectedTab))
            SelectedTab = filteredTabs.FirstOrDefault();
        else if (SelectedTab == null && filteredTabs.Count > 0)
            SelectedTab = filteredTabs[0];

        SearchPanel.OnScopeContextChanged();
        FilterPanel.OnScopeContextChanged();
    }

    internal void NotifyScopeMetadataChanged()
    {
        if (!CanExpandAdHoc && IsAdHocExpanded)
            IsAdHocExpanded = false;

        OnPropertyChanged(nameof(AdHocMemberTabs));
        OnPropertyChanged(nameof(AdHocMemberFiles));
        OnPropertyChanged(nameof(CanExpandAdHoc));
        OnPropertyChanged(nameof(CurrentScopeLabel));
        OnPropertyChanged(nameof(CurrentScopeSummaryText));
        OnPropertyChanged(nameof(AdHocScopeChipText));
        OnPropertyChanged(nameof(EmptyStateText));
        OnPropertyChanged(nameof(TabCountText));
    }

    internal void ActivateAdHocScope()
    {
        if (!AreDashboardNavigationActionsEnabled)
            return;

        ActivateAdHocScopeCore();
    }

    internal void ExitDashboardScopeIfCurrentDashboardFinishedEmpty(string dashboardId)
    {
        if (!string.Equals(ActiveDashboardId, dashboardId, StringComparison.Ordinal))
            return;

        if (BuildFilteredTabsSnapshot().Count > 0)
            return;

        ActivateAdHocScopeCore();
    }

    private void ActivateAdHocScopeCore()
    {
        ClearDashboardMemberBatchSelection();
        ActiveDashboardId = null;
        ClearGroupSelection();
        NotifyFilteredTabsChanged();
    }

    private void ClearGroupSelection()
    {
        foreach (var group in Groups)
            group.IsSelected = false;
    }

    private void SelectDashboard(LogGroupViewModel dashboard)
    {
        ClearDashboardMemberBatchSelection();
        ClearGroupSelection();
        dashboard.IsSelected = true;
    }

    private bool DashboardContainsFile(string dashboardId, string fileId)
    {
        return Groups.Any(group =>
            group.Kind == LogGroupKind.Dashboard &&
            string.Equals(group.Id, dashboardId, StringComparison.Ordinal) &&
            group.Model.FileIds.Contains(fileId));
    }

    private LogGroupViewModel? FindContainingDashboard(string fileId)
    {
        return Groups.FirstOrDefault(group =>
            group.Kind == LogGroupKind.Dashboard &&
            group.Model.FileIds.Contains(fileId));
    }

    partial void OnIsDashboardLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLoadAffectingActionFrozen));
        OnPropertyChanged(nameof(AreLoadAffectingActionsEnabled));
        OnPropertyChanged(nameof(AreDashboardNavigationActionsEnabled));
        OnPropertyChanged(nameof(IsCurrentDashboardLoading));
        SearchPanel.RefreshLoadFreezeState();
        FilterPanel.RefreshLoadFreezeState();
    }

    partial void OnActiveDashboardIdChanged(string? value)
    {
        _scopeNavigationRevision++;
        _tabWorkspace.SetForegroundDashboard(value);
        NotifyDashboardLoadStateChanged();
        OnPropertyChanged(nameof(CanAddFilesToActiveDashboard));
        OnPropertyChanged(nameof(IsAdHocScopeActive));
        NotifyScopeMetadataChanged();
    }

    partial void OnActiveDashboardIdChanging(string? value)
    {
        var nextScopeKey = WorkspaceScopeKey.FromDashboardId(value);
        SearchPanel.OnScopeChanging(nextScopeKey);
        FilterPanel.OnScopeChanging(nextScopeKey);
    }

    partial void OnSelectedTabChanging(LogTabViewModel? value)
    {
        SelectedTab?.SetViewportSelected(false);
    }

    partial void OnSelectedTabChanged(LogTabViewModel? value)
    {
        value?.SetViewportSelected(true);
        NotifyDashboardLoadStateChanged();
        _ = value?.SynchronizeViewportCapacityAsync();
        OnPropertyChanged(nameof(ShouldShowEmptyState));
        OnPropertyChanged(nameof(AdHocMemberFiles));
        SearchPanel.OnSelectedTabChanged(value);
        FilterPanel.OnSelectedTabChanged(value);
        if (!IsShuttingDown)
            _tabWorkspace.UpdateVisibleTabTailingModes();

        _dashboardActivation.UpdateSelectedMemberFileHighlights();
    }

    internal void NotifyDashboardLoadStateChanged()
    {
        OnPropertyChanged(nameof(IsCurrentDashboardLoading));
        SearchPanel.RefreshLoadFreezeState();
        FilterPanel.RefreshLoadFreezeState();
        var dashboard = GetActiveDashboard();
        DashboardLoadingStatusText = dashboard?.RowLoadStatus ?? string.Empty;
    }

    internal void SetBackgroundTailingThrottle(bool enabled)
        => SetTailingActivityState(enabled ? TailingActivityState.Minimized : TailingActivityState.RestoredForeground);

    internal void SetTailingActivityState(TailingActivityState state)
    {
        if (IsShuttingDown || _tailingActivityState == state)
            return;

        _tailingActivityState = state;
        _tabWorkspace.SetTailingActivityState(state);
    }

    internal WorkspaceScopeSnapshot GetActiveScopeSnapshot()
    {
        var openTabs = GetFilteredTabsSnapshot()
            .Select(tab => new WorkspaceOpenTabSnapshot(tab))
            .ToList();

        return new WorkspaceScopeSnapshot(
            WorkspaceScopeKey.FromDashboardId(ActiveDashboardId),
            openTabs,
            GetEffectiveScopeMembershipSnapshot(openTabs));
    }

    private IReadOnlyList<WorkspaceScopeMemberSnapshot> GetEffectiveScopeMembershipSnapshot(
        IReadOnlyList<WorkspaceOpenTabSnapshot> openTabs)
    {
        if (string.IsNullOrEmpty(ActiveDashboardId))
            return BuildAdHocScopeMembershipSnapshot(openTabs);

        var activeDashboard = GetActiveDashboard();
        if (activeDashboard != null && activeDashboard.MemberFiles.Count > 0)
        {
            return activeDashboard.MemberFiles
                .Select(member => new WorkspaceScopeMemberSnapshot(member.FileId, member.FilePath))
                .ToList();
        }

        if (_dashboardActivation.TryGetDashboardEffectivePaths(ActiveDashboardId, out var effectivePaths))
            return BuildMembershipSnapshotFromPaths(effectivePaths, openTabs);

        return BuildMembershipSnapshotFromOpenTabs(openTabs);
    }

    private IReadOnlyList<WorkspaceScopeMemberSnapshot> BuildAdHocScopeMembershipSnapshot(
        IReadOnlyList<WorkspaceOpenTabSnapshot> openTabs)
    {
        if (_dashboardActivation.TryGetAdHocEffectivePaths(out var effectivePaths))
            return BuildMembershipSnapshotFromPaths(effectivePaths, openTabs);

        return BuildMembershipSnapshotFromOpenTabs(openTabs);
    }

    private static IReadOnlyList<WorkspaceScopeMemberSnapshot> BuildMembershipSnapshotFromOpenTabs(
        IReadOnlyList<WorkspaceOpenTabSnapshot> openTabs)
    {
        return openTabs
            .Select(tab => new WorkspaceScopeMemberSnapshot(tab.FileId, tab.FilePath))
            .ToList();
    }

    private static IReadOnlyList<WorkspaceScopeMemberSnapshot> BuildMembershipSnapshotFromPaths(
        IReadOnlySet<string> effectivePaths,
        IReadOnlyList<WorkspaceOpenTabSnapshot> openTabs)
    {
        var membership = new List<WorkspaceScopeMemberSnapshot>(effectivePaths.Count);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var openTabsByPath = openTabs
            .GroupBy(tab => tab.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var openTab in openTabs)
        {
            if (effectivePaths.Contains(openTab.FilePath) && seenPaths.Add(openTab.FilePath))
                membership.Add(new WorkspaceScopeMemberSnapshot(openTab.FileId, openTab.FilePath));
        }

        foreach (var effectivePath in effectivePaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            if (!seenPaths.Add(effectivePath))
                continue;

            if (openTabsByPath.TryGetValue(effectivePath, out var openTab))
                membership.Add(new WorkspaceScopeMemberSnapshot(openTab.FileId, openTab.FilePath));
            else
                membership.Add(new WorkspaceScopeMemberSnapshot(string.Empty, effectivePath));
        }

        return membership;
    }

    partial void OnGlobalAutoScrollEnabledChanged(bool value)
    {
        var syncVersion = Interlocked.Increment(ref _autoScrollSyncVersion);
        foreach (var tab in Tabs)
            tab.AutoScrollEnabled = value;

        if (value)
            AutoScrollSyncTask = SyncTabsToAutoScrollBottomAsync(syncVersion);
    }

    partial void OnDashboardTreeFilterChanged(string value)
        => _dashboardWorkspace.ApplyDashboardTreeFilter();

    internal LogTabViewModel? FindTabInScope(string filePath, string? scopeDashboardId)
        => _tabWorkspace.FindOpenTab(filePath, scopeDashboardId);

    internal Task OpenFilePathInScopeAsync(
        string filePath,
        string? scopeDashboardId,
        bool reloadIfLoadError = false,
        bool activateTab = true,
        bool deferVisibilityRefresh = false,
        CancellationToken ct = default)
        => OpenFilePathInScopeAsync(filePath, scopeDashboardId, reloadIfLoadError, activateTab, deferVisibilityRefresh, ct, null);

    private async Task OpenFilePathInScopeAsync(
        string filePath,
        string? scopeDashboardId,
        bool reloadIfLoadError,
        bool activateTab,
        bool deferVisibilityRefresh,
        CancellationToken ct,
        Action<LogTabViewModel>? onAdHocPlaceholder)
    {
        if (scopeDashboardId != null)
        {
            ct.ThrowIfCancellationRequested();
            var navigationRevision = _scopeNavigationRevision;
            var selectionRevision = _dashboardMemberSelectionRevision;
            await _dashboardActivation.OpenDashboardMemberAsync(scopeDashboardId, filePath,
                (scopeCt, supersededByRollover) => _tabWorkspace.OpenFilePathAsync(filePath, scopeDashboardId, _settings,
                    reloadIfLoadError, activateTab: false, deferVisibilityRefresh, scopeCt, supersededByRollover)).WaitAsync(ct);
            if (activateTab && !IsShuttingDown && navigationRevision == _scopeNavigationRevision &&
                selectionRevision == _dashboardMemberSelectionRevision && FindTabInScope(filePath, scopeDashboardId) is { } tab)
                SelectedTab = tab;
            return;
        }

        await _tabWorkspace.OpenFilePathAsync(
            filePath,
            scopeDashboardId,
            _settings,
            reloadIfLoadError,
            activateTab,
            deferVisibilityRefresh,
            ct,
            onAdHocPlaceholder: onAdHocPlaceholder);
    }

    internal void BeginDashboardLoadCycle(string dashboardId) => _tabWorkspace.BeginDashboardLoadCycle(dashboardId);

    private async Task<LogTabViewModel?> WaitForDashboardMemberPlaceholderAsync(LogGroupViewModel group, string path, Task load)
    {
        var created = new TaskCompletionSource<LogTabViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed(object? sender, NotifyCollectionChangedEventArgs args)
        {
            var tab = FindTabInScope(path, group.Id);
            if (tab != null) created.TrySetResult(tab);
        }
        Tabs.CollectionChanged += Changed;
        try
        {
            Changed(null, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            var completed = await Task.WhenAny(created.Task, load);
            if (completed == created.Task)
                return await created.Task;
            await load;
            return FindTabInScope(path, group.Id);
        }
        finally { Tabs.CollectionChanged -= Changed; }
    }

    internal Task<TabWorkspaceService.PreparedTabOpen?> CreateDashboardPlaceholderAsync(
        string filePath, string dashboardId, CancellationToken ct)
        => _tabWorkspace.CreateDashboardPlaceholderAsync(filePath, dashboardId, _settings, ct);

    internal Task CompleteDashboardPlaceholderAsync(TabWorkspaceService.PreparedTabOpen prepared, CancellationToken ct)
        => _tabWorkspace.CompleteDeferredFileOpenAsync(prepared, ct);

    private Task<string?> ResolveTargetScopeDashboardIdForOpenAsync(string filePath, string? dashboardId)
        => ResolveTargetScopeDashboardIdAsync(filePath, ScopeResolutionMode.Open, dashboardId);

    private Task<string?> ResolveTargetScopeDashboardIdForNavigationAsync(string filePath)
        => ResolveTargetScopeDashboardIdAsync(filePath, ScopeResolutionMode.Navigation, ActiveDashboardId);

    private async Task<string?> ResolveTargetScopeDashboardIdAsync(string filePath, ScopeResolutionMode mode, string? dashboardId)
    {
        if (mode == ScopeResolutionMode.Navigation &&
            FindTabInScope(filePath, dashboardId) != null)
        {
            return dashboardId;
        }

        var fileId = await TryResolveFileIdByPathAsync(filePath);
        if (!string.IsNullOrEmpty(dashboardId))
        {
            if (_dashboardActivation.TryGetDashboardEffectivePaths(dashboardId, out var effectivePaths) &&
                effectivePaths.Contains(filePath))
            {
                return dashboardId;
            }

            if (!string.IsNullOrEmpty(fileId) &&
                DashboardContainsFile(dashboardId, fileId) &&
                CanOpenPhysicalPathInDashboard(dashboardId, fileId, filePath))
            {
                return dashboardId;
            }
        }
        else if (mode == ScopeResolutionMode.Navigation &&
                 _dashboardActivation.TryGetAdHocEffectivePaths(out var adHocEffectivePaths) &&
                 adHocEffectivePaths.Contains(filePath))
        {
            return null;
        }

        var modifierDashboardId = _dashboardActivation.FindDashboardForModifierPath(filePath);
        if (!string.IsNullOrEmpty(modifierDashboardId))
            return modifierDashboardId;

        if (_dashboardActivation.IsAdHocModifierPath(filePath))
            return null;

        if (!string.IsNullOrEmpty(fileId))
        {
            var containingGroup = FindContainingDashboard(fileId);
            if (containingGroup != null && CanOpenPhysicalPathInDashboard(containingGroup.Id, fileId, filePath))
                return containingGroup.Id;
        }

        return null;
    }

    private enum ScopeResolutionMode
    {
        Open,
        Navigation
    }

    private bool CanOpenPhysicalPathInDashboard(string dashboardId, string fileId, string filePath)
    {
        var member = Groups.FirstOrDefault(group => group.Id == dashboardId)?.MemberFiles
            .FirstOrDefault(row => row.FileId == fileId);
        return member?.FollowsDailyFilename != true ||
               string.Equals(member.FilePath, filePath, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> TryResolveFileIdByPathAsync(string filePath)
    {
        var entriesByPath = await _fileCatalogService.GetByPathsAsync(new[] { filePath });
        return entriesByPath.TryGetValue(filePath, out var entry)
            ? entry.Id
            : null;
    }

    private async Task SyncTabsToAutoScrollBottomAsync(int syncVersion)
    {
        var tabs = Tabs.Select(tab => (Tab: tab, Guard: tab.CaptureAutomaticViewportGuard())).ToList();
        foreach (var (tab, guard) in tabs)
        {
            if (IsShuttingDown ||
                !GlobalAutoScrollEnabled ||
                Volatile.Read(ref _autoScrollSyncVersion) != syncVersion)
            {
                return;
            }

            if (guard == null || tab.IsShutdownOrDisposed || tab.IsLoading || !tab.HasReadableFile)
                continue;

            await tab.MoveViewportToBottomAsync(guard.Value);
        }
    }
}
