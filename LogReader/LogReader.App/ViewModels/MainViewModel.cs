namespace LogReader.App.ViewModels;

using System.Collections.ObjectModel;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogReader.App.Services;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;

public partial class MainViewModel : ObservableObject, ILogWorkspaceContext, ITabWorkspaceHost, IDashboardWorkspaceHost, IDisposable
{
    private const double DefaultGroupsPanelWidth = 220;
    private const double DefaultSearchPanelHeight = 260;
    internal const double CollapsedGroupsPanelWidth = 32;
    internal const double CollapsedSearchPanelHeight = 32;
    internal const double GroupsPanelSnapThreshold = 56;
    internal const double SearchPanelSnapThreshold = 56;
    private const double MinRememberedSearchPanelHeight = 36;
    private static readonly TimeSpan DefaultLifecycleSweepInterval = TimeSpan.FromSeconds(30);
    private readonly ILogGroupRepository _groupRepo;
    private readonly ISearchService _searchService;
    private readonly ISettingsRepository _settingsRepo;
    private readonly IFileTailService _tailService;
    private readonly IEncodingDetectionService _encodingDetectionService;
    private readonly IFileDialogService _fileDialogService;
    private readonly IMessageBoxService _messageBoxService;
    private readonly ISettingsDialogService _settingsDialogService;
    private readonly IBulkOpenPathsDialogService _bulkOpenPathsDialogService;
    private readonly IDashboardTargetPickerDialogService _dashboardTargetPickerDialogService;
    private readonly IMcpHelpDialogService _mcpHelpDialogService;
    private readonly Func<ISettingsRepository, SettingsViewModel> _settingsViewModelFactory;
    private readonly ILogAppearanceService _logAppearanceService;
    private readonly ITabLifecycleScheduler _tabLifecycleScheduler;
    private readonly WorkspaceServices _workspaceServices;
    internal WorkspaceServices WorkspaceServices => _workspaceServices;
    private readonly LogFileCatalogService _fileCatalogService;
    private readonly TabWorkspaceService _tabWorkspace;
    private readonly DashboardActivationService _dashboardActivation;
    private readonly DashboardWorkspaceService _dashboardWorkspace;
    private readonly RuntimePersistedStateRecoveryExecutor _runtimeRecoveryExecutor;
    private readonly TabCollectionRefreshCoordinator _tabCollectionRefreshCoordinator = new();
    private readonly TabMemberRefreshScheduler _tabMemberRefreshScheduler;
    private readonly SearchFilterSharedOptions _searchFilterSharedOptions = new();
    private readonly IDisposable? _tabLifecycleRegistration;
    private IReadOnlyList<LogTabViewModel> _filteredTabsSnapshot = Array.Empty<LogTabViewModel>();

    private AppSettings _settings = new();
    private int _autoScrollSyncVersion;
    internal Task AutoScrollSyncTask { get; private set; } = Task.CompletedTask;
    private TailingActivityState _tailingActivityState;
    public ObservableCollection<LogTabViewModel> Tabs { get; } = new();
    public ObservableCollection<LogGroupViewModel> Groups { get; } = new();
    public SearchPanelViewModel SearchPanel { get; }
    public FilterPanelViewModel FilterPanel { get; }

    [ObservableProperty]
    private LogTabViewModel? _selectedTab;

    [ObservableProperty]
    private string? _activeDashboardId;

    [ObservableProperty]
    private bool _isGroupsPanelOpen = true;

    [ObservableProperty]
    private bool _isSearchPanelOpen = true;

    [ObservableProperty]
    private double _groupsPanelWidth = DefaultGroupsPanelWidth;

    [ObservableProperty]
    private double _searchPanelHeight = DefaultSearchPanelHeight;

    [ObservableProperty]
    private bool _globalAutoScrollEnabled = true;

    [ObservableProperty]
    private string _dashboardTreeFilter = string.Empty;

    [ObservableProperty]
    private bool _isDashboardLoading;

    [ObservableProperty]
    private bool _isAdHocExpanded;

    [ObservableProperty]
    private string _dashboardLoadingStatusText = string.Empty;

    [ObservableProperty]
    private int _viewportRefreshVersion;

    private int _dashboardLoadDepth;
    private long _scopeNavigationRevision;
    private long _directOpenSelectionRevision;
    private readonly CancellationTokenSource _directOpenShutdown = new();
    private readonly HashSet<Task> _directOpenTasks = new();
    private bool _showingOpenFileDialog;
    private int _shutdownStarted;
    private bool _disposed;
    private Task _shutdownCleanupTask = Task.CompletedTask;
    private Task _disposeCleanupTask = Task.CompletedTask;
    internal Task ShutdownTask => Task.WhenAll(_workspaceServices.ShutdownTask, _tabMemberRefreshScheduler.ShutdownTask,
        SearchPanel.ShutdownTask, _shutdownCleanupTask, _disposeCleanupTask, DrainDailyFilenameRefreshForShutdownAsync(),
        Task.WhenAll(_directOpenTasks));
    private bool _isDashboardTreeRenameCommitPending;
    private LogGroupViewModel? _pendingDashboardTreeRenameGroup;

    internal bool IsShuttingDown => Volatile.Read(ref _shutdownStarted) != 0;
    internal int DashboardLoadDepth
    {
        get => _dashboardLoadDepth;
        set => _dashboardLoadDepth = value;
    }

