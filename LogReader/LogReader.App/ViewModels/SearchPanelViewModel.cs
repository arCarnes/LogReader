namespace LogReader.App.ViewModels;

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogReader.App.Services;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;

public enum SearchDataMode
{
    DiskSnapshot,
    Tail
}

public partial class SearchPanelViewModel : ObservableObject, IDisposable
{
    private const int DisplaySearchMaxRetainedLineTextLength = 8_192;
    private const string ScopeExitCancelledStatusText = "Search stopped when leaving this scope. Rerun search to refresh these results.";
    private const string SelectedTabChangedStatusText = "Search results cleared because the selected tab changed. Rerun search to refresh.";
    private const string SearchOutputStaleStatusText = "Search output is for a previous context, target, or source. Rerun search to refresh.";
    private readonly ISearchService _searchService;
    private readonly IClipboardService _clipboard;
    private readonly Func<SearchWarning, CancellationToken, bool> _confirmWarning;
    private readonly ILogWorkspaceContext _mainVm;
    private readonly SearchFilterSharedOptions _sharedOptions;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly WorkspaceScopedStateStore<ScopeOwnedSearchState> _scopeStateStore;
    private readonly Dictionary<string, FileSearchResultViewModel> _resultsByFilePath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _resultFileOrderByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _searchOwnershipGate = new();
    private readonly HashSet<SearchTailMonitoringSession> _ownedSearchSessions = new();
    private int _shutdownStarted;
    private readonly Dictionary<string, ResultGenerationTracker> _resultGenerationTrackers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _filesWithParseableTimestamps = new(StringComparer.OrdinalIgnoreCase);
    private WorkspaceScopeSnapshot _activeScopeSnapshot;
    private SearchTailMonitoringSession? _searchSession;
    private bool _largeSearchApproved;
    private SearchSessionContext? _activeSessionContext;
    private string _baseStatusText = string.Empty;
    private string? _snapshotCoverage;
    private string _publishedExecutionWaitReason = string.Empty;
    private bool _publishedExecutionEnabled = true;
    private SearchExecutionState? _visibleOutputExecutionState;
    private SearchExecutionState? _activeSessionExecutionState;
    private SearchFilterTargetMode? _visibleOutputTargetMode;
    private SearchDataMode? _visibleOutputSearchDataMode;
    private MonitorableResultSetState? _monitorableResultSet;
    private string _invalidationStatusText = string.Empty;
    private SearchOutputFreshness _visibleOutputFreshness;
    private SearchExecutionState? _activeMonitoringExecutionState;
    private int _activeMonitoringFileCount;
    private int _resultPresentationUpdateDepth;
    private bool _pendingVisibleRowsRefresh;
    private SearchStatusPresentation _baseStatusPresentation;
    private bool _hasCappedResults;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private bool _isRegex;

    [ObservableProperty]
    private bool _caseSensitive;

    [ObservableProperty]
    private string _fromTimestamp = string.Empty;

    [ObservableProperty]
    private string _toTimestamp = string.Empty;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _resultsHeaderText = string.Empty;

    public SearchFilterTargetMode TargetMode
    {
        get => _sharedOptions.TargetMode;
        set => _sharedOptions.TargetMode = value;
    }

    public SearchDataMode SearchDataMode
    {
        get => _sharedOptions.DataMode;
        set => _sharedOptions.DataMode = value;
    }

    public bool IsCurrentTabTarget
    {
        get => TargetMode == SearchFilterTargetMode.CurrentTab;
        set
        {
            if (value)
                TargetMode = SearchFilterTargetMode.CurrentTab;
        }
    }

    public bool IsAllOpenTabsTarget
    {
        get => TargetMode == SearchFilterTargetMode.AllOpenTabs;
        set
        {
            if (value)
                TargetMode = SearchFilterTargetMode.AllOpenTabs;
        }
    }

    public bool IsDiskSnapshotMode
    {
        get => SearchDataMode == SearchDataMode.DiskSnapshot;
        set
        {
            if (value)
                SearchDataMode = SearchDataMode.DiskSnapshot;
        }
    }

    public bool IsTailMode
    {
        get => SearchDataMode == SearchDataMode.Tail;
        set
        {
            if (value)
                SearchDataMode = SearchDataMode.Tail;
        }
    }