    public bool ShowFullPathsInDashboard => _settings.ShowFullPathsInDashboard;

    public IEnumerable<LogTabViewModel> FilteredTabs => _filteredTabsSnapshot;

    public bool IsAdHocScopeActive => string.IsNullOrEmpty(ActiveDashboardId);

    public bool IsLoadAffectingActionFrozen => IsDashboardLoading;

    public bool AreLoadAffectingActionsEnabled => !IsLoadAffectingActionFrozen;

    public bool AreDashboardNavigationActionsEnabled => !IsShuttingDown;

    public bool IsCurrentDashboardLoading => GetActiveDashboard()?.IsDashboardBusy == true;

    public bool IsCurrentScopeEmpty => _filteredTabsSnapshot.Count == 0;

    public bool ShouldShowEmptyState => SelectedTab == null && IsCurrentScopeEmpty;

    public string CurrentScopeLabel
    {
        get
        {
            if (IsAdHocScopeActive)
                return GetAdHocScopeLabel();

            var activeName = Groups.FirstOrDefault(g => g.Id == ActiveDashboardId)?.DisplayName;
            return string.IsNullOrWhiteSpace(activeName) ? "Dashboard" : activeName;
        }
    }

    public string CurrentScopeSummaryText => $"Scope: {CurrentScopeLabel} ({_filteredTabsSnapshot.Count})";

    public string AppVersionText => GetAppVersion();

    public string AdHocScopeChipText => $"{GetAdHocScopeLabel()} ({GetAdHocTabs().Count})";

    public IReadOnlyList<LogTabViewModel> AdHocMemberTabs => GetAdHocTabs();

    public IReadOnlyList<GroupFileMemberViewModel> AdHocMemberFiles => AdHocMemberTabs
        .Select(tab => new GroupFileMemberViewModel(
            tab.FileId,
            tab.FileName,
            tab.FilePath,
            ShowFullPathsInDashboard,
            isActiveDisplayed: ReferenceEquals(tab, SelectedTab),
            fileSizeText: GroupFileMemberViewModel.CreateFileSizeText(tab),
            customDisplayName: tab.CustomDisplayName))
        .ToList();

    public bool CanExpandAdHoc => AdHocMemberTabs.Count > 0;

    public string EmptyStateText
    {
        get
        {
            if (Tabs.Count == 0)
                return "Drag log files here to open them, or create a dashboard on the left and add files";

            if (IsAdHocScopeActive)
                return $"No {CurrentScopeLabel} tabs. Open a file that is not assigned to a dashboard, or select a dashboard on the left.";

            return $"\"{CurrentScopeLabel}\" has no open tabs. Open files from the dashboard tree, or switch back to Ad Hoc.";
        }
    }

    public string TabCountText
    {
        get
        {
            var total = Tabs.Count;
            if (IsAdHocScopeActive)
                return $"{_filteredTabsSnapshot.Count} of {total} tabs ({GetAdHocScopeLabel()})";

            return $"{_filteredTabsSnapshot.Count} of {total} tabs (Dashboard)";
        }
    }

    public bool CanAddFilesToActiveDashboard => GetActiveDashboard() != null;

    public MainViewModel(
        ILogFileRepository fileRepo,
        ILogGroupRepository groupRepo,
        ISettingsRepository settingsRepo,
        ILogReaderService logReader,
        ISearchService searchService,
        IFileTailService tailService,
        IEncodingDetectionService encodingDetectionService,
        bool enableLifecycleTimer = true,
        IFileDialogService? fileDialogService = null,
        IMessageBoxService? messageBoxService = null,
        ISettingsDialogService? settingsDialogService = null,
        IBulkOpenPathsDialogService? bulkOpenPathsDialogService = null,
        Func<ISettingsRepository, SettingsViewModel>? settingsViewModelFactory = null,
        IDashboardTargetPickerDialogService? dashboardTargetPickerDialogService = null,
        IMcpHelpDialogService? mcpHelpDialogService = null,
        IUiStateRepository? uiStateRepository = null)
        : this(fileRepo, groupRepo, settingsRepo, logReader, searchService, tailService, encodingDetectionService,
            enableLifecycleTimer, fileDialogService, messageBoxService, settingsDialogService, bulkOpenPathsDialogService,
            settingsViewModelFactory, persistedStateRecoveryCoordinator: null, workspaceFactory: null,
            logAppearanceService: null, tabLifecycleScheduler: null, fileCatalogService: null,
            tabWorkspace: null, dashboardWorkspace: null, dashboardActivation: null,
            dashboardTargetPickerDialogService, mcpHelpDialogService, uiDispatcher: null, uiStateRepository)
    {
    }

    internal MainViewModel(
        ILogFileRepository fileRepo,
        ILogGroupRepository groupRepo,
        ISettingsRepository settingsRepo,
        ILogReaderService logReader,
        ISearchService searchService,
        IFileTailService tailService,
        IEncodingDetectionService encodingDetectionService,
        bool enableLifecycleTimer,
        IFileDialogService? fileDialogService,
        IMessageBoxService? messageBoxService,
        ISettingsDialogService? settingsDialogService,
        IBulkOpenPathsDialogService? bulkOpenPathsDialogService,
        Func<ISettingsRepository, SettingsViewModel>? settingsViewModelFactory,
        IPersistedStateRecoveryCoordinator? persistedStateRecoveryCoordinator,
        IWorkspaceServicesFactory? workspaceFactory,
        ILogAppearanceService? logAppearanceService,
        ITabLifecycleScheduler? tabLifecycleScheduler,
        LogFileCatalogService? fileCatalogService,
        TabWorkspaceService? tabWorkspace,
        DashboardWorkspaceService? dashboardWorkspace,
        DashboardActivationService? dashboardActivation = null,
        IDashboardTargetPickerDialogService? dashboardTargetPickerDialogService = null,
        IMcpHelpDialogService? mcpHelpDialogService = null,
        IUiDispatcher? uiDispatcher = null,
        IUiStateRepository? uiStateRepository = null)
        : this(
            groupRepo,
            settingsRepo,
            searchService,
            tailService,
            encodingDetectionService,
            enableLifecycleTimer,
            MainViewModelCompositionBuilder.Create(
                fileRepo,
                groupRepo,
                settingsRepo,
                logReader,
                tailService,
                encodingDetectionService,
                fileDialogService,
                messageBoxService,
                settingsDialogService,
                bulkOpenPathsDialogService,
                dashboardTargetPickerDialogService,
                mcpHelpDialogService,
                settingsViewModelFactory,
                workspaceFactory,
                logAppearanceService,
                tabLifecycleScheduler,
                fileCatalogService,
                tabWorkspace,
                dashboardWorkspace,
                dashboardActivation,
                persistedStateRecoveryCoordinator,
                uiDispatcher,
                uiStateRepository))
    {
    }

    private MainViewModel(
        ILogGroupRepository groupRepo,
        ISettingsRepository settingsRepo,
        ISearchService searchService,
        IFileTailService tailService,
        IEncodingDetectionService encodingDetectionService,
        bool enableLifecycleTimer,
        MainViewModelComposition composition)
    {
        _groupRepo = groupRepo;
        _settingsRepo = settingsRepo;
        _searchService = searchService;
        _tailService = tailService;
        _encodingDetectionService = encodingDetectionService;
        _fileDialogService = composition.FileDialogService;
        _messageBoxService = composition.MessageBoxService;
        _settingsDialogService = composition.SettingsDialogService;
        _bulkOpenPathsDialogService = composition.BulkOpenPathsDialogService;
        _dashboardTargetPickerDialogService = composition.DashboardTargetPickerDialogService;
        _mcpHelpDialogService = composition.McpHelpDialogService;
        _settingsViewModelFactory = composition.SettingsViewModelFactory;
        _logAppearanceService = composition.LogAppearanceService;
        _tabLifecycleScheduler = composition.TabLifecycleScheduler;
        _workspaceServices = composition.WorkspaceFactory.Create(this, this);
        _fileCatalogService = _workspaceServices.Catalog;
        _tabWorkspace = _workspaceServices.Tabs;
        _dashboardActivation = _workspaceServices.Activation;
        _dashboardWorkspace = _workspaceServices.Dashboards;
        var priorRefresh = _dashboardActivation.QueueMemberRefresh;
        var priorDispatcher = _dashboardActivation.MembershipDispatcher;
        SearchPanelViewModel? searchPanel = null;
        FilterPanelViewModel? filterPanel = null;
        TabMemberRefreshScheduler? memberRefresh = null;
        IDisposable? registration = null;
        try
        {
            ConfigureUiState(composition.UiStateRepository, composition.UiDispatcher);
            _runtimeRecoveryExecutor = new RuntimePersistedStateRecoveryExecutor(
                composition.RecoveryCoordinator, _messageBoxService, RefreshRecoveredStoreStateAsync);
            _tabMemberRefreshScheduler = memberRefresh = new TabMemberRefreshScheduler(RunTabMemberRefreshAsync);
            _dashboardActivation.QueueMemberRefresh = QueueTabMemberRefreshRequest;
            _dashboardActivation.MembershipDispatcher = composition.UiDispatcher;
            SearchPanel = searchPanel = new SearchPanelViewModel(searchService, this, _searchFilterSharedOptions, composition.UiDispatcher);
            FilterPanel = filterPanel = new FilterPanelViewModel(searchService, this, _searchFilterSharedOptions);
            FilterPanel.FilterApplicabilityChanged += FilterPanel_FilterApplicabilityChanged;
            Tabs.CollectionChanged += Tabs_CollectionChanged;
            NotifyFilteredTabsChanged();

            // Construction barrier: graph, panels, persistence and host forwarding are valid.
            // Even a scheduler that invokes the callback synchronously sees a complete shell.
            if (enableLifecycleTimer)
            {
                _tabLifecycleRegistration = registration = _tabLifecycleScheduler.ScheduleRecurring(
                    DefaultLifecycleSweepInterval, DefaultLifecycleSweepInterval, RunTabLifecycleMaintenance);
                if (IsShuttingDown)
                {
                    var stoppedRegistration = registration;
                    registration = null;
                    _tabLifecycleRegistration = null;
                    stoppedRegistration.Dispose();
                }
            }
        }
        catch (Exception constructionError)
        {
            var cleanupErrors = new List<Exception>();
            void Cleanup(Action action)
            {
                try { action(); }
                catch (Exception error) { cleanupErrors.Add(error); }
            }
            Cleanup(() => registration?.Dispose());
            Tabs.CollectionChanged -= Tabs_CollectionChanged;
            if (filterPanel != null) filterPanel.FilterApplicabilityChanged -= FilterPanel_FilterApplicabilityChanged;
            Cleanup(() => searchPanel?.Dispose());
            Cleanup(() => filterPanel?.Dispose());
            Cleanup(() => memberRefresh?.Shutdown());
            _dashboardWorkspace.ExpansionStateChanged -= DashboardExpansionStateChanged;
            Cleanup(() => _uiStatePersistence?.Dispose());
            _dashboardActivation.QueueMemberRefresh = priorRefresh;
            _dashboardActivation.MembershipDispatcher = priorDispatcher;
            Cleanup(_workspaceServices.AbortConstruction);
            if (cleanupErrors.Count > 0)
                throw new AggregateException("Shell construction failed and cleanup also reported errors.", new[] { constructionError }.Concat(cleanupErrors));
            throw;
        }
    }