    public string ExecutionWaitReason
    {
        get
        {
            if (TargetMode == SearchFilterTargetMode.CurrentTab)
            {
                if (_mainVm.SelectedTab is { UsesByteNavigation: true } bytes)
                    return ByteSearchWaitReason(bytes);
                if (_mainVm.SelectedTab is { IsIndexReady: false } tab)
                    return tab.HasLoadError && !tab.IsLoading
                        ? "Select an indexed tab to search its contents."
                        : $"Waiting for {tab.DisplayName} to finish indexing.";
                return _mainVm.SelectedTab == null && _mainVm.IsCurrentDashboardLoading
                    ? "Waiting for this dashboard to open a tab."
                    : string.Empty;
            }

            var tabs = _mainVm.GetFilteredTabsSnapshot();
            if (tabs.Count > 0 && tabs.All(tab => tab.UsesByteNavigation))
            {
                if (tabs.FirstOrDefault(tab => tab.IsAwaitingByteFilter) is { } filtered)
                    return ByteSearchWaitReason(filtered);
                if (_mainVm.IsCurrentDashboardLoading)
                {
                    var paths = tabs.Select(tab => tab.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (_mainVm.GetActiveScopeSnapshot().EffectiveMembership.Any(member => !paths.Contains(member.FilePath)))
                        return "Waiting for this dashboard to establish its open tabs.";
                }
                return string.Empty;
            }
            if (_mainVm.IsCurrentDashboardLoading)
                return "Waiting for the tabs in this dashboard to finish opening.";
            var pending = tabs.FirstOrDefault(tab =>
                !tab.UsesByteNavigation && !tab.IsIndexReady && !(tab.HasLoadError && !tab.IsLoading));
            return pending == null ? string.Empty : $"Waiting for {pending.DisplayName} to finish indexing.";
        }
    }

    private static string ByteSearchWaitReason(LogTabViewModel tab)
    {
        if (tab.IsAwaitingByteFilter)
            return $"Waiting for the filtered content in {tab.DisplayName}.";
        if (tab.IsOpenReady)
            return string.Empty;
        return tab.HasLoadError ? "Select a readable tab to search its contents." : $"Waiting for {tab.DisplayName} to open.";
    }

    public bool AreTargetAndSourceToggleEnabled => true;

    public bool AreExecutionControlsEnabled => Volatile.Read(ref _shutdownStarted) == 0 && ExecutionWaitReason.Length == 0;

    public bool AreResultsInteractionEnabled => true;

    private long TotalHits
    {
        get;
        set
        {
            var hadHits = field > 0;
            field = value;
            if (hadHits != (value > 0))
                CopyAllResultsCommand.NotifyCanExecuteChanged();
        }
    }

    public bool IsMonitoringNewMatches => _activeMonitoringExecutionState != null;

    public bool IsMonitorNewMatchesVisible => CanStartMonitoringNewMatches();

    public bool IsMonitorNewMatchesControlVisible => IsMonitoringNewMatches || IsMonitorNewMatchesVisible;

    public bool IsMonitorNewMatchesChecked => IsMonitoringNewMatches;

    public string MonitorNewMatchesToolTip => BuildMonitorNewMatchesToolTip();

    public string SearchExecuteButtonText => HasApplicableFilter() ? "Search (filtered)" : "Search";

    public string SearchActionButtonText => IsSearching ? "Cancel" : "Clear";

    public bool IsSearchActionButtonEnabled => IsSearching || AreResultsInteractionEnabled;

    public IRelayCommand SearchActionButtonCommand => IsSearching
        ? CancelSearchCommand
        : ClearResultsCommand;

    private BulkObservableCollection<FileSearchResultViewModel> ResultItems { get; } = new();

    public ObservableCollection<FileSearchResultViewModel> Results => ResultItems;

    public SearchResultsFlatCollection VisibleRows { get; } = new();

    internal SearchPanelViewModel(
        ISearchService searchService,
        ILogWorkspaceContext mainVm,
        SearchFilterSharedOptions? sharedOptions = null,
        IUiDispatcher? uiDispatcher = null,
        IClipboardService? clipboard = null,
        Func<SearchWarning, CancellationToken, bool>? confirmWarning = null)
    {
        _searchService = searchService;
        _clipboard = clipboard ?? new WpfClipboardService();
        _confirmWarning = confirmWarning ?? SearchWarning.Confirm;
        _mainVm = mainVm;
        _sharedOptions = sharedOptions ?? new SearchFilterSharedOptions();
        _uiDispatcher = uiDispatcher ?? WpfUiDispatcher.Instance;
        _activeScopeSnapshot = _mainVm.GetActiveScopeSnapshot();
        _scopeStateStore = new WorkspaceScopedStateStore<ScopeOwnedSearchState>(
            _activeScopeSnapshot.ScopeKey,
            static () => new ScopeOwnedSearchState(),
            CloneScopeState);
        _sharedOptions.PropertyChanged += SharedOptions_PropertyChanged;
        RestoreScopeState(_scopeStateStore.ActivateScope(_activeScopeSnapshot.ScopeKey));
    }

    partial void OnIsSearchingChanged(bool value)
    {
        OnPropertyChanged(nameof(SearchActionButtonText));
        OnPropertyChanged(nameof(SearchActionButtonCommand));
        OnPropertyChanged(nameof(IsSearchActionButtonEnabled));
        RaiseMonitoringStateChanged();
    }

    [RelayCommand(CanExecute = nameof(AreExecutionControlsEnabled))]
    private Task ExecuteSearch()
    {
        if (!AreExecutionControlsEnabled)
            return Task.CompletedTask;
        CancelActiveSearchSession(updateUi: false);
        if (string.IsNullOrWhiteSpace(Query))
        {
            SetBaseStatusText("Enter a search query.", SearchStatusPresentation.InlineOnly);
            IsSearching = false;
            return Task.CompletedTask;
        }
        var session = CreateOwnedSearchSession(hasInitialExecution: true);
        _searchSession = session;
        return session.RunInitialAsync(() => ExecuteSearchCoreAsync(session));
    }

    private async Task ExecuteSearchCoreAsync(SearchTailMonitoringSession session)
    {
        _activeScopeSnapshot = _mainVm.GetActiveScopeSnapshot();
        var ct = session.Token;
        var selectedMode = SearchDataMode;
        var sessionContext = CreateSearchSessionContext(selectedMode, _activeScopeSnapshot);
        _snapshotCoverage = null;
        _activeSessionContext = sessionContext;
        _activeSessionExecutionState = CloneExecutionState(sessionContext.ExecutionState);
        _visibleOutputFreshness = SearchOutputFreshness.None;
        _invalidationStatusText = string.Empty;

        ClearVisibleResults();
        _monitorableResultSet = null;
        _resultFileOrderByPath.Clear();
        IsSearching = true;
        SetBaseStatusText("Searching...", SearchStatusPresentation.Both);

        try
        {
            var targets = BuildSearchTargets(sessionContext);
            if (!IsCurrentSession(session) || ct.IsCancellationRequested)
                return;

            _visibleOutputExecutionState = CloneExecutionState(_activeSessionExecutionState);
            _visibleOutputTargetMode = sessionContext.TargetMode;
            _visibleOutputSearchDataMode = sessionContext.SearchDataMode;
            CacheResultFileOrder(targets, sessionContext);
            if (targets.Count == 0)
            {
                _activeSessionExecutionState = null;
                _visibleOutputExecutionState = null;
                _visibleOutputTargetMode = null;
                _visibleOutputSearchDataMode = null;
                if (IsCurrentSession(session))
                {
                    SetBaseStatusText("No files to search", SearchStatusPresentation.HeaderOnly);
                    IsSearching = false;
                }
                return;
            }

            if (selectedMode == SearchDataMode.DiskSnapshot)
            {
                var results = await RunDiskSnapshotSearchAsync(targets, sessionContext, session, ct);
                // Also cover providers that only return completed files.
                CheckSearchSize(session, TotalHits);
                if (IsCurrentSession(session))
                {
                    UpdateMonitorableResultSet(sessionContext, targets, results);
                    SetBaseStatusText(BuildSnapshotStatus(), SearchStatusPresentation.HeaderOnly);
                    IsSearching = false;
                    _activeSessionExecutionState = null;
                }
                return;
            }

            InitializeTailTrackers(targets, sessionContext, session);

            if (selectedMode == SearchDataMode.Tail)
            {
                if (IsCurrentSession(session))
                    SetBaseStatusText(BuildTailStatus(sessionContext.SearchDataMode), SearchStatusPresentation.HeaderOnly);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentSession(session))
                SetBaseStatusText("Search cancelled", SearchStatusPresentation.Both);
        }
        catch (Exception ex)
        {
            if (IsCurrentSession(session))
            {
                SetBaseStatusText($"Search error: {ex.Message}", SearchStatusPresentation.Both);
                IsSearching = false;
                _activeSessionExecutionState = null;
            }
        }
        finally
        {
            if (IsCurrentSession(session))
            {
                if (selectedMode == SearchDataMode.DiskSnapshot)
                {
                    VisibleRows.EndIncremental(Results);
                    IsSearching = false;
                }

                if (!IsSearching)
                {
                    _activeSessionContext = null;
                    _activeSessionExecutionState = null;
                }
            }
        }
    }

    private async Task<IReadOnlyList<SearchResult>> RunDiskSnapshotSearchAsync(
        IReadOnlyList<SearchTarget> targets,
        SearchSessionContext sessionContext,
        SearchTailMonitoringSession session,
        CancellationToken ct)
    {
        var filePaths = targets.Select(t => t.FilePath).ToList();
        var encodings = targets.ToDictionary(t => t.FilePath, t => t.Encoding, StringComparer.OrdinalIgnoreCase);
        var filterSnapshots = GetApplicableFilterSnapshots(sessionContext);
        var request = CreateSearchRequest(
            sessionContext,
            filePaths,
            SearchDataMode.DiskSnapshot,
            filterSnapshots);
        request.UseByteLocations = targets.Count > 0 && targets.All(target => target.Tab?.UsesByteNavigation == true);
        if (request.UseByteLocations)
        {
            var targetsByPath = targets.ToDictionary(target => target.FilePath, StringComparer.OrdinalIgnoreCase);
            request.WaitForByteSearchAdmission = (path, token) => WaitForByteSearchAdmissionAsync(targetsByPath[path], token);
        }
        if (request.MaxHitsPerFile is not { } cap || (long)cap * filePaths.Count > SearchResultCheckpoint.Threshold)
        {
            request.ResultCheckpoint = new SearchResultCheckpoint(count =>
                RunSessionUiMutationAsync(session, ct, () => CheckSearchSize(session, count)));
        }
        var plan = AdaptiveParallelismPolicy.CreatePlan(
            AdaptiveParallelismOperation.DiskSearch,
            filePaths);
        var resultOrderSnapshot = new Dictionary<string, int>(_resultFileOrderByPath, StringComparer.OrdinalIgnoreCase);
        if (IsCurrentSession(session))
        {
            SetBaseStatusText(
                AdaptiveParallelismDiagnostics.BuildOperationStatus("Searching", filePaths.Count, "file", plan),
                SearchStatusPresentation.Both);
        }

        if (_searchService is IIncrementalDiskSearchService incrementalSearch)
        {
            VisibleRows.BeginIncremental(resultOrderSnapshot);
            return await RunIncrementalSnapshotSearchAsync(incrementalSearch, request, encodings,
                targets, filterSnapshots, sessionContext, session, ct).ConfigureAwait(false);
        }

        var results = await _searchService.SearchFilesAsync(request, encodings, ct).ConfigureAwait(false);

        if (!IsCurrentSession(session) || ct.IsCancellationRequested)
            return Array.Empty<SearchResult>();

        var correlatedResults = RejectResultsWithIncompatibleFilterScopes(results, targets, filterSnapshots);
        await ApplySnapshotSearchResultsAsync(correlatedResults, targets, resultOrderSnapshot, session, ct).ConfigureAwait(false);
        return correlatedResults;
    }

    private static IReadOnlyList<SearchResult> RejectResultsWithIncompatibleFilterScopes(
        IReadOnlyList<SearchResult> results,
        IReadOnlyList<SearchTarget> targets,
        IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot> filterSnapshots)
    {
        if (filterSnapshots.Count == 0)
            return results;

        var targetsByPath = targets.ToDictionary(target => target.FilePath, StringComparer.OrdinalIgnoreCase);
        var correlatedResults = new List<SearchResult>(results.Count);
        foreach (var result in results)
        {
            correlatedResults.Add(RejectIncompatibleFilterScope(result, targetsByPath, filterSnapshots));
        }

        return correlatedResults;
    }

    private static SearchResult RejectIncompatibleFilterScope(SearchResult result,
        IReadOnlyDictionary<string, SearchTarget> targetsByPath,
        IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot> filterSnapshots)
    {
        if (!filterSnapshots.TryGetValue(result.FilePath, out var filterSnapshot) ||
            !targetsByPath.TryGetValue(result.FilePath, out var target) ||
            IsFilterScopeCompatibleWithResult(filterSnapshot, result, target))
            return result;

        return new SearchResult
        {
            FilePath = result.FilePath,
            Error = "Search skipped because the active filter belongs to different file contents or encoding.",
            GenerationEvidence = result.GenerationEvidence with { Correlation = FileGenerationCorrelation.Stale },
            EvaluatedThroughLine = result.EvaluatedThroughLine
        };
    }

    private static bool IsFilterScopeCompatibleWithResult(
        LogFilterSession.FilterSnapshot filterSnapshot,
        SearchResult result,
        SearchTarget target)
    {
        if (filterSnapshot.GenerationEvidence.Correlation == FileGenerationCorrelation.Stale ||
            result.GenerationEvidence.Correlation == FileGenerationCorrelation.Stale ||
            filterSnapshot.EvaluatedEncoding != FileEncoding.Auto &&
            filterSnapshot.EvaluatedEncoding != target.Encoding)
        {
            return false;
        }

        if (target.Tab != null &&
            (target.Tab.SearchContentVersion != target.SearchContentVersion ||
             target.Tab.EffectiveEncoding != target.Encoding))
        {
            return false;
        }

        if (target.Tab != null &&
            result.GenerationEvidence.Token.IsKnown &&
            target.Tab.CurrentGenerationToken.IsKnown &&
            result.GenerationEvidence.Token != target.Tab.CurrentGenerationToken)
        {
            return false;
        }

        if (target.Tab != null &&
            filterSnapshot.GenerationEvidence.Token.IsKnown &&
            target.Tab.CurrentGenerationToken.IsKnown &&
            filterSnapshot.GenerationEvidence.Token != target.Tab.CurrentGenerationToken)
        {
            return false;
        }

        if (filterSnapshot.GenerationEvidence.Token.IsKnown &&
            result.GenerationEvidence.Token.IsKnown &&
            filterSnapshot.GenerationEvidence.Token != result.GenerationEvidence.Token)
        {
            return false;
        }

        return target.Tab == null ||
               !string.Equals(
                   filterSnapshot.CorrelatedTabInstanceId,
                   target.Tab.TabInstanceId,
                   StringComparison.Ordinal) ||
               filterSnapshot.CorrelatedSearchContentVersion == target.SearchContentVersion;
    }

    private void InitializeTailTrackers(
        IReadOnlyList<SearchTarget> targets,
        SearchSessionContext sessionContext,
        SearchTailMonitoringSession session,
        bool monitoring = false)
    {
        var trackers = targets.Where(target => target.Tab != null).Select(target =>
        {
            var tab = target.Tab!;
            var baseline = monitoring ? Math.Max(0, target.SearchBoundaryLine) : Math.Max(0, tab.TotalLines);
            return new SearchTailMonitoringTarget
            {
                FilePath = target.FilePath,
                Encoding = target.Encoding,
                Tab = tab,
                SnapshotLine = baseline,
                ByteCursor = monitoring ? target.ByteCursor : null,
                RetainedHitCount = GetRetainedHitCount(target.FilePath),
                SearchContentVersion = monitoring ? target.SearchContentVersion : tab.SearchContentVersion,
                RequestedEncoding = tab.Encoding,
                ExpectedGenerationToken = monitoring ? target.GenerationEvidence.Token : tab.CurrentGenerationToken,
                IsMonitoringTracker = monitoring
            };
        }).ToArray();
        session.Start(trackers, new TailMonitoringSink(this, session, sessionContext));
    }

    private static IReadOnlyList<SearchTarget> BuildSearchTargets(SearchSessionContext sessionContext)
    {
        if (sessionContext.TargetMode == SearchFilterTargetMode.CurrentTab)
        {
            if (sessionContext.SelectedTab == null)
                return Array.Empty<SearchTarget>();

            return new[]
            {
                new SearchTarget
                {
                    FilePath = sessionContext.SelectedTab.FilePath,
                    Encoding = sessionContext.SelectedTab.EffectiveEncoding,
                    Tab = sessionContext.SelectedTab,
                    SearchBoundaryLine = Math.Max(0, sessionContext.SelectedTab.TotalLines),
                    SearchContentVersion = sessionContext.SelectedTab.SearchContentVersion
                }
            };
        }

        var openTabs = sessionContext.SearchDataMode == SearchDataMode.DiskSnapshot
            ? WorkspaceScopeOrdering.GetDistinctOrderedEffectiveOpenTabs(sessionContext.ScopeSnapshot)
            : WorkspaceScopeOrdering.GetDistinctOrderedOpenTabs(sessionContext.ScopeSnapshot.OpenTabs);
        if (openTabs.Count == 0)
            return Array.Empty<SearchTarget>();

        var targets = new List<SearchTarget>(openTabs.Count);
        foreach (var openTab in openTabs)
        {
            targets.Add(new SearchTarget
            {
                FilePath = openTab.FilePath,
                Encoding = openTab.Tab.EffectiveEncoding,
                Tab = openTab.Tab,
                SearchBoundaryLine = Math.Max(0, openTab.Tab.TotalLines),
                SearchContentVersion = openTab.Tab.SearchContentVersion
            });
        }

        return targets;
    }

    private IReadOnlyList<SearchTarget> BuildMonitoringTargets(MonitorableResultSetState resultSet)
    {
        if (resultSet.ExecutionState is CurrentTabExecutionState currentTabExecutionState)
        {
            var selectedTab = _mainVm.SelectedTab;
            if (selectedTab == null || !MatchesCurrentTabExecution(currentTabExecutionState))
                return Array.Empty<SearchTarget>();

            var monitorableFile = resultSet.Files.FirstOrDefault(file =>
                string.Equals(file.FilePath, selectedTab.FilePath, StringComparison.OrdinalIgnoreCase));

            return new[]
            {
                new SearchTarget
                {
                    FilePath = selectedTab.FilePath,
                    Encoding = selectedTab.EffectiveEncoding,
                    Tab = selectedTab,
                    SearchBoundaryLine = monitorableFile?.SearchBoundaryLine ?? Math.Max(0, selectedTab.TotalLines),
                    ByteCursor = monitorableFile?.ByteCursor,
                    SearchContentVersion = monitorableFile?.SearchContentVersion ?? selectedTab.SearchContentVersion,
                    CorrelatedEncoding = monitorableFile?.Encoding ?? selectedTab.EffectiveEncoding,
                    CorrelatedTabInstanceId = monitorableFile?.TabInstanceId,
                    GenerationEvidence = monitorableFile?.GenerationEvidence ?? FileScanGenerationEvidence.Unknown
                }
            };
        }

        if (resultSet.ExecutionState is not AllOpenTabsExecutionState allOpenTabsExecutionState ||
            !MatchesMonitorableAllOpenTabsExecution(allOpenTabsExecutionState))
        {
            return Array.Empty<SearchTarget>();
        }

        var openTabs = _mainVm.GetActiveScopeSnapshot().OpenTabs;
        var targets = new List<SearchTarget>(resultSet.Files.Count);
        foreach (var file in resultSet.Files)
        {
            var tab = ResolveCorrelatedOpenTab(
                openTabs,
                file.FilePath,
                file.TabInstanceId,
                file.Encoding,
                file.GenerationEvidence);
            if (tab == null)
                return Array.Empty<SearchTarget>();

            targets.Add(new SearchTarget
            {
                FilePath = tab.FilePath,
                Encoding = tab.EffectiveEncoding,
                Tab = tab,
                SearchBoundaryLine = file.SearchBoundaryLine,
                ByteCursor = file.ByteCursor,
                SearchContentVersion = file.SearchContentVersion,
                CorrelatedEncoding = file.Encoding,
                CorrelatedTabInstanceId = file.TabInstanceId,
                GenerationEvidence = file.GenerationEvidence
            });
        }

        return targets;
    }

    private static bool HasStaleMonitoringTarget(IReadOnlyList<SearchTarget> targets)
    {
        foreach (var target in targets)
        {
            if (target.Tab == null)
                return true;

            if (target.GenerationEvidence.Correlation == FileGenerationCorrelation.Stale ||
                target.Encoding != target.CorrelatedEncoding)
            {
                return true;
            }

            var tabInstanceChanged = !string.IsNullOrWhiteSpace(target.CorrelatedTabInstanceId) &&
                                     !string.Equals(
                                         target.CorrelatedTabInstanceId,
                                         target.Tab.TabInstanceId,
                                         StringComparison.Ordinal);
            var hasProvenGenerationContinuity = target.GenerationEvidence.Token.IsKnown &&
                                                target.Tab.CurrentGenerationToken.IsKnown &&
                                                target.GenerationEvidence.Token == target.Tab.CurrentGenerationToken;
            if (tabInstanceChanged && !hasProvenGenerationContinuity)
                return true;

            if (target.Tab.SearchContentVersion != target.SearchContentVersion)
                return true;

            if (target.Tab.UsesByteNavigation)
            {
                if (target.ByteCursor is not { } cursor || !hasProvenGenerationContinuity ||
                    target.Tab.ActiveSession.ReadableSnapshot is not { } current || current.RawLength < cursor.Snapshot.RawLength ||
                    current.PreambleLength != cursor.Snapshot.PreambleLength || current.DecodableEnd < cursor.CommittedEnd)
                    return true;
            }
            else if (target.Tab.TotalLines < target.SearchBoundaryLine)
            {
                return true;
            }

            if (target.GenerationEvidence.Token.IsKnown &&
                target.Tab.CurrentGenerationToken.IsKnown &&
                target.GenerationEvidence.Token != target.Tab.CurrentGenerationToken)
            {
                return true;
            }
        }

        return false;
    }

    private SearchSessionContext CreateMonitoringSessionContext(
        MonitorableResultSetState resultSet,
        SearchExecutionState executionState)
    {
        return new SearchSessionContext
        {
            TargetMode = resultSet.TargetMode,
            MaxHitsPerFile = _mainVm.MaxSearchResultsPerFile,
            SearchDataMode = SearchDataMode.DiskSnapshot,
            Query = resultSet.Query,
            IsRegex = resultSet.IsRegex,
            CaseSensitive = resultSet.CaseSensitive,
            FromTimestamp = resultSet.FromTimestamp,
            ToTimestamp = resultSet.ToTimestamp,
            ScopeSnapshot = _mainVm.GetActiveScopeSnapshot(),
            SelectedTab = executionState is CurrentTabExecutionState ? _mainVm.SelectedTab : null,
            ExecutionState = CloneExecutionState(executionState),
            ResultFileOrderSnapshot = _mainVm.GetSearchResultFileOrderSnapshot().ToList()
        };
    }

    private SearchRequest CreateSearchRequest(
        SearchSessionContext sessionContext,
        IReadOnlyList<string> filePaths,
        SearchDataMode sourceMode,
        IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot>? filterSnapshots = null,
        long? startLineNumber = null,
        long? endLineNumber = null)
    {
        var request = SearchRequest.Create(
            sessionContext.Query,
            sessionContext.IsRegex,
            sessionContext.CaseSensitive,
            filePaths,
            ToRequestSourceMode(sourceMode),
            SearchRequestUsage.DiskSearch,
            sessionContext.FromTimestamp,
            sessionContext.ToTimestamp,
            BuildAllowedLineNumbers(filePaths, filterSnapshots),
            BuildLineScopes(filePaths, filterSnapshots),
            startLineNumber,
            endLineNumber,
            maxHitsPerFile: sessionContext.MaxHitsPerFile,
            maxRetainedLineTextLength: DisplaySearchMaxRetainedLineTextLength,
            cloneAllowedLineNumbers: false);
        if (filterSnapshots != null)
            foreach (var path in filePaths)
                if (filterSnapshots.TryGetValue(path, out var snapshot) && snapshot.ByteMap is { } map)
                    request.ByteFilterMaps[path] = map;
        return request;
    }

    private IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot> GetApplicableFilterSnapshots(SearchSessionContext sessionContext)
    {
        if (sessionContext.TargetMode == SearchFilterTargetMode.AllOpenTabs)
            return _mainVm.GetApplicableAllOpenTabsFilterSnapshots(sessionContext.SearchDataMode);

        return CreateSingleFileFilterSnapshotMap(
            sessionContext.SelectedTab?.FilePath,
            _mainVm.GetApplicableCurrentTabFilterSnapshot(sessionContext.SearchDataMode));
    }

    private LogFilterSession.FilterSnapshot? GetApplicableFilterSnapshot(string filePath, SearchSessionContext sessionContext)
    {
        if (sessionContext.TargetMode == SearchFilterTargetMode.AllOpenTabs)
            return _mainVm.GetApplicableAllOpenTabsFilterSnapshot(filePath, sessionContext.SearchDataMode);

        var snapshot = _mainVm.GetApplicableCurrentTabFilterSnapshot(sessionContext.SearchDataMode);
        return snapshot != null && sessionContext.SelectedTab != null &&
               string.Equals(sessionContext.SelectedTab.FilePath, filePath, StringComparison.OrdinalIgnoreCase)
            ? snapshot
            : null;
    }

    private IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot> GetApplicableFilterSnapshotMap(
        string filePath,
        SearchSessionContext sessionContext)
        => CreateSingleFileFilterSnapshotMap(filePath, GetApplicableFilterSnapshot(filePath, sessionContext));

    private static IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot> CreateSingleFileFilterSnapshotMap(
        string? filePath,
        LogFilterSession.FilterSnapshot? snapshot)
    {
        if (snapshot == null || string.IsNullOrWhiteSpace(filePath))
            return new Dictionary<string, LogFilterSession.FilterSnapshot>(StringComparer.OrdinalIgnoreCase);

        return new Dictionary<string, LogFilterSession.FilterSnapshot>(StringComparer.OrdinalIgnoreCase)
        {
            [filePath] = snapshot
        };
    }

    private static Dictionary<string, IReadOnlyList<int>> BuildAllowedLineNumbers(
        IReadOnlyList<string> filePaths,
        IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot>? filterSnapshots)
    {
        var allowed = new Dictionary<string, IReadOnlyList<int>>(StringComparer.OrdinalIgnoreCase);
        if (filterSnapshots == null || filterSnapshots.Count == 0)
            return allowed;

        foreach (var filePath in filePaths)
        {
            if (!filterSnapshots.TryGetValue(filePath, out var snapshot) || snapshot.ByteMap != null)
                continue;

            allowed[filePath] = snapshot.MatchingLineNumbers;
        }

        return allowed;
    }

    private static Dictionary<string, SearchLineScope> BuildLineScopes(
        IReadOnlyList<string> filePaths,
        IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot>? filterSnapshots)
    {
        var scopes = new Dictionary<string, SearchLineScope>(StringComparer.OrdinalIgnoreCase);
        if (filterSnapshots == null || filterSnapshots.Count == 0)
            return scopes;

        foreach (var filePath in filePaths)
        {
            if (!filterSnapshots.TryGetValue(filePath, out var snapshot) || snapshot.ByteMap != null)
                continue;

            scopes[filePath] = new SearchLineScope
            {
                Mode = snapshot.LineSetMode == FilterLineSetMode.ExcludeMatching
                    ? SearchLineScopeMode.Exclude
                    : SearchLineScopeMode.IncludeOnly,
                HasSortedLineNumbers = snapshot.HasSortedLineNumbers,
                LineNumbers = snapshot.MatchingLineNumbers
            };
        }

        return scopes;
    }

    private static SearchRequestSourceMode ToRequestSourceMode(SearchDataMode sourceMode)
    {
        return sourceMode switch
        {
            SearchDataMode.Tail => SearchRequestSourceMode.Tail,
            _ => SearchRequestSourceMode.DiskSnapshot
        };
    }

    private void ClearResultForFile(string filePath)
    {
        AssertUiThread();
        DetachResultGenerationTracker(filePath);
        _filesWithParseableTimestamps.Remove(filePath);

        if (!_resultsByFilePath.Remove(filePath, out var fileResultVm))
            return;

        TotalHits -= fileResultVm.HitCount;
        Results.Remove(fileResultVm);
        CopyCurrentResultSetCommand.NotifyCanExecuteChanged();
        RequestVisibleRowsRefresh();
    }

    private void MergeResults(IReadOnlyList<SearchResult> results)
    {
        AssertUiThread();
        BeginResultPresentationUpdate();
        try
        {
            foreach (var result in results)
                MergeResult(result);
        }
        finally
        {
            EndResultPresentationUpdate(false);
        }
    }

    private async Task ApplySnapshotSearchResultsAsync(
        IReadOnlyList<SearchResult> results,
        IReadOnlyList<SearchTarget> targets,
        IReadOnlyDictionary<string, int> resultOrderSnapshot,
        SearchTailMonitoringSession session,
        CancellationToken ct)
    {
        var preparedResults = await Task.Run(
            () => PrepareSnapshotResults(results, targets, resultOrderSnapshot),
            ct).ConfigureAwait(false);

        await ApplyPreparedSnapshotResultsOnUiAsync(preparedResults, session, ct).ConfigureAwait(false);
    }

    private PreparedSnapshotResults PrepareSnapshotResults(
        IReadOnlyList<SearchResult> results,
        IReadOnlyList<SearchTarget> targets,
        IReadOnlyDictionary<string, int> resultOrderSnapshot)
    {
        var visibleResults = results
            .Where(result => result.Hits.Count > 0 || !string.IsNullOrWhiteSpace(result.Error))
            .OrderBy(result => GetResultOrder(result, resultOrderSnapshot))
            .ToList();
        var prepared = visibleResults
            .Select(result => CreateFileResultViewModel(CloneSearchResult(result), visibleResults.Count == 1))
            .ToList();
        var parseableTimestampPaths = results
            .Where(result => result.HasParseableTimestamps)
            .Select(result => result.FilePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var hasCappedResults = results.Any(result => result.HitLimitExceeded);
        return new PreparedSnapshotResults(
            prepared,
            parseableTimestampPaths,
            hasCappedResults,
            targets.ToDictionary(target => target.FilePath, StringComparer.OrdinalIgnoreCase));
    }

    private static int GetResultOrder(SearchResult result, IReadOnlyDictionary<string, int> resultOrderSnapshot)
        => resultOrderSnapshot.TryGetValue(result.FilePath, out var order)
            ? order
            : int.MaxValue;

    private void MergeResult(SearchResult result, SearchTailResultTarget? tailTracker = null)
    {
        AssertUiThread();
        RestoreVisibleExecutionStateFromActiveSessionIfNeeded();

        if (result.HasParseableTimestamps)
            _filesWithParseableTimestamps.Add(result.FilePath);
        if (result.HitLimitExceeded)
            _hasCappedResults = true;

        if (!_resultsByFilePath.TryGetValue(result.FilePath, out var fileResultVm))
        {
            if (result.Hits.Count == 0 && string.IsNullOrWhiteSpace(result.Error))
                return;

            fileResultVm = CreateFileResultViewModel(new SearchResult
            {
                FilePath = result.FilePath,
                GenerationEvidence = result.GenerationEvidence
            }, Results.Count == 0);
            if (tailTracker != null)
                CorrelateAndTrackResult(fileResultVm, CreateTailSearchTarget(tailTracker));

            _resultsByFilePath[result.FilePath] = fileResultVm;
            InsertResultInCanonicalOrder(fileResultVm);
        }
        else if (result.ReplayedByteOffset == null && result.Hits.Count == 0 && string.IsNullOrWhiteSpace(result.Error))
        {
            fileResultVm.SetError(null);
            if (fileResultVm.HitCount == 0)
                ClearResultForFile(result.FilePath);
            return;
        }

        var hitsBefore = fileResultVm.HitCount;
        var changedHits = false;
        BeginResultPresentationUpdate();
        try
        {
            changedHits = result.ReplayedByteOffset is { } offset
                ? fileResultVm.ReplaceByteHit(offset, result.Hits)
                : fileResultVm.AddHits(result.Hits);
        }
        finally
        {
            EndResultPresentationUpdate(fileResultVm.IsExpanded && changedHits);
        }

        TotalHits += fileResultVm.HitCount - hitsBefore;
        fileResultVm.SetError(result.Error);
        if (fileResultVm.HitCount == 0 && string.IsNullOrWhiteSpace(result.Error))
            ClearResultForFile(result.FilePath);
    }

    private int GetRetainedHitCount(string filePath)
        => _resultsByFilePath.TryGetValue(filePath, out var result)
            ? result.HitCount
            : 0;

    private static SearchTarget CreateTailSearchTarget(SearchTailResultTarget tracker)
        => new()
        {
            FilePath = tracker.FilePath,
            Encoding = tracker.Encoding,
            Tab = tracker.Tab,
            SearchBoundaryLine = tracker.SearchBoundaryLine,
            SearchContentVersion = tracker.SearchContentVersion,
            GenerationEvidence = tracker.GenerationEvidence
        };

    private void CacheResultFileOrder(IReadOnlyList<SearchTarget> targets, SearchSessionContext sessionContext)
    {
        _resultFileOrderByPath.Clear();
        if (sessionContext.TargetMode != SearchFilterTargetMode.AllOpenTabs || targets.Count == 0)
            return;

        var targetPaths = targets
            .Select(target => target.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nextIndex = 0;

        foreach (var filePath in sessionContext.ResultFileOrderSnapshot)
        {
            if (targetPaths.Contains(filePath) && !_resultFileOrderByPath.ContainsKey(filePath))
                _resultFileOrderByPath[filePath] = nextIndex++;
        }

        foreach (var target in targets)
        {
            if (!_resultFileOrderByPath.ContainsKey(target.FilePath))
                _resultFileOrderByPath[target.FilePath] = nextIndex++;
        }
    }

    private void InsertResultInCanonicalOrder(FileSearchResultViewModel fileResultVm, bool incremental = false)
    {
        AssertUiThread();
        var targetOrder = _resultFileOrderByPath.GetValueOrDefault(fileResultVm.FilePath, int.MaxValue);
        var lower = 0;
        var upper = Results.Count;
        while (lower < upper)
        {
            var middle = lower + (upper - lower) / 2;
            var existingOrder = _resultFileOrderByPath.GetValueOrDefault(Results[middle].FilePath, int.MaxValue);
            if (existingOrder <= targetOrder)
                lower = middle + 1;
            else
                upper = middle;
        }

        Results.Insert(lower, fileResultVm);
        if (incremental)
            VisibleRows.InsertIncremental(fileResultVm, Results);
        else
            RequestVisibleRowsRefresh();
    }

    private string BuildSnapshotStatus()
    {
        if (TotalHits == 0)
        {
            var fileFailures = _resultsByFilePath.Values.Count(result => result.Error != null);
            return AppendCapStatus(fileFailures == 0 ? "No matches" : $"No matches. {fileFailures:N0} file(s) could not be searched.");
        }
        var filesWithHits = _resultsByFilePath.Values.Count(r => r.HitCount > 0);
        return AppendCapStatus($"{TotalHits:N0} line(s) in {filesWithHits} file(s)");
    }

    private string BuildTailStatus(SearchDataMode searchDataMode)
    {
        var filesWithHits = _resultsByFilePath.Values.Count(r => r.HitCount > 0);
        if (IsMonitoringNewMatches)
            return AppendCapStatus($"Monitoring new matches for {_activeMonitoringFileCount:N0} file(s): {TotalHits:N0} line(s) in {filesWithHits} file(s)");

        return searchDataMode switch
        {
            SearchDataMode.Tail => AppendCapStatus($"Monitoring tail: {TotalHits:N0} line(s) in {filesWithHits} file(s)"),
            _ => BuildSnapshotStatus()
        };
    }

    private string AppendCapStatus(string status)
        => _hasCappedResults
            ? $"{status}. Results capped; narrow the query to see more."
            : status;

    private string BuildMonitorNewMatchesToolTip()
    {
        return _monitorableResultSet?.TargetMode == SearchFilterTargetMode.AllOpenTabs
            ? "Monitor new matches in the files from this search."
            : "Monitor new matches in the file from this search.";
    }

    private void UpdateMonitorableResultSet(
        SearchSessionContext sessionContext,
        IReadOnlyList<SearchTarget> targets,
        IReadOnlyList<SearchResult> results)
    {
        if (sessionContext.SearchDataMode != SearchDataMode.DiskSnapshot || targets.Count == 0)
        {
            _monitorableResultSet = null;
            return;
        }

        var resultsByPath = results
            .Where(result => !string.IsNullOrWhiteSpace(result.FilePath))
            .GroupBy(result => result.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        var resultFiles = new List<MonitorableResultFileState>(targets.Count);
        foreach (var target in targets)
        {
            if (!resultsByPath.TryGetValue(target.FilePath, out var result) ||
                !string.IsNullOrWhiteSpace(result.Error))
            {
                _monitorableResultSet = null;
                return;
            }

            var evidence = CorrelateGenerationEvidence(
                result.GenerationEvidence,
                target);
            ByteSearchCursor? byteCursor = null;
            if (target.Tab?.UsesByteNavigation == true)
            {
                if (result.ByteSnapshot is not { } snapshot || result.EvaluatedThroughByte != snapshot.DecodableEnd ||
                    evidence.Correlation != FileGenerationCorrelation.Current)
                {
                    _monitorableResultSet = null;
                    return;
                }
                var last = result.LastEvaluatedByteLine;
                byteCursor = new(snapshot, snapshot.DecodableEnd, result.EvaluatedThroughLine, last,
                    last is { } row && result.Hits.LastOrDefault()?.SourceBounds?.Start == row.Start);
            }
            var evaluatedThroughLine = Math.Max(
                0,
                result.EvaluatedThroughLine ?? target.SearchBoundaryLine);
            if (result.HitLimitExceeded)
                evaluatedThroughLine = Math.Max(evaluatedThroughLine, target.SearchBoundaryLine);

            resultFiles.Add(new MonitorableResultFileState(
                target.FilePath,
                target.Tab?.TabInstanceId,
                evaluatedThroughLine,
                target.SearchContentVersion,
                target.Encoding,
                evidence) { ByteCursor = byteCursor });
        }

        if (resultFiles.Count == 0)
        {
            _monitorableResultSet = null;
            return;
        }

        _monitorableResultSet = new MonitorableResultSetState
        {
            TargetMode = sessionContext.TargetMode,
            SearchDataMode = sessionContext.SearchDataMode,
            Query = sessionContext.Query,
            IsRegex = sessionContext.IsRegex,
            CaseSensitive = sessionContext.CaseSensitive,
            FromTimestamp = sessionContext.FromTimestamp,
            ToTimestamp = sessionContext.ToTimestamp,
            ExecutionState = sessionContext.TargetMode == SearchFilterTargetMode.AllOpenTabs
                ? new AllOpenTabsExecutionState(resultFiles.Select(file => file.FilePath).ToList())
                : CloneExecutionState(sessionContext.ExecutionState),
            Files = resultFiles
        };

        _visibleOutputExecutionState = CloneExecutionState(_monitorableResultSet.ExecutionState);
    }

    private static FileScanGenerationEvidence CorrelateGenerationEvidence(
        FileScanGenerationEvidence evidence,
        SearchTarget target)
    {
        if (evidence.Correlation == FileGenerationCorrelation.Stale)
            return evidence;

        if (target.Tab != null &&
            (target.Tab.SearchContentVersion != target.SearchContentVersion ||
             target.Tab.EffectiveEncoding != target.Encoding))
        {
            return evidence with { Correlation = FileGenerationCorrelation.Stale };
        }

        if (target.Tab == null ||
            !evidence.Token.IsKnown ||
            !target.Tab.CurrentGenerationToken.IsKnown)
        {
            return evidence with { Correlation = FileGenerationCorrelation.Unknown };
        }

        return evidence.Token == target.Tab.CurrentGenerationToken
            ? evidence
            : evidence with { Correlation = FileGenerationCorrelation.Stale };
    }

    private void CorrelateAndTrackResult(
        FileSearchResultViewModel result,
        SearchTarget? target)
    {
        if (target?.Tab == null)
        {
            var noTabEvidence = result.GenerationEvidence.Correlation == FileGenerationCorrelation.Stale
                ? result.GenerationEvidence
                : result.GenerationEvidence with { Correlation = FileGenerationCorrelation.Unknown };
            result.SetGenerationCorrelation(
                noTabEvidence,
                tabInstanceId: null,
                searchContentVersion: 0,
                FileEncoding.Auto);
            return;
        }

        var evidence = CorrelateGenerationEvidence(result.GenerationEvidence, target);
        result.SetGenerationCorrelation(
            evidence,
            target.Tab.TabInstanceId,
            target.SearchContentVersion,
            target.Encoding);
        if (evidence.Correlation != FileGenerationCorrelation.Stale)
            AttachResultGenerationTracker(result, target.Tab);
    }

    private void AttachResultGenerationTracker(
        FileSearchResultViewModel result,
        LogTabViewModel tab)
    {
        DetachResultGenerationTracker(result.FilePath);
        var tracker = new ResultGenerationTracker(result, tab);
        PropertyChangedEventHandler handler = (_, e) => OnResultGenerationPropertyChanged(tracker, e);
        tracker.PropertyChangedHandler = handler;
        tab.PropertyChanged += handler;
        _resultGenerationTrackers[result.FilePath] = tracker;
        ApplyResultGenerationStaleness(tracker);
    }

    private void OnResultGenerationPropertyChanged(
        ResultGenerationTracker tracker,
        PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (
                nameof(LogTabViewModel.SearchContentVersion) or
                nameof(LogTabViewModel.EffectiveEncoding) or
                nameof(LogTabViewModel.CurrentGenerationToken)))
            return;

        if (_uiDispatcher.CheckAccess())
            ApplyResultGenerationStaleness(tracker);
        else
            _ = _uiDispatcher.InvokeAsync(() => ApplyResultGenerationStaleness(tracker));
    }

    private void ApplyResultGenerationStaleness(ResultGenerationTracker tracker)
    {
        if (!_resultGenerationTrackers.TryGetValue(tracker.Result.FilePath, out var current) ||
            !ReferenceEquals(current, tracker))
        {
            return;
        }

        if (!tracker.TryGetTab(out var tab))
        {
            _resultGenerationTrackers.Remove(tracker.Result.FilePath);
            return;
        }

        var evidence = tracker.Result.GenerationEvidence;
        var tokenChanged = evidence.Token.IsKnown &&
                           tab.CurrentGenerationToken.IsKnown &&
                           evidence.Token != tab.CurrentGenerationToken;
        if (!tokenChanged &&
            tracker.Result.CorrelatedSearchContentVersion == tab.SearchContentVersion &&
            tracker.Result.CorrelatedEncoding == tab.EffectiveEncoding)
        {
            return;
        }

        tracker.Result.MarkGenerationStale();
        MarkMonitorableFileGenerationStale(tracker.Result.FilePath, tracker.Result.GenerationEvidence);
        DetachResultGenerationTracker(tracker.Result.FilePath);
    }

    private void MarkMonitorableFileGenerationStale(
        string filePath,
        FileScanGenerationEvidence generationEvidence)
    {
        if (_monitorableResultSet == null)
            return;

        var changed = false;
        var files = _monitorableResultSet.Files
            .Select(file =>
            {
                if (!string.Equals(file.FilePath, filePath, StringComparison.OrdinalIgnoreCase) ||
                    file.GenerationEvidence.Correlation == FileGenerationCorrelation.Stale)
                {
                    return file;
                }

                changed = true;
                return file with
                {
                    GenerationEvidence = generationEvidence with { Correlation = FileGenerationCorrelation.Stale }
                };
            })
            .ToList();
        if (!changed)
            return;

        _monitorableResultSet = new MonitorableResultSetState
        {
            TargetMode = _monitorableResultSet.TargetMode,
            SearchDataMode = _monitorableResultSet.SearchDataMode,
            Query = _monitorableResultSet.Query,
            IsRegex = _monitorableResultSet.IsRegex,
            CaseSensitive = _monitorableResultSet.CaseSensitive,
            FromTimestamp = _monitorableResultSet.FromTimestamp,
            ToTimestamp = _monitorableResultSet.ToTimestamp,
            ExecutionState = CloneExecutionState(_monitorableResultSet.ExecutionState),
            Files = files
        };
        RaiseMonitoringStateChanged();
    }

    private void DetachResultGenerationTracker(string filePath)
    {
        if (!_resultGenerationTrackers.Remove(filePath, out var tracker))
            return;

        if (tracker.PropertyChangedHandler != null && tracker.TryGetTab(out var tab))
            tab.PropertyChanged -= tracker.PropertyChangedHandler;
    }

    private void DetachResultGenerationTrackers()
    {
        foreach (var tracker in _resultGenerationTrackers.Values)
        {
            if (tracker.PropertyChangedHandler != null && tracker.TryGetTab(out var tab))
                tab.PropertyChanged -= tracker.PropertyChangedHandler;
        }

        _resultGenerationTrackers.Clear();
    }

    private bool IsCurrentSession(SearchTailMonitoringSession session)
        => ReferenceEquals(_searchSession, session);

    private void CancelActiveSearchSession(bool updateUi)
    {
        var current = _searchSession;
        _searchSession = null;
        current?.Retire();
        VisibleRows.EndIncremental(Results);

        _resultFileOrderByPath.Clear();
        _activeSessionContext = null;
        _activeSessionExecutionState = null;
        _activeMonitoringExecutionState = null;
        _activeMonitoringFileCount = 0;
        RaiseMonitoringStateChanged();

        if (updateUi && current != null)
        {
            IsSearching = false;
            SetBaseStatusText(_snapshotCoverage == null ? "Search cancelled" : $"Search cancelled. {_snapshotCoverage}.",
                SearchStatusPresentation.Cancelled);
        }
        _snapshotCoverage = null;
    }

    [RelayCommand]
    private void CancelSearch()
    {
        CancelActiveSearchSession(updateUi: true);
    }

    private void CheckSearchSize(SearchTailMonitoringSession session, long count)
    {
        if (!IsCurrentSession(session) || _largeSearchApproved || count <= SearchResultCheckpoint.Threshold)
            return;

        var warning = new SearchWarning("Large number of search results",
            $"This search has collected {count:N0} matching lines. Continuing may use a large amount of memory " +
            "and make WeezTail unresponsive.\n\nStopping clears the results and keeps your query.",
            "Stop and clear results", "Continue searching");
        var approved = _confirmWarning(warning, session.Token);
        // The dialog can run queued UI work, including a change of search or scope.
        if (!IsCurrentSession(session))
            return;

        if (approved)
            _largeSearchApproved = true;
        else
            ClearSearchOutput(keepQuery: true);
    }

    [RelayCommand]
    private void ClearResults()
    {
        if (AreResultsInteractionEnabled)
            ClearSearchOutput(keepQuery: false);
    }

    private void ClearSearchOutput(bool keepQuery)
    {
        CancelActiveSearchSession(updateUi: false);
        IsSearching = false;
        ClearVisibleResults();
        _resultFileOrderByPath.Clear();
        if (!keepQuery)
            Query = string.Empty;
        _baseStatusText = string.Empty;
        _baseStatusPresentation = SearchStatusPresentation.None;
        _visibleOutputExecutionState = null;
        _visibleOutputTargetMode = null;
        _visibleOutputSearchDataMode = null;
        _invalidationStatusText = string.Empty;
        _visibleOutputFreshness = SearchOutputFreshness.None;
        RefreshVisibleStatusText();
    }

    [RelayCommand]
    private void ToggleMonitoringNewMatches()
    {
        if (IsMonitoringNewMatches)
        {
            StopMonitoringNewMatches();
            return;
        }

        StartMonitoringNewMatches();
    }

    [RelayCommand]
    private void StartMonitoringNewMatches()
    {
        if (!AreExecutionControlsEnabled || !CanStartMonitoringNewMatches())
            return;

        var resultSet = CloneMonitorableResultSet(_monitorableResultSet);
        if (resultSet == null)
            return;

        var executionState = CloneExecutionState(resultSet.ExecutionState);
        if (executionState == null)
            return;

        var monitoringTargets = BuildMonitoringTargets(resultSet);
        if (monitoringTargets.Count == 0)
            return;

        if (HasStaleMonitoringTarget(monitoringTargets))
        {
            SetBaseStatusText("Monitoring could not start because file content changed.", SearchStatusPresentation.HeaderOnly);
            return;
        }

        CancelActiveSearchSession(updateUi: false);

        var monitorSession = CreateOwnedSearchSession();
        _searchSession = monitorSession;
        var sessionContext = CreateMonitoringSessionContext(resultSet, executionState);
        _activeSessionContext = sessionContext;
        _activeMonitoringExecutionState = executionState;
        _activeMonitoringFileCount = monitoringTargets.Count;
        InitializeTailTrackers(monitoringTargets, sessionContext, monitorSession, monitoring: true);
        SetBaseStatusText(BuildTailStatus(SearchDataMode.Tail), SearchStatusPresentation.HeaderOnly);
        RaiseMonitoringStateChanged();
    }

    [RelayCommand]
    private void StopMonitoringNewMatches()
    {
        if (!IsMonitoringNewMatches)
            return;

        CancelActiveSearchSession(updateUi: false);
        SetBaseStatusText(BuildSnapshotStatus(), SearchStatusPresentation.HeaderOnly);
    }

    private SearchTailMonitoringSession CreateOwnedSearchSession(bool hasInitialExecution = false)
    {
        var session = new SearchTailMonitoringSession(_searchService, _uiDispatcher, hasInitialExecution);
        lock (_searchOwnershipGate) _ownedSearchSessions.Add(session);
        _ = session.Completion.ContinueWith(completed =>
        {
            if (completed.IsCompletedSuccessfully)
            {
                lock (_searchOwnershipGate) _ownedSearchSessions.Remove(session);
            }
            else if (completed.IsFaulted)
                _ = completed.Exception; // Retain the faulted owner for aggregate shutdown evidence.
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return session;
    }

    internal Task ShutdownTask
    {
        get
        {
            lock (_searchOwnershipGate)
                return Task.WhenAll(_ownedSearchSessions.Select(session => session.Completion).Append(_copyTask));
        }
    }

    internal void BeginShutdown()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0) return;
        _copyCancellation?.Cancel();
        CancelActiveSearchSession(updateUi: false);
        _scopeStateStore.Persist(CaptureCurrentScopeState());
        DetachResultGenerationTrackers();
        _sharedOptions.PropertyChanged -= SharedOptions_PropertyChanged;
    }

    public void Dispose() => BeginShutdown();

    internal void RefreshLoadFreezeState()
    {
        var reason = ExecutionWaitReason;
        var enabled = Volatile.Read(ref _shutdownStarted) == 0 && reason.Length == 0;
        if (_publishedExecutionWaitReason != reason)
        {
            _publishedExecutionWaitReason = reason;
            OnPropertyChanged(nameof(ExecutionWaitReason));
        }
        if (_publishedExecutionEnabled != enabled)
        {
            _publishedExecutionEnabled = enabled;
            OnPropertyChanged(nameof(AreExecutionControlsEnabled));
            ExecuteSearchCommand.NotifyCanExecuteChanged();
        }
    }

    internal void RefreshFilterApplicabilityState()
        => OnPropertyChanged(nameof(SearchExecuteButtonText));

    internal void OnScopeChanging(WorkspaceScopeKey nextScopeKey)
    {
        if (nextScopeKey.Equals(_scopeStateStore.ActiveScopeKey))
            return;

        var activeState = CaptureCurrentScopeState();
        if (IsMonitoringNewMatches)
        {
            CancelActiveSearchSession(updateUi: false);
            activeState.VisibleOutputFreshness = activeState.Results.Count > 0 || activeState.ExecutionState != null
                ? SearchOutputFreshness.Stale
                : SearchOutputFreshness.None;
        }

        if (IsSearching)
        {
            var hadVisibleOutput = activeState.Results.Count > 0 ||
                                   !string.IsNullOrWhiteSpace(activeState.BaseStatusText) ||
                                   activeState.ExecutionState != null;
            CancelActiveSearchSession(updateUi: false);
            IsSearching = false;
            activeState.VisibleOutputFreshness = hadVisibleOutput
                ? SearchOutputFreshness.ScopeExitCancelled
                : SearchOutputFreshness.None;
        }

        _scopeStateStore.BeginScopeChange(nextScopeKey, activeState);
    }

    internal void OnScopeContextChanged()
    {
        RefreshLoadFreezeState();
        var scopeSnapshot = _mainVm.GetActiveScopeSnapshot();
        _activeScopeSnapshot = scopeSnapshot;
        if (scopeSnapshot.ScopeKey.Equals(_scopeStateStore.ActiveScopeKey) &&
            _scopeStateStore.PendingScopeKey == null)
        {
            RecorrelateVisibleResults();
            CancelActiveSearchIfOutputContextChanged();
            ApplyVisibleOutputInvalidationIfNeeded();
            RefreshFilterApplicabilityState();
            RefreshVisibleStatusText();
            return;
        }

        RestoreScopeState(_scopeStateStore.ActivateScope(scopeSnapshot.ScopeKey));
    }

    internal void ResetScopeState(WorkspaceScopeKey scopeKey)
    {
        _scopeStateStore.ResetScope(scopeKey);
        if (!scopeKey.Equals(_scopeStateStore.ActiveScopeKey))
            return;

        CancelActiveSearchSession(updateUi: false);
        IsSearching = false;
        _activeScopeSnapshot = _mainVm.GetActiveScopeSnapshot();
        RestoreScopeState(new ScopeOwnedSearchState());
    }

    internal void OnSelectedTabChanged(LogTabViewModel? selectedTab)
    {
        RefreshLoadFreezeState();
        if (_scopeStateStore.PendingScopeKey != null)
            return;

        _activeScopeSnapshot = _mainVm.GetActiveScopeSnapshot();
        RecorrelateVisibleResults();
        CancelActiveSearchIfOutputContextChanged();
        ApplyVisibleOutputInvalidationIfNeeded();
        RefreshFilterApplicabilityState();
        RefreshVisibleStatusText();
    }

    private ScopeOwnedSearchState CaptureCurrentScopeState()
    {
        return new ScopeOwnedSearchState
        {
            Query = Query,
            IsRegex = IsRegex,
            CaseSensitive = CaseSensitive,
            TargetMode = TargetMode,
            FromTimestamp = FromTimestamp,
            ToTimestamp = ToTimestamp,
            SearchDataMode = SearchDataMode,
            LargeSearchApproved = _largeSearchApproved,
            Results = CaptureResultStates(),
            BaseStatusText = _baseStatusText,
            BaseStatusPresentation = _baseStatusPresentation,
            ExecutionState = CloneExecutionState(_visibleOutputExecutionState),
            OutputTargetMode = _visibleOutputTargetMode,
            OutputSearchDataMode = _visibleOutputSearchDataMode,
            MonitorableResultSet = CloneMonitorableResultSet(_monitorableResultSet),
            VisibleOutputFreshness = _visibleOutputFreshness
        };
    }

    private void RestoreScopeState(ScopeOwnedSearchState state)
    {
        Query = state.Query;
        IsRegex = state.IsRegex;
        CaseSensitive = state.CaseSensitive;
        TargetMode = state.TargetMode;
        FromTimestamp = state.FromTimestamp;
        ToTimestamp = state.ToTimestamp;
        SearchDataMode = state.SearchDataMode;

        ClearVisibleResults();
        _activeSessionContext = null;
        _activeSessionExecutionState = null;
        _largeSearchApproved = state.LargeSearchApproved;
        _baseStatusText = state.BaseStatusText;
        _baseStatusPresentation = state.BaseStatusPresentation;
        _visibleOutputExecutionState = CloneExecutionState(state.ExecutionState);
        _visibleOutputTargetMode = state.OutputTargetMode;
        _visibleOutputSearchDataMode = state.OutputSearchDataMode;
        _monitorableResultSet = CloneMonitorableResultSet(state.MonitorableResultSet);
        _visibleOutputFreshness = state.VisibleOutputFreshness;
        _invalidationStatusText = string.Empty;
        IsSearching = false;
        RestoreResultStates(state.Results);
        ApplyVisibleOutputInvalidationIfNeeded();
        RefreshVisibleStatusText();
    }

    private List<FileSearchResultState> CaptureResultStates()
        => Results.Select(result => result.CaptureState()).ToList();

    private void RestoreResultStates(IReadOnlyList<FileSearchResultState> resultStates)
    {
        AssertUiThread();
        var resultVms = new List<FileSearchResultViewModel>(resultStates.Count);
        foreach (var resultState in resultStates)
        {
            var resultVm = new FileSearchResultViewModel(
                new SearchResult
                {
                    FilePath = resultState.FilePath,
                    Hits = resultState.Hits.ToList(),
                    Error = resultState.Error,
                    GenerationEvidence = resultState.GenerationEvidence
                },
                _mainVm,
                OnResultPresentationChanged)
            {
                IsExpanded = resultState.IsExpanded
            };
            resultVm.SetGenerationCorrelation(
                resultState.GenerationEvidence,
                resultState.CorrelatedTabInstanceId,
                resultState.CorrelatedSearchContentVersion,
                resultState.CorrelatedEncoding);
            RecorrelateRestoredResult(resultVm);
            resultVms.Add(resultVm);
        }

        foreach (var resultVm in resultVms)
        {
            _resultsByFilePath[resultVm.FilePath] = resultVm;
            TotalHits += resultVm.HitCount;
        }

        ResultItems.ReplaceAll(resultVms);
        RefreshVisibleRows();
    }

    private void RecorrelateRestoredResult(FileSearchResultViewModel result)
    {
        var tab = ResolveCorrelatedOpenTab(
            _activeScopeSnapshot.OpenTabs,
            result.FilePath,
            result.CorrelatedTabInstanceId,
            result.CorrelatedEncoding,
            result.GenerationEvidence);
        if (tab == null)
        {
            result.SetGenerationCorrelation(
                result.GenerationEvidence.Correlation == FileGenerationCorrelation.Stale
                    ? result.GenerationEvidence
                    : result.GenerationEvidence with { Correlation = FileGenerationCorrelation.Unknown },
                result.CorrelatedTabInstanceId,
                result.CorrelatedSearchContentVersion,
                result.CorrelatedEncoding);
            if (result.GenerationEvidence.Correlation == FileGenerationCorrelation.Stale)
                MarkMonitorableFileGenerationStale(result.FilePath, result.GenerationEvidence);
            return;
        }

        var evidence = result.GenerationEvidence;
        if (evidence.Correlation != FileGenerationCorrelation.Stale &&
            !string.Equals(result.CorrelatedTabInstanceId, tab.TabInstanceId, StringComparison.Ordinal))
        {
            var knownMismatch = (evidence.Token.IsKnown &&
                                 tab.CurrentGenerationToken.IsKnown &&
                                 evidence.Token != tab.CurrentGenerationToken) ||
                                result.CorrelatedEncoding != FileEncoding.Auto &&
                                result.CorrelatedEncoding != tab.EffectiveEncoding;
            evidence = evidence with
            {
                Correlation = knownMismatch
                    ? FileGenerationCorrelation.Stale
                    : FileGenerationCorrelation.Unknown
            };
        }
        else if (evidence.Correlation != FileGenerationCorrelation.Stale)
        {
            var tokenChanged = evidence.Token.IsKnown &&
                               tab.CurrentGenerationToken.IsKnown &&
                               evidence.Token != tab.CurrentGenerationToken;
            if (tokenChanged ||
                result.CorrelatedSearchContentVersion != tab.SearchContentVersion ||
                result.CorrelatedEncoding != tab.EffectiveEncoding)
            {
                evidence = evidence with { Correlation = FileGenerationCorrelation.Stale };
            }
        }

        result.SetGenerationCorrelation(
            evidence,
            tab.TabInstanceId,
            tab.SearchContentVersion,
            tab.EffectiveEncoding);
        if (evidence.Correlation == FileGenerationCorrelation.Stale)
            MarkMonitorableFileGenerationStale(result.FilePath, evidence);
        if (evidence.Correlation != FileGenerationCorrelation.Stale)
            AttachResultGenerationTracker(result, tab);
    }

    private static LogTabViewModel? ResolveCorrelatedOpenTab(
        IReadOnlyList<WorkspaceOpenTabSnapshot> openTabs,
        string filePath,
        string? correlatedTabInstanceId,
        FileEncoding correlatedEncoding,
        FileScanGenerationEvidence generationEvidence)
    {
        var candidates = openTabs
            .Where(candidate => string.Equals(candidate.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
            .Select(candidate => candidate.Tab)
            .ToList();
        if (candidates.Count == 0)
            return null;

        var exactTab = candidates.FirstOrDefault(candidate =>
            string.Equals(candidate.TabInstanceId, correlatedTabInstanceId, StringComparison.Ordinal));
        if (exactTab != null)
            return exactTab;

        var encodingCompatible = candidates.Where(candidate =>
            correlatedEncoding == FileEncoding.Auto || candidate.EffectiveEncoding == correlatedEncoding);
        var knownGenerationMatch = encodingCompatible.FirstOrDefault(candidate =>
            generationEvidence.Token.IsKnown &&
            candidate.CurrentGenerationToken.IsKnown &&
            generationEvidence.Token == candidate.CurrentGenerationToken);
        if (knownGenerationMatch != null)
            return knownGenerationMatch;

        return encodingCompatible.FirstOrDefault(candidate =>
                   !generationEvidence.Token.IsKnown ||
                   !candidate.CurrentGenerationToken.IsKnown ||
                   generationEvidence.Token == candidate.CurrentGenerationToken)
               ?? candidates[0];
    }

    private void RecorrelateVisibleResults()
    {
        DetachResultGenerationTrackers();
        foreach (var result in Results)
            RecorrelateRestoredResult(result);
    }

    private void ClearVisibleResults()
    {
        AssertUiThread();
        _copyCancellation?.Cancel();
        DetachResultGenerationTrackers();
        ResultItems.ReplaceAll(Array.Empty<FileSearchResultViewModel>());
        _resultsByFilePath.Clear();
        _filesWithParseableTimestamps.Clear();
        TotalHits = 0;
        _largeSearchApproved = false;
        CopyCurrentResultSetCommand.NotifyCanExecuteChanged();
        _hasCappedResults = false;
        _monitorableResultSet = null;
        RefreshVisibleRows();
    }

    private void RestoreVisibleExecutionStateFromActiveSessionIfNeeded()
    {
        if (_visibleOutputExecutionState == null && _activeSessionExecutionState != null)
        {
            _visibleOutputExecutionState = CloneExecutionState(_activeSessionExecutionState);
            _visibleOutputTargetMode = _activeSessionContext?.TargetMode;
            _visibleOutputSearchDataMode = _activeSessionContext?.SearchDataMode;
        }
    }

    private SearchSessionContext CreateSearchSessionContext(SearchDataMode searchDataMode, WorkspaceScopeSnapshot scopeSnapshot)
    {
        var targetMode = TargetMode;
        var selectedTab = targetMode == SearchFilterTargetMode.CurrentTab
            ? _mainVm.SelectedTab
            : null;
        var executionState = CreateExecutionState(scopeSnapshot, targetMode, selectedTab);
        return new SearchSessionContext
        {
            TargetMode = targetMode,
            MaxHitsPerFile = _mainVm.MaxSearchResultsPerFile,
            SearchDataMode = searchDataMode,
            Query = Query,
            IsRegex = IsRegex,
            CaseSensitive = CaseSensitive,
            FromTimestamp = NormalizeSearchTimestamp(FromTimestamp),
            ToTimestamp = NormalizeSearchTimestamp(ToTimestamp),
            ScopeSnapshot = scopeSnapshot,
            SelectedTab = selectedTab,
            ExecutionState = executionState,
            ResultFileOrderSnapshot = _mainVm.GetSearchResultFileOrderSnapshot().ToList()
        };
    }

    private static string? NormalizeSearchTimestamp(string value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private SearchExecutionState? CreateExecutionState(
        WorkspaceScopeSnapshot scopeSnapshot,
        SearchFilterTargetMode targetMode,
        LogTabViewModel? selectedTab)
    {
        return targetMode == SearchFilterTargetMode.AllOpenTabs
            ? new AllOpenTabsExecutionState(_mainVm.GetAllOpenTabsExecutionFileOrderSnapshot(_mainVm.ActiveScopeDashboardId))
            : selectedTab == null
                ? null
                : new CurrentTabExecutionState(selectedTab.TabInstanceId, selectedTab.FilePath);
    }

    private void SetBaseStatusText(string statusText, SearchStatusPresentation presentation = SearchStatusPresentation.HeaderOnly)
    {
        _baseStatusText = statusText;
        _baseStatusPresentation = string.IsNullOrWhiteSpace(statusText)
            ? SearchStatusPresentation.None
            : presentation;
        if (!string.IsNullOrWhiteSpace(statusText))
            RestoreVisibleExecutionStateFromActiveSessionIfNeeded();

        RefreshVisibleStatusText();
    }

    private void RefreshVisibleStatusText()
    {
        StatusText = GetVisibleInlineStatusText();
        ResultsHeaderText = _copyingResults ? "Copying results…" : GetVisibleResultsHeaderText();
        RaiseMonitoringStateChanged();
    }

    private string GetVisibleInlineStatusText()
    {
        if (_visibleOutputFreshness == SearchOutputFreshness.Stale && _baseStatusPresentation == SearchStatusPresentation.Cancelled)
            return _baseStatusText;
        if (_visibleOutputFreshness != SearchOutputFreshness.None)
            return string.Empty;

        return _baseStatusPresentation is SearchStatusPresentation.InlineOnly or SearchStatusPresentation.Both or SearchStatusPresentation.Cancelled
            ? _baseStatusText
            : string.Empty;
    }

    private string GetVisibleResultsHeaderText()
    {
        if (_visibleOutputFreshness == SearchOutputFreshness.ScopeExitCancelled)
            return ScopeExitCancelledStatusText;

        if (_visibleOutputFreshness == SearchOutputFreshness.Stale)
            return _baseStatusPresentation == SearchStatusPresentation.Cancelled
                ? $"{_baseStatusText} {SearchOutputStaleStatusText}" : SearchOutputStaleStatusText;

        if (!string.IsNullOrWhiteSpace(_invalidationStatusText))
            return _invalidationStatusText;

        return _baseStatusPresentation is SearchStatusPresentation.HeaderOnly or SearchStatusPresentation.Both or SearchStatusPresentation.Cancelled
            ? _baseStatusText
            : string.Empty;
    }

    private bool MatchesCurrentTabExecution(CurrentTabExecutionState executionState)
    {
        var selectedTab = _mainVm.SelectedTab;
        return selectedTab != null &&
               string.Equals(selectedTab.TabInstanceId, executionState.TabInstanceId, StringComparison.Ordinal) &&
               string.Equals(selectedTab.FilePath, executionState.FilePath, StringComparison.OrdinalIgnoreCase);
    }

    private bool MatchesAllOpenTabsExecution(AllOpenTabsExecutionState executionState)
    {
        var currentOrderedPaths = _mainVm.GetAllOpenTabsExecutionFileOrderSnapshot(_mainVm.ActiveScopeDashboardId);
        if (currentOrderedPaths.Count != executionState.OrderedFilePaths.Count)
            return false;

        for (var i = 0; i < currentOrderedPaths.Count; i++)
        {
            if (!string.Equals(currentOrderedPaths[i], executionState.OrderedFilePaths[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private bool MatchesMonitorableAllOpenTabsExecution(AllOpenTabsExecutionState executionState)
    {
        var currentPaths = WorkspaceScopeOrdering.GetDistinctOrderedOpenTabs(_mainVm.GetActiveScopeSnapshot().OpenTabs)
            .Select(openTab => openTab.FilePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return executionState.OrderedFilePaths.All(currentPaths.Contains);
    }

    private bool CanStartMonitoringNewMatches()
    {
        if (IsSearching ||
            IsMonitoringNewMatches ||
            _visibleOutputSearchDataMode != SearchDataMode.DiskSnapshot ||
            _monitorableResultSet == null)
        {
            return false;
        }

        return _monitorableResultSet.ExecutionState switch
        {
            CurrentTabExecutionState currentTabExecutionState => MatchesCurrentTabExecution(currentTabExecutionState),
            AllOpenTabsExecutionState allOpenTabsExecutionState => MatchesMonitorableAllOpenTabsExecution(allOpenTabsExecutionState),
            _ => false
        };
    }

    private void RaiseMonitoringStateChanged()
    {
        OnPropertyChanged(nameof(IsMonitoringNewMatches));
        OnPropertyChanged(nameof(IsMonitorNewMatchesChecked));
        OnPropertyChanged(nameof(IsMonitorNewMatchesVisible));
        OnPropertyChanged(nameof(IsMonitorNewMatchesControlVisible));
        OnPropertyChanged(nameof(MonitorNewMatchesToolTip));
    }

    private static ScopeOwnedSearchState CloneScopeState(ScopeOwnedSearchState state)
    {
        return new ScopeOwnedSearchState
        {
            Query = state.Query,
            IsRegex = state.IsRegex,
            CaseSensitive = state.CaseSensitive,
            TargetMode = state.TargetMode,
            FromTimestamp = state.FromTimestamp,
            ToTimestamp = state.ToTimestamp,
            SearchDataMode = state.SearchDataMode,
            LargeSearchApproved = state.LargeSearchApproved,
            Results = state.Results
                .Select(result => new FileSearchResultState(
                    result.FilePath,
                    result.Hits.Select(CloneSearchHit).ToList(),
                    result.Error,
                    result.IsExpanded,
                    result.GenerationEvidence,
                    result.CorrelatedTabInstanceId,
                    result.CorrelatedSearchContentVersion,
                    result.CorrelatedEncoding))
                .ToList(),
            BaseStatusText = state.BaseStatusText,
            BaseStatusPresentation = state.BaseStatusPresentation,
            ExecutionState = CloneExecutionState(state.ExecutionState),
            OutputTargetMode = state.OutputTargetMode,
            OutputSearchDataMode = state.OutputSearchDataMode,
            MonitorableResultSet = CloneMonitorableResultSet(state.MonitorableResultSet),
            VisibleOutputFreshness = state.VisibleOutputFreshness
        };
    }

    private static MonitorableResultSetState? CloneMonitorableResultSet(MonitorableResultSetState? state)
    {
        if (state == null)
            return null;

        return new MonitorableResultSetState
        {
            TargetMode = state.TargetMode,
            SearchDataMode = state.SearchDataMode,
            Query = state.Query,
            IsRegex = state.IsRegex,
            CaseSensitive = state.CaseSensitive,
            FromTimestamp = state.FromTimestamp,
            ToTimestamp = state.ToTimestamp,
            ExecutionState = CloneExecutionState(state.ExecutionState),
            Files = state.Files.Select(file => file with { }).ToList()
        };
    }

    private FileSearchResultViewModel CreateFileResultViewModel(SearchResult result, bool isExpanded = false)
        => new(result, _mainVm, OnResultPresentationChanged, isExpanded);

    private static SearchResult CloneSearchResult(SearchResult result)
        => new()
        {
            FilePath = result.FilePath,
            Error = result.Error,
            HasParseableTimestamps = result.HasParseableTimestamps,
            HitLimitExceeded = result.HitLimitExceeded,
            Hits = result.Hits.Select(CloneSearchHit).ToList(),
            GenerationEvidence = result.GenerationEvidence,
            EvaluatedThroughLine = result.EvaluatedThroughLine,
            ByteSnapshot = result.ByteSnapshot,
            EvaluatedThroughByte = result.EvaluatedThroughByte,
            LastEvaluatedByteLine = result.LastEvaluatedByteLine
        };

    private static SearchHit CloneSearchHit(SearchHit hit)
        => new()
        {
            LineNumber = hit.LineNumber,
            LineText = hit.LineText,
            LineTextTruncated = hit.LineTextTruncated,
            FullLineLength = hit.FullLineLength,
            FullLineHashCode = hit.FullLineHashCode,
            SourceBounds = hit.SourceBounds,
            MatchStart = hit.MatchStart,
            MatchLength = hit.MatchLength,
            OriginalMatchStart = hit.OriginalMatchStart,
            OriginalMatchLength = hit.OriginalMatchLength,
            Matches = hit.Matches.Select(CloneSearchMatch).ToList()
        };

    private static SearchMatchSpan CloneSearchMatch(SearchMatchSpan match)
        => new()
        {
            MatchStart = match.MatchStart,
            MatchLength = match.MatchLength,
            OriginalMatchStart = match.OriginalMatchStart,
            OriginalMatchLength = match.OriginalMatchLength
        };

    private Task ApplyPreparedSnapshotResultsOnUiAsync(
        PreparedSnapshotResults preparedResults,
        SearchTailMonitoringSession session,
        CancellationToken ct)
        => RunSessionUiMutationAsync(session, ct, () => ApplyPreparedSnapshotResults(preparedResults));

    private void ApplyPreparedSnapshotResults(PreparedSnapshotResults preparedResults)
    {
        AssertUiThread();
        RestoreVisibleExecutionStateFromActiveSessionIfNeeded();
        DetachResultGenerationTrackers();

        _resultsByFilePath.Clear();
        _filesWithParseableTimestamps.Clear();
        foreach (var path in preparedResults.ParseableTimestampPaths)
            _filesWithParseableTimestamps.Add(path);

        TotalHits = 0;
        foreach (var resultVm in preparedResults.Results)
        {
            preparedResults.TargetsByPath.TryGetValue(resultVm.FilePath, out var target);
            CorrelateAndTrackResult(resultVm, target);
            _resultsByFilePath[resultVm.FilePath] = resultVm;
            TotalHits += resultVm.HitCount;
        }

        _hasCappedResults = preparedResults.HasCappedResults;
        ResultItems.ReplaceAll(preparedResults.Results);
        RefreshVisibleRows();
    }

    private void OnResultPresentationChanged()
    {
        AssertUiThread();
        if (_resultPresentationUpdateDepth != 0)
            return;

        RequestVisibleRowsRefresh();
    }

    private void RefreshVisibleRows()
    {
        AssertUiThread();
        VisibleRows.Refresh(Results);
    }

    private static SearchExecutionState? CloneExecutionState(SearchExecutionState? executionState)
    {
        return executionState switch
        {
            CurrentTabExecutionState currentTab => new CurrentTabExecutionState(
                currentTab.TabInstanceId,
                currentTab.FilePath),
            AllOpenTabsExecutionState allOpenTabs => new AllOpenTabsExecutionState(
                allOpenTabs.OrderedFilePaths.ToList()),
            _ => null
        };
    }

    private void SharedOptions_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SearchFilterSharedOptions.TargetMode))
        {
            RefreshLoadFreezeState();
            CancelActiveSearchIfOutputContextChanged();
            OnPropertyChanged(nameof(TargetMode));
            OnPropertyChanged(nameof(IsCurrentTabTarget));
            OnPropertyChanged(nameof(IsAllOpenTabsTarget));
            RefreshFilterApplicabilityState();
            ApplyVisibleOutputInvalidationIfNeeded();
            RefreshVisibleStatusText();
            return;
        }

        if (e.PropertyName == nameof(SearchFilterSharedOptions.DataMode))
        {
            RefreshLoadFreezeState();
            CancelActiveSearchIfOutputContextChanged();
            OnPropertyChanged(nameof(SearchDataMode));
            OnPropertyChanged(nameof(IsDiskSnapshotMode));
            OnPropertyChanged(nameof(IsTailMode));
            RefreshFilterApplicabilityState();
            ApplyVisibleOutputInvalidationIfNeeded();
            RefreshVisibleStatusText();
        }
    }

    private bool HasApplicableFilter()
    {
        if (TargetMode == SearchFilterTargetMode.AllOpenTabs)
            return _mainVm.GetApplicableAllOpenTabsFilterSnapshots(SearchDataMode).Count > 0;

        return _mainVm.GetApplicableCurrentTabFilterSnapshot(SearchDataMode) != null;
    }

    private void CancelActiveSearchIfOutputContextChanged()
    {
        if (!IsSearching || _activeSessionContext is not { } context)
            return;

        var invalidationReason = GetVisibleOutputInvalidationReason(context.TargetMode, context.SearchDataMode, context.ExecutionState);
        if (invalidationReason == SearchOutputInvalidationReason.None)
            return;

        if (Results.Count > 0)
        {
            ApplyInvalidationReason(invalidationReason);
        }
        else
        {
            _baseStatusText = string.Empty;
            _baseStatusPresentation = SearchStatusPresentation.None;
            _visibleOutputExecutionState = null;
            _visibleOutputTargetMode = null;
            _visibleOutputSearchDataMode = null;
            _visibleOutputFreshness = SearchOutputFreshness.None;
        }

        var optionsCancelledSnapshot = context.SearchDataMode == SearchDataMode.DiskSnapshot &&
            invalidationReason is SearchOutputInvalidationReason.TargetChanged or SearchOutputInvalidationReason.SourceChanged;
        CancelActiveSearchSession(updateUi: optionsCancelledSnapshot);
        IsSearching = false;
    }

    private void ApplyVisibleOutputInvalidationIfNeeded()
    {
        if (IsSearching || _visibleOutputExecutionState == null)
            return;

        var invalidationReason = GetVisibleOutputInvalidationReason();
        if (invalidationReason == SearchOutputInvalidationReason.None)
        {
            if (_visibleOutputFreshness == SearchOutputFreshness.Stale)
                _visibleOutputFreshness = SearchOutputFreshness.None;
            _invalidationStatusText = string.Empty;
            return;
        }

        if (IsMonitoringNewMatches)
            CancelActiveSearchSession(updateUi: false);

        ApplyInvalidationReason(invalidationReason);
    }

    private SearchOutputInvalidationReason GetVisibleOutputInvalidationReason()
    {
        if (_visibleOutputSearchDataMode == SearchDataMode.DiskSnapshot &&
            _monitorableResultSet != null)
        {
            return GetMonitorableResultSetInvalidationReason(_monitorableResultSet);
        }

        return GetVisibleOutputInvalidationReason(
            _visibleOutputTargetMode,
            _visibleOutputSearchDataMode,
            _visibleOutputExecutionState);
    }

    private SearchOutputInvalidationReason GetMonitorableResultSetInvalidationReason(MonitorableResultSetState resultSet)
    {
        return resultSet.ExecutionState switch
        {
            CurrentTabExecutionState currentTabExecutionState when !MatchesCurrentTabExecution(currentTabExecutionState)
                => SearchOutputInvalidationReason.SelectedTabChanged,
            AllOpenTabsExecutionState allOpenTabsExecutionState when !MatchesMonitorableAllOpenTabsExecution(allOpenTabsExecutionState)
                => SearchOutputInvalidationReason.ScopeChanged,
            _ => SearchOutputInvalidationReason.None
        };
    }

    private SearchOutputInvalidationReason GetVisibleOutputInvalidationReason(
        SearchFilterTargetMode? targetMode,
        SearchDataMode? searchDataMode,
        SearchExecutionState? executionState)
    {
        if (executionState == null || targetMode == null || searchDataMode == null)
            return SearchOutputInvalidationReason.None;

        if (targetMode != TargetMode)
            return SearchOutputInvalidationReason.TargetChanged;

        if (searchDataMode != SearchDataMode)
            return SearchOutputInvalidationReason.SourceChanged;

        if (executionState is CurrentTabExecutionState currentTabExecutionState &&
            !MatchesCurrentTabExecution(currentTabExecutionState))
        {
            return SearchOutputInvalidationReason.SelectedTabChanged;
        }

        if (executionState is AllOpenTabsExecutionState allOpenTabsExecutionState &&
            !MatchesAllOpenTabsExecution(allOpenTabsExecutionState))
        {
            return SearchOutputInvalidationReason.ScopeChanged;
        }

        return SearchOutputInvalidationReason.None;
    }

    private void ApplyInvalidationReason(SearchOutputInvalidationReason invalidationReason)
    {
        switch (invalidationReason)
        {
            case SearchOutputInvalidationReason.None:
                _visibleOutputFreshness = SearchOutputFreshness.None;
                _invalidationStatusText = string.Empty;
                return;

            case SearchOutputInvalidationReason.SelectedTabChanged:
                ClearVisibleResults();
                _baseStatusText = string.Empty;
                _baseStatusPresentation = SearchStatusPresentation.None;
                _visibleOutputExecutionState = null;
                _visibleOutputTargetMode = null;
                _visibleOutputSearchDataMode = null;
                _visibleOutputFreshness = SearchOutputFreshness.None;
                _invalidationStatusText = SelectedTabChangedStatusText;
                return;

            default:
                _visibleOutputFreshness = SearchOutputFreshness.Stale;
                _invalidationStatusText = string.Empty;
                return;
        }
    }

    private void BeginResultPresentationUpdate()
    {
        AssertUiThread();
        _resultPresentationUpdateDepth++;
    }

    private void EndResultPresentationUpdate(bool refreshRows)
    {
        AssertUiThread();
        if (_resultPresentationUpdateDepth > 0)
            _resultPresentationUpdateDepth--;

        _pendingVisibleRowsRefresh |= refreshRows;
        if (_resultPresentationUpdateDepth != 0)
            return;

        if (_pendingVisibleRowsRefresh)
        {
            _pendingVisibleRowsRefresh = false;
            RefreshVisibleRows();
        }
    }

    private void RequestVisibleRowsRefresh()
    {
        AssertUiThread();
        if (_resultPresentationUpdateDepth != 0)
        {
            _pendingVisibleRowsRefresh = true;
            return;
        }

        RefreshVisibleRows();
    }

    private async Task RunSessionUiMutationAsync(
        SearchTailMonitoringSession session,
        CancellationToken ct,
        Action mutation,
        bool afterRender = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(mutation);

        if (!IsCurrentSession(session) || ct.IsCancellationRequested)
            return;

        if (_uiDispatcher.CheckAccess())
        {
            if (!IsCurrentSession(session) || ct.IsCancellationRequested)
                return;

            mutation();
            return;
        }

        void Publish()
        {
            if (!IsCurrentSession(session) || ct.IsCancellationRequested)
                return;

            mutation();
        }

        await (afterRender ? _uiDispatcher.InvokeAfterRenderAsync(Publish) : _uiDispatcher.InvokeAsync(Publish)).ConfigureAwait(false);
    }

    [Conditional("DEBUG")]
    private void AssertUiThread()
    {
        if (!_uiDispatcher.CheckAccess())
            throw new InvalidOperationException("Search result state must only be mutated on the UI thread.");
    }

    private sealed class SearchTarget
    {
        public string FilePath { get; init; } = string.Empty;
        public FileEncoding Encoding { get; set; }
        public FileEncoding CorrelatedEncoding { get; init; }
        public string? CorrelatedTabInstanceId { get; init; }
        public LogTabViewModel? Tab { get; init; }
        public long SearchBoundaryLine { get; init; }
        public ByteSearchCursor? ByteCursor { get; init; }
        public int SearchContentVersion { get; set; }
        public FileScanGenerationEvidence GenerationEvidence { get; init; } = FileScanGenerationEvidence.Unknown;
    }

    private sealed record PreparedSnapshotResults(
        IReadOnlyList<FileSearchResultViewModel> Results,
        IReadOnlyList<string> ParseableTimestampPaths,
        bool HasCappedResults,
        IReadOnlyDictionary<string, SearchTarget> TargetsByPath);

    private sealed class ResultGenerationTracker
    {
        public ResultGenerationTracker(FileSearchResultViewModel result, LogTabViewModel tab)
        {
            Result = result;
            TabReference = new WeakReference<LogTabViewModel>(tab);
        }

        public FileSearchResultViewModel Result { get; }

        private WeakReference<LogTabViewModel> TabReference { get; }

        public PropertyChangedEventHandler? PropertyChangedHandler { get; set; }

        public bool TryGetTab(out LogTabViewModel tab)
            => TabReference.TryGetTarget(out tab!);
    }

    private sealed class TailMonitoringSink(
        SearchPanelViewModel panel,
        SearchTailMonitoringSession session,
        SearchSessionContext context) : ISearchTailMonitoringSink
    {
        private TaskCompletionSource? _pendingDecision;

        public bool IsCurrent => panel.IsCurrentSession(session);
        public Task PendingDecision => _pendingDecision?.Task ?? Task.CompletedTask;
        public LogFilterSession.FilterSnapshot? GetFilterSnapshot(string path)
            => panel.GetApplicableFilterSnapshot(path, context);
        public SearchRequest CreateRequest(string path, long startLine, long endLine)
            => panel.CreateSearchRequest(context, [path], context.SearchDataMode,
                panel.GetApplicableFilterSnapshotMap(path, context), startLine, endLine);
        public void ApplyResult(SearchResult result, SearchTailResultTarget tracker)
        {
            panel.MergeResult(result, tracker);
            if (string.IsNullOrWhiteSpace(result.Error) &&
                panel._monitorableResultSet?.Files.FirstOrDefault(file =>
                    string.Equals(file.FilePath, tracker.FilePath, StringComparison.OrdinalIgnoreCase)) is { } monitoredFile)
            {
                if (tracker.ByteCursor is { } bytes)
                    monitoredFile.ByteCursor = bytes;
                else if (result.EvaluatedThroughLine.HasValue)
                {
                    monitoredFile.SearchBoundaryLine = result.FirstOmittedMatchingLine is { } omittedLine
                        ? Math.Min(tracker.SearchBoundaryLine, omittedLine - 1)
                        : tracker.SearchBoundaryLine;
                }
            }

            if (_pendingDecision != null || panel._largeSearchApproved ||
                panel.TotalHits <= SearchResultCheckpoint.Threshold)
                return;

            _pendingDecision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                panel.CheckSearchSize(session, panel.TotalHits);
            }
            finally
            {
                _pendingDecision.TrySetResult();
                _pendingDecision = null;
            }
        }

        public void ClearResult(string path) => panel.ClearResultForFile(path);
        public void MonitoringStopped(string statusText, int remainingFiles)
        {
            panel._activeMonitoringFileCount = remainingFiles;
            if (remainingFiles == 0) panel._activeMonitoringExecutionState = null;
            panel.RaiseMonitoringStateChanged();
            panel.SetBaseStatusText(statusText, SearchStatusPresentation.HeaderOnly);
        }
        public void Settled() => panel.SetBaseStatusText(panel.BuildTailStatus(context.SearchDataMode), SearchStatusPresentation.HeaderOnly);
        public void Failed(Exception error)
        {
            panel.CancelActiveSearchSession(updateUi: false);
            panel.IsSearching = false;
            panel.SetBaseStatusText($"Search error: {error.Message}", SearchStatusPresentation.Both);
        }
    }

    private sealed class SearchSessionContext
    {
        public required int? MaxHitsPerFile { get; init; }
        public SearchFilterTargetMode TargetMode { get; init; }
        public SearchDataMode SearchDataMode { get; init; }
        public string Query { get; init; } = string.Empty;
        public bool IsRegex { get; init; }
        public bool CaseSensitive { get; init; }
        public string? FromTimestamp { get; init; }
        public string? ToTimestamp { get; init; }
        public WorkspaceScopeSnapshot ScopeSnapshot { get; init; } = null!;
        public LogTabViewModel? SelectedTab { get; init; }
        public SearchExecutionState? ExecutionState { get; init; }
        public IReadOnlyList<string> ResultFileOrderSnapshot { get; init; } = Array.Empty<string>();
    }

    private enum SearchOutputFreshness
    {
        None,
        ScopeExitCancelled,
        Stale
    }

    private enum SearchOutputInvalidationReason
    {
        None,
        SelectedTabChanged,
        ScopeChanged,
        TargetChanged,
        SourceChanged
    }

    private abstract record SearchExecutionState;

    private sealed record CurrentTabExecutionState(string TabInstanceId, string FilePath) : SearchExecutionState;

    private sealed record AllOpenTabsExecutionState(IReadOnlyList<string> OrderedFilePaths) : SearchExecutionState;

    private sealed record MonitorableResultFileState(
        string FilePath,
        string? TabInstanceId,
        long SearchBoundaryLine,
        int SearchContentVersion,
        FileEncoding Encoding,
        FileScanGenerationEvidence GenerationEvidence)
    {
        public long SearchBoundaryLine { get; set; } = SearchBoundaryLine;
        public ByteSearchCursor? ByteCursor { get; set; }
    }

    private sealed class MonitorableResultSetState
    {
        public SearchFilterTargetMode TargetMode { get; init; }
        public SearchDataMode SearchDataMode { get; init; }
        public string Query { get; init; } = string.Empty;
        public bool IsRegex { get; init; }
        public bool CaseSensitive { get; init; }
        public string? FromTimestamp { get; init; }
        public string? ToTimestamp { get; init; }
        public SearchExecutionState? ExecutionState { get; init; }
        public IReadOnlyList<MonitorableResultFileState> Files { get; init; } = Array.Empty<MonitorableResultFileState>();
    }

    private sealed class ScopeOwnedSearchState
    {
        public string Query { get; init; } = string.Empty;
        public bool IsRegex { get; init; }
        public bool CaseSensitive { get; init; }
        public SearchFilterTargetMode TargetMode { get; init; } = SearchFilterTargetMode.CurrentTab;
        public string FromTimestamp { get; init; } = string.Empty;
        public string ToTimestamp { get; init; } = string.Empty;
        public SearchDataMode SearchDataMode { get; init; } = SearchDataMode.DiskSnapshot;
        public bool LargeSearchApproved { get; init; }
        public IReadOnlyList<FileSearchResultState> Results { get; init; } = Array.Empty<FileSearchResultState>();
        public string BaseStatusText { get; init; } = string.Empty;
        public SearchStatusPresentation BaseStatusPresentation { get; init; }
        public SearchExecutionState? ExecutionState { get; init; }
        public SearchFilterTargetMode? OutputTargetMode { get; init; }
        public SearchDataMode? OutputSearchDataMode { get; init; }
        public MonitorableResultSetState? MonitorableResultSet { get; init; }
        public SearchOutputFreshness VisibleOutputFreshness { get; set; }
    }

    private enum SearchStatusPresentation
    {
        None,
        InlineOnly,
        HeaderOnly,
        Both,
        Cancelled
    }
}