    private IReadOnlyList<LogTabViewModel> BuildFilteredTabsSnapshot()
    {
        if (!string.IsNullOrEmpty(ActiveDashboardId) &&
            _dashboardActivation.TryGetDashboardEffectivePaths(ActiveDashboardId, out var dashboardEffectivePaths))
        {
            var tabs = Tabs.Where(tab =>
                string.Equals(tab.ScopeDashboardId, ActiveDashboardId, StringComparison.Ordinal) &&
                dashboardEffectivePaths.Contains(tab.FilePath));
            var dashboard = GetActiveDashboard();
            if (dashboard == null || _dashboardActivation.HasDashboardModifier(dashboard.Id))
                return _tabWorkspace.OrderTabsForDisplay(tabs);

            return _tabWorkspace.OrderTabsForDashboardDisplay(tabs,
                dashboard.MemberFiles.Where(member => !member.HasPathResolutionError).Select(member => member.FilePath),
                orderByPath: true);
        }

        if (string.IsNullOrEmpty(ActiveDashboardId) &&
            _dashboardActivation.TryGetAdHocEffectivePaths(out var adHocEffectivePaths))
        {
            return _tabWorkspace.OrderTabsForDisplay(
                Tabs.Where(tab => tab.IsAdHocScope && adHocEffectivePaths.Contains(tab.FilePath)));
        }

        if (string.IsNullOrEmpty(ActiveDashboardId))
            return _tabWorkspace.OrderTabsForDisplay(GetNormalAdHocTabs());

        var activeDashboard = GetActiveDashboard();
        if (activeDashboard == null)
            return _tabWorkspace.OrderTabsForDisplay(GetTabsForCurrentScope());

        var scopedTabs = GetTabsForCurrentScope();
        var memberFiles = activeDashboard.MemberFiles.ToList();
        var memberFileIds = activeDashboard.Model.FileIds.ToHashSet(StringComparer.Ordinal);
        if (memberFiles.Count > 0)
        {
            var memberPaths = memberFiles
                .Select(member => member.FilePath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            scopedTabs = scopedTabs
                .Where(tab => memberFileIds.Contains(tab.FileId) || memberPaths.Contains(tab.FilePath))
                .ToList();
        }
        else
        {
            scopedTabs = scopedTabs
                .Where(tab => memberFileIds.Contains(tab.FileId))
                .ToList();
        }

        return _tabWorkspace.OrderTabsForDashboardDisplay(scopedTabs, activeDashboard.Model.FileIds);
    }

    public bool CanOpenLogFiles => !IsShuttingDown && !_showingOpenFileDialog;

    [RelayCommand(CanExecute = nameof(CanOpenLogFiles), AllowConcurrentExecutions = true)]
    private async Task OpenFile()
    {
        if (!CanOpenLogFiles)
            return;

        OpenFileDialogResult result;
        _showingOpenFileDialog = true;
        NotifyCanOpenLogFilesChanged();
        try
        {
            result = _fileDialogService.ShowOpenFileDialog(
                new OpenFileDialogRequest(
                    "Open Log File",
                    "Log Files (*.log;*.txt)|*.log;*.txt|All Files (*.*)|*.*",
                    Multiselect: true,
                    InitialDirectory: GetDefaultOpenDirectory()));
        }
        finally
        {
            _showingOpenFileDialog = false;
            NotifyCanOpenLogFilesChanged();
        }

        if (result.Accepted)
            await OpenFilePathsAsync(result.FileNames);
    }

    private void NotifyCanOpenLogFilesChanged()
    {
        OnPropertyChanged(nameof(CanOpenLogFiles));
        OpenFileCommand.NotifyCanExecuteChanged();
    }

    public Task OpenFilePathAsync(
        string filePath,
        bool reloadIfLoadError = false,
        bool activateTab = true,
        bool deferVisibilityRefresh = false,
        CancellationToken ct = default)
        => RunDirectOpenAsync(async (openRevision, token) =>
        {
            var activatedTab = await OpenFilePathCoreAsync(
                filePath,
                reloadIfLoadError,
                activateTab,
                deferVisibilityRefresh,
                GetActiveDashboard(),
                openRevision,
                token);
            if (activateTab && activatedTab != null && openRevision == _directOpenSelectionRevision)
                EnsureTabVisibleInCurrentScope(activatedTab);
        }, activateTab, ct);

    internal Task OpenFilePathsAsync(
        IEnumerable<string> filePaths,
        bool reloadIfLoadError = false,
        bool activateTab = true,
        bool deferVisibilityRefresh = false,
        CancellationToken ct = default)
        => RunDirectOpenAsync((openRevision, token) => OpenFilePathsCoreAsync(
            filePaths,
            reloadIfLoadError,
            activateTab,
            deferVisibilityRefresh,
            openRevision,
            token), activateTab, ct);

    private async Task RunDirectOpenAsync(Func<long, CancellationToken, Task> open, bool activateTab, CancellationToken ct)
    {
        if (IsShuttingDown)
            return;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, _directOpenShutdown.Token);
        var openRevision = activateTab ? ++_directOpenSelectionRevision : _directOpenSelectionRevision;
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _directOpenTasks.Add(drained.Task);
        try { await ExecuteRecoverableCommandAsync(() => open(openRevision, lifetime.Token)); }
        catch (OperationCanceledException) when (IsShuttingDown && !ct.IsCancellationRequested) { }
        finally
        {
            _directOpenTasks.Remove(drained.Task);
            drained.TrySetResult();
        }
    }

    private async Task OpenFilePathsCoreAsync(
        IEnumerable<string> filePaths,
        bool reloadIfLoadError,
        bool activateTab,
        bool deferVisibilityRefresh,
        long openRevision,
        CancellationToken ct)
    {
        var paths = filePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (paths.Count == 0)
            return;

        LogTabViewModel? activatedTab = null;
        var destinationDashboard = GetActiveDashboard();
        var navigationRevision = _scopeNavigationRevision;
        var selectionRevision = _dashboardMemberSelectionRevision;
        using (var loadingLease = BeginWorkspaceLoading(BuildOpenFilesLoadingStatus(processedCount: 0, paths.Count)))
        {
            for (var i = 0; i < paths.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                activatedTab = await OpenFilePathCoreAsync(
                    paths[i],
                    reloadIfLoadError,
                    activateTab && navigationRevision == _scopeNavigationRevision && selectionRevision == _dashboardMemberSelectionRevision,
                    deferVisibilityRefresh,
                    destinationDashboard,
                    openRevision,
                    ct,
                    () => navigationRevision = _scopeNavigationRevision);
                loadingLease.SetStatus(BuildOpenFilesLoadingStatus(i + 1, paths.Count));
            }
        }

        if (activateTab && activatedTab != null && openRevision == _directOpenSelectionRevision && navigationRevision == _scopeNavigationRevision &&
            selectionRevision == _dashboardMemberSelectionRevision)
            EnsureTabVisibleInCurrentScope(activatedTab);
    }

    private async Task<LogTabViewModel?> OpenFilePathCoreAsync(
        string filePath,
        bool reloadIfLoadError,
        bool activateTab,
        bool deferVisibilityRefresh,
        LogGroupViewModel? destinationDashboard,
        long openRevision,
        CancellationToken ct,
        Action? onPlaceholderActivated = null)
    {
        var navigationRevision = _scopeNavigationRevision;
        var selectionRevision = _dashboardMemberSelectionRevision;
        var requestedPath = filePath;
        var rolloverMember = FindDailyOpenMember(destinationDashboard, filePath, includePreviousPath: true);
        var targetScopeDashboardId = rolloverMember?.Group.Id ??
            await ResolveTargetScopeDashboardIdForOpenAsync(filePath, destinationDashboard?.Id);
        if (targetScopeDashboardId != null)
            rolloverMember ??= FindDailyOpenMember(Groups.FirstOrDefault(group => group.Id == targetScopeDashboardId), filePath);
        if (rolloverMember is { } member)
        {
            var waitedForReload = _dashboardActivation.HasPendingExclusiveDashboardTransition(member.Group.Id) &&
                await _dashboardActivation.WaitForMemberOpenPermissionAsync(member.Group.Id, filePath, ct);
            var currentPath = waitedForReload ? GetReloadedMemberPath(member) :
                await ResolveRolloverMemberPathAsync(member.Group, member.FileId, ct);
            if (member.Group != destinationDashboard && (currentPath == null || !SamePath(filePath, currentPath)))
            {
                // A physical path selected outside this dashboard can be an archive.
                targetScopeDashboardId = null;
                rolloverMember = null;
            }
            else if (currentPath == null && waitedForReload)
            {
                targetScopeDashboardId = await ResolveTargetScopeDashboardIdForOpenAsync(requestedPath, destinationDashboard?.Id);
                rolloverMember = null;
            }
            else if (currentPath == null)
                return null;
            else
                filePath = currentPath;
        }

        var activatedPlaceholder = false;
        while (!IsShuttingDown)
        {
            ct.ThrowIfCancellationRequested();
            if (targetScopeDashboardId != null && _dashboardActivation.TryReopenClosedMember(targetScopeDashboardId, filePath) is { } reopening)
            {
                await reopening.WaitAsync(ct);
            }
            else
            {
                if (targetScopeDashboardId is { } dashboardId &&
                    await _dashboardActivation.WaitForMemberOpenPermissionAsync(dashboardId, filePath, ct))
                {
                    if (rolloverMember is { } followed && GetReloadedMemberPath(followed) is { } retainedPath)
                    {
                        filePath = retainedPath;
                    }
                    else
                    {
                        filePath = requestedPath;
                        targetScopeDashboardId = await ResolveTargetScopeDashboardIdForOpenAsync(filePath, destinationDashboard?.Id);
                        rolloverMember = FindDailyOpenMember(Groups.FirstOrDefault(group => group.Id == targetScopeDashboardId), filePath);
                    }
                    continue;
                }
                await OpenFilePathInScopeAsync(
                    filePath,
                    targetScopeDashboardId,
                    reloadIfLoadError,
                    activateTab: false,
                    deferVisibilityRefresh,
                    ct,
                    onAdHocPlaceholder: activateTab ? ActivatePlaceholder : null);
            }

            // Rollover can remove the loading placeholder before taking its tab snapshot.
            if (rolloverMember is not { } openedMember)
                break;
            var currentPath = await ResolveRolloverMemberPathAsync(openedMember.Group, openedMember.FileId, ct);
            if (currentPath == null)
                return null;
            if (SamePath(filePath, currentPath))
                break;
            filePath = currentPath;
        }

        if (activatedPlaceholder || !CanActivate())
            return null;
        var tab = FindTabInScope(filePath, targetScopeDashboardId);
        if (tab != null)
            SelectedTab = tab;
        return tab;

        string? GetReloadedMemberPath((LogGroupViewModel Group, string FileId) member)
            => Groups.Contains(member.Group)
                ? member.Group.MemberFiles.FirstOrDefault(row => row.FileId == member.FileId && !row.HasPathResolutionError)?.FilePath
                : null;

        bool CanActivate() => activateTab && !IsShuttingDown && openRevision == _directOpenSelectionRevision && navigationRevision == _scopeNavigationRevision &&
            selectionRevision == _dashboardMemberSelectionRevision;

        void ActivatePlaceholder(LogTabViewModel tab)
        {
            if (!CanActivate())
                return;
            EnsureTabVisibleInCurrentScope(tab);
            SelectedTab = tab;
            activatedPlaceholder = true;
            onPlaceholderActivated?.Invoke();
        }
    }

    private WorkspaceLoadingLease BeginWorkspaceLoading(string statusText)
    {
        DashboardLoadDepth++;
        IsDashboardLoading = true;
        DashboardLoadingStatusText = statusText;
        return new WorkspaceLoadingLease(this);
    }

    private void EndWorkspaceLoading()
    {
        DashboardLoadDepth = Math.Max(0, DashboardLoadDepth - 1);
        if (DashboardLoadDepth == 0)
            IsDashboardLoading = false;
    }

    private static string BuildOpenFilesLoadingStatus(int processedCount, int totalCount)
        => totalCount == 1
            ? "Opening file..."
            : $"Opening files ({processedCount}/{totalCount})...";

    private sealed class WorkspaceLoadingLease : IDisposable
    {
        private readonly MainViewModel _owner;
        private bool _disposed;

        public WorkspaceLoadingLease(MainViewModel owner)
        {
            _owner = owner;
        }

        public void SetStatus(string statusText)
        {
            if (!_disposed)
                _owner.DashboardLoadingStatusText = statusText;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _owner.EndWorkspaceLoading();
        }
    }

    private bool CanCloseTab(LogTabViewModel? tab)
        => !IsShuttingDown && tab != null && !tab.IsShutdownOrDisposed && tab.CloseWaitReason.Length == 0 && Tabs.Contains(tab);

    [RelayCommand(CanExecute = nameof(CanCloseTab), AllowConcurrentExecutions = true)]
    private async Task CloseTab(LogTabViewModel? tab)
    {
        if (!CanCloseTab(tab))
            return;

        await RunViewActionAsync(async () =>
        {
            BeginTabCollectionNotificationSuppression();
            try
            {
                await _tabWorkspace.CloseTabAsync(tab);
                if (tab!.ScopeDashboardId is { } dashboardId)
                {
                    _dashboardActivation.CancelClosedTabOpen(dashboardId, tab.FilePath);
                    if (Groups.FirstOrDefault(group => group.Id == dashboardId) is { IsDashboardLoading: false } group)
                        _dashboardActivation.RefreshSettledLoadProgress(group);
                }
                CloseTabCommand.NotifyCanExecuteChanged();
                ClearActiveDashboardWhenNoScopedTabsRemain();
                ClearActiveDashboardWhenNoTabsRemain();
            }
            finally { await EndTabCollectionNotificationSuppressionAsync(); }
        });
    }

    public async Task CloseAllTabsAsync()
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        BeginTabCollectionNotificationSuppression();
        try
        {
            await _tabWorkspace.CloseAllTabsAsync();
            ClearActiveDashboardWhenNoScopedTabsRemain();
            ClearActiveDashboardWhenNoTabsRemain();
        }
        finally
        {
            await EndTabCollectionNotificationSuppressionAsync();
        }
    }

    public async Task CloseOtherTabsAsync(LogTabViewModel keepTab)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        BeginTabCollectionNotificationSuppression();
        try
        {
            await _tabWorkspace.CloseOtherTabsAsync(keepTab);
            ClearActiveDashboardWhenNoScopedTabsRemain();
            ClearActiveDashboardWhenNoTabsRemain();
        }
        finally
        {
            await EndTabCollectionNotificationSuppressionAsync();
        }
    }

    public async Task CloseAllButPinnedAsync()
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        BeginTabCollectionNotificationSuppression();
        try
        {
            await _tabWorkspace.CloseAllButPinnedAsync();
            ClearActiveDashboardWhenNoScopedTabsRemain();
            ClearActiveDashboardWhenNoTabsRemain();
        }
        finally
        {
            await EndTabCollectionNotificationSuppressionAsync();
        }
    }

    [RelayCommand]
    private void SelectPreviousTab()
    {
        SelectRelativeTab(-1);
    }

    [RelayCommand]
    private void SelectNextTab()
    {
        SelectRelativeTab(1);
    }

    private void SelectRelativeTab(int delta)
    {
        var tabs = GetFilteredTabsSnapshot();
        if (tabs.Count == 0)
            return;

        if (SelectedTab == null)
        {
            SelectedTab = delta < 0 ? tabs[^1] : tabs[0];
            return;
        }

        var index = IndexOfTab(tabs, SelectedTab);
        if (index < 0)
        {
            SelectedTab = tabs[0];
            return;
        }

        var targetIndex = Math.Clamp(index + delta, 0, tabs.Count - 1);
        if (targetIndex != index)
            SelectedTab = tabs[targetIndex];
    }

    private static int IndexOfTab(IReadOnlyList<LogTabViewModel> tabs, LogTabViewModel tab)
    {
        for (var i = 0; i < tabs.Count; i++)
        {
            if (ReferenceEquals(tabs[i], tab))
                return i;
        }

        return -1;
    }

    public void TogglePinTab(LogTabViewModel tab)
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        _tabWorkspace.TogglePinTab(tab);
        NotifyFilteredTabsChanged();
    }

    [RelayCommand]
    private void ShowAdHocTabs()
    {
        ActivateAdHocScope();
    }

    [RelayCommand]
    private void ToggleAdHocExpanded()
    {
        if (!CanExpandAdHoc)
            return;

        IsAdHocExpanded = !IsAdHocExpanded;
    }

    internal void OpenAdHocMemberFile(LogTabViewModel? tab)
    {
        if (tab == null)
            return;

        ActivateAdHocScope();
        SelectedTab = tab;
    }

    internal async Task ClearAdHocTabsAsync()
    {
        if (ShouldIgnoreLoadAffectingAction())
            return;

        var adHocTabs = GetAdHocTabs().ToList();
        if (adHocTabs.Count == 0)
            return;

        BeginTabCollectionNotificationSuppression();
        try
        {
            foreach (var tab in adHocTabs)
                await _tabWorkspace.CloseTabAsync(tab);

            ClearActiveDashboardWhenNoTabsRemain();
        }
        finally
        {
            await EndTabCollectionNotificationSuppressionAsync();
        }
    }

    [RelayCommand]
    private Task ClearAdHocTabs()
        => ClearAdHocTabsAsync();

    [RelayCommand]
    private void ToggleGroupsPanel()
    {
        IsGroupsPanelOpen = !IsGroupsPanelOpen;
    }

    [RelayCommand]
    private void ToggleSearchPanel()
    {
        IsSearchPanelOpen = !IsSearchPanelOpen;
    }

    [RelayCommand]
    private void ToggleFocusMode()
    {
        IsGroupsPanelOpen = !IsGroupsPanelOpen;
    }

    [RelayCommand]
    private Task ApplySelectedTabEncodingToAll()
    {
        if (SelectedTab == null)
            return Task.CompletedTask;

        var targetEncoding = SelectedTab.Encoding;
        foreach (var tab in Tabs)
        {
            if (tab.Encoding != targetEncoding)
                tab.Encoding = targetEncoding;
        }

        return Task.CompletedTask;
    }

    [RelayCommand]
    private void ExpandAllFolders()
    {
        foreach (var group in Groups.Where(g => g.Kind == LogGroupKind.Branch))
            group.IsExpanded = true;
    }

    [RelayCommand]
    private void CollapseAllFolders()
    {
        foreach (var group in Groups.Where(g => g.Kind == LogGroupKind.Branch))
            group.IsExpanded = false;
    }

    public void RememberGroupsPanelWidth(double width)
    {
        if (width >= GroupsPanelSnapThreshold)
            GroupsPanelWidth = width;
    }

    public void RememberSearchPanelHeight(double height)
    {
        if (height >= MinRememberedSearchPanelHeight)
            SearchPanelHeight = height;
    }

    internal void BeginShutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
            return;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _shutdownCleanupTask = completion.Task;
        var errors = new List<Exception>();
        CaptureCleanup(_directOpenShutdown.Cancel, errors);
        CaptureCleanup(NotifyCanOpenLogFilesChanged, errors);
        CaptureCleanup(CloseTabCommand.NotifyCanExecuteChanged, errors);
        CaptureCleanup(ReloadDashboardCommand.NotifyCanExecuteChanged, errors);
        CaptureCleanup(UnloadDashboardCommand.NotifyCanExecuteChanged, errors);
        OnPropertyChanged(nameof(AreDashboardNavigationActionsEnabled));
        CaptureCleanup(_dailyFilenameRetryCancellation.Cancel, errors);
        CaptureCleanup(_workspaceServices.BeginShutdown, errors);
        CaptureCleanup(_tabMemberRefreshScheduler.Shutdown, errors);
        CaptureCleanup(() => _tabLifecycleRegistration?.Dispose(), errors);
        FilterPanel.FilterApplicabilityChanged -= FilterPanel_FilterApplicabilityChanged;
        CaptureCleanup(SearchPanel.Dispose, errors);
        CaptureCleanup(FilterPanel.Dispose, errors);

        foreach (var tab in Tabs.ToList())
            CaptureCleanup(tab.BeginShutdown, errors);

        CaptureCleanup(_tailService.StopAll, errors);
        CompleteCleanup(completion, errors);
    }

    string? ILogWorkspaceContext.ActiveScopeDashboardId => ActiveDashboardId;

    int? ILogWorkspaceContext.MaxSearchResultsPerFile
        => _settings.MaxSearchResultsPerFile == 0 ? null : _settings.MaxSearchResultsPerFile;

    bool ILogWorkspaceContext.IsDashboardLoading => IsDashboardLoading;

    WorkspaceScopeSnapshot ILogWorkspaceContext.GetActiveScopeSnapshot()
        => GetActiveScopeSnapshot();

    async Task<FileEncoding> ILogWorkspaceContext.ResolveFilterFileEncodingAsync(string filePath, string? scopeDashboardId, CancellationToken ct)
    {
        var openTab = FindTabInScope(filePath, scopeDashboardId);
        if (openTab != null)
            return openTab.EffectiveEncoding;

        var requestedEncoding = _tabWorkspace.TryGetRecentRequestedEncoding(filePath, scopeDashboardId) ?? FileEncoding.Auto;
        return await Task.Run(
            () => _encodingDetectionService.ResolveEncodingDecision(filePath, requestedEncoding).ResolvedEncoding,
            ct).WaitAsync(ct);
    }

    LogFilterSession.FilterSnapshot? ILogWorkspaceContext.GetApplicableCurrentTabFilterSnapshot(SearchDataMode sourceMode)
        => FilterPanel.GetApplicableCurrentTabFilterSnapshot(sourceMode);

    LogFilterSession.FilterSnapshot? ILogWorkspaceContext.GetApplicableAllOpenTabsFilterSnapshot(string filePath, SearchDataMode sourceMode)
        => FilterPanel.GetApplicableAllOpenTabsFilterSnapshot(filePath, sourceMode);

    IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot> ILogWorkspaceContext.GetApplicableAllOpenTabsFilterSnapshots(SearchDataMode sourceMode)
        => FilterPanel.GetApplicableAllOpenTabsFilterSnapshots(sourceMode);

    void ILogWorkspaceContext.UpdateRecentTabFilterSnapshot(string filePath, string? scopeDashboardId, LogFilterSession.FilterSnapshot? snapshot)
        => _tabWorkspace.UpdateRecentTabFilterSnapshot(filePath, scopeDashboardId, snapshot);

    private void FilterPanel_FilterApplicabilityChanged(object? sender, EventArgs e)
        => SearchPanel.RefreshFilterApplicabilityState();

    Task ILogWorkspaceContext.RunViewActionAsync(Func<Task> operation, string failureCaption)
        => RunViewActionAsync(operation, failureCaption);

    public void RunTabLifecycleMaintenance()
    {
        if (IsShuttingDown)
            return;

        _ = RunViewActionAsync(() => RefreshDailyFilenamesIfNeededAsync());
        if (IsDashboardLoading)
            return;

        BeginTabCollectionNotificationSuppression();
        try
        {
            if (!_tabWorkspace.RunLifecycleMaintenance())
                return;

            ClearActiveDashboardWhenNoScopedTabsRemain();
            ClearActiveDashboardWhenNoTabsRemain();
        }
        finally
        {
            EndTabCollectionNotificationSuppression();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _disposeCleanupTask = completion.Task;
        var errors = new List<Exception>();
        BeginShutdown();
        Tabs.CollectionChanged -= Tabs_CollectionChanged;

        foreach (var tab in Tabs.ToList())
        {
            tab.PropertyChanged -= Tab_PropertyChanged;
            CaptureCleanup(tab.Dispose, errors);
        }

        _dashboardWorkspace.ExpansionStateChanged -= DashboardExpansionStateChanged;
        CaptureCleanup(_dailyFilenameRetryCancellation.Dispose, errors);
        CaptureCleanup(_directOpenShutdown.Dispose, errors);
        CaptureCleanup(_uiStatePersistence.Dispose, errors);
        CaptureCleanup(_workspaceServices.Dispose, errors);
        CompleteCleanup(completion, errors);
    }

    private static void CaptureCleanup(Action action, List<Exception> errors)
    {
        try { action(); }
        catch (Exception error) { errors.Add(error); }
    }

    private static void CompleteCleanup(TaskCompletionSource completion, List<Exception> errors)
    {
        if (errors.Count == 0) completion.TrySetResult();
        else
        {
            completion.TrySetException(errors);
            _ = completion.Task.Exception;
        }
    }

    private bool ShouldIgnoreLoadAffectingAction()
        => IsShuttingDown || IsLoadAffectingActionFrozen;

    private static string GetAppVersion()
    {
        var assembly = typeof(MainViewModel).Assembly;
        var informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (string.IsNullOrWhiteSpace(informationalVersion))
            return assembly.GetName().Version?.ToString() ?? "unknown";

        var buildMetadataStart = informationalVersion.IndexOf('+', StringComparison.Ordinal);
        return buildMetadataStart < 0
            ? informationalVersion
            : informationalVersion[..buildMetadataStart];
    }
}
