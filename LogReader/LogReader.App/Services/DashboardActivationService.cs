namespace LogReader.App.Services;

using LogReader.App.ViewModels;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;

internal sealed partial class DashboardActivationService
{
    private readonly IDashboardWorkspaceHost _host;
    private readonly ILogFileRepository _fileRepo;
    private readonly ILogGroupRepository _groupRepo;
    private readonly Func<IReadOnlyDictionary<string, string>, Task<Dictionary<string, DashboardFileProbeResult>>> _buildFileProbeMapAsync;
    private readonly DashboardModifierService _modifierService = new();
    private readonly DashboardOpenCoordinator _openCoordinator;
    private readonly object _refreshGenerationGate = new();
    private readonly Dictionary<string, long> _latestTargetedRefreshGenerationByFileId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _displayNamesById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _dailyFilenameEditGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _displayNameEditGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _adHocDisplayNameIdsByPath = new(StringComparer.OrdinalIgnoreCase);
    private long _displayNameGeneration;
    private long _nextRefreshGeneration;
    private long _latestFullRefreshGeneration;

    public DashboardActivationService(
        IDashboardWorkspaceHost host,
        ILogFileRepository fileRepo,
        ILogGroupRepository groupRepo)
        : this(host, fileRepo, groupRepo, BuildFileProbeMapAsync)
    {
    }

    internal DashboardActivationService(
        IDashboardWorkspaceHost host,
        ILogFileRepository fileRepo,
        ILogGroupRepository groupRepo,
        Func<IReadOnlyDictionary<string, string>, Task<Dictionary<string, bool>>> buildFileExistenceMapAsync)
        : this(host, fileRepo, groupRepo, AdaptFileExistenceMapAsync(buildFileExistenceMapAsync))
    {
    }

    internal DashboardActivationService(
        IDashboardWorkspaceHost host,
        ILogFileRepository fileRepo,
        ILogGroupRepository groupRepo,
        Func<IReadOnlyDictionary<string, string>, Task<Dictionary<string, DashboardFileProbeResult>>> buildFileProbeMapAsync,
        Func<string, CancellationToken, Task<DashboardFileProbeResult>>? probeFileAsync = null)
    {
        _host = host;
        _fileRepo = fileRepo;
        _groupRepo = groupRepo;
        _buildFileProbeMapAsync = buildFileProbeMapAsync;
        ProbeFileAsync = probeFileAsync ?? DashboardFileProbe.ProbeOffUiAsync;
        _openCoordinator = new DashboardOpenCoordinator(host, ResolveOpenTargetsAsync, ProbeFileAsync);
        _membershipRefreshScheduler = new TabMemberRefreshScheduler(RunMembershipRefreshAsync);
    }

    internal Func<string, CancellationToken, Task<DashboardFileProbeResult>> ProbeFileAsync { get; }

    internal Func<DateOnly> ReadLocalDate { get; set; } = () => DateOnly.FromDateTime(DateTime.Today);

    internal void InvalidateDailyFilenameRows(string fileId)
    {
        lock (_refreshGenerationGate)
        {
            var generation = ++_nextRefreshGeneration;
            _dailyFilenameEditGenerations[fileId] = generation;
            _latestTargetedRefreshGenerationByFileId[fileId] = generation;
        }
    }

    internal object? GetDashboardDateRevision(string id) => _modifierService.GetDashboardRevision(id);

    internal GroupFileMemberViewModel? FindFollowedMember(string dashboardId, string path)
        => _host.Groups.FirstOrDefault(group => group.Id == dashboardId)?.MemberFiles.FirstOrDefault(member =>
            member.FollowsDailyFilename && !member.HasPathResolutionError &&
            string.Equals(member.FilePath, path, StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyDictionary<string, DailyFilename> GetDailyFilenames(
        IReadOnlyDictionary<string, LogFileEntry> entries)
        => entries.Values.Where(entry => entry.DailyFilename != null)
            .ToDictionary(entry => entry.Id, entry => entry.DailyFilename!, StringComparer.Ordinal);

    public bool HasActiveModifiers => _modifierService.HasActiveModifiers;

    public bool HasDashboardModifier(string dashboardId)
        => _modifierService.HasDashboardModifier(dashboardId);

    public bool HasAdHocModifier()
        => _modifierService.HasAdHocModifier();

    public string? GetDashboardModifierLabel(string dashboardId)
        => _modifierService.GetDashboardModifierLabel(dashboardId);

    public string? GetAdHocModifierLabel()
        => _modifierService.GetAdHocModifierLabel();

    public bool TryGetDashboardEffectivePaths(string dashboardId, out IReadOnlySet<string> effectivePaths)
    {
        if (_modifierService.TryGetDashboardEffectivePaths(dashboardId, out effectivePaths))
            return true;

        var members = _host.Groups.FirstOrDefault(group => group.Id == dashboardId)?.MemberFiles;
        if (members?.Any(member => member.FollowsDailyFilename) != true)
            return false;

        effectivePaths = members.Where(member => !member.HasPathResolutionError)
            .Select(member => member.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return true;
    }

    public bool TryGetAdHocEffectivePaths(out IReadOnlySet<string> effectivePaths)
        => _modifierService.TryGetAdHocEffectivePaths(out effectivePaths);

    public bool IsManagedByActiveModifier(string filePath)
        => _modifierService.IsManagedByActiveModifier(filePath);

    public string? FindDashboardForModifierPath(string filePath)
        => _modifierService.FindDashboardForModifierPath(filePath) ??
            _host.Groups.FirstOrDefault(group => group.MemberFiles.Any(member =>
                member.FollowsDailyFilename && !member.HasPathResolutionError &&
                string.Equals(member.FilePath, filePath, StringComparison.OrdinalIgnoreCase)))?.Id;

    public bool IsAdHocModifierPath(string filePath)
        => _modifierService.IsAdHocModifierPath(filePath);

    public IReadOnlyList<string> GetAdHocBasePathsSnapshot()
        => _modifierService.GetAdHocBasePathsSnapshot();

    public async Task SetDashboardModifierAsync(LogGroupViewModel group, int daysBack, IReadOnlyList<ReplacementPattern> patterns)
    {
        SetDashboardModifier(group, daysBack, patterns);
        await RefreshDashboardModifierRowsAsync(group.Id);
    }

    public async Task ClearDashboardModifierAsync(LogGroupViewModel group)
    {
        if (ClearDashboardModifier(group))
            await RefreshDashboardModifierRowsAsync(group.Id);
    }

    public void SetDashboardModifier(LogGroupViewModel group, int daysBack, IReadOnlyList<ReplacementPattern> patterns)
        => _modifierService.SetDashboardModifier(group.Id, daysBack, patterns);

    public bool ClearDashboardModifier(LogGroupViewModel group)
        => _modifierService.ClearDashboardModifier(group.Id);

    public async Task SetAdHocModifierAsync(int daysBack, IReadOnlyList<ReplacementPattern> patterns)
    {
        var basePaths = _modifierService.GetAdHocBasePathsSnapshot();
        if (basePaths.Count == 0)
            basePaths = ResolveCurrentAdHocBasePaths();

        _modifierService.SetAdHocModifier(daysBack, patterns, basePaths);
        await ResolveAdHocModifierAsync();
    }

    public Task ClearAdHocModifierAsync()
    {
        if (_modifierService.ClearAdHocModifier())
        {
            _adHocDisplayNameIdsByPath.Clear();
            ApplyDisplayNames();
        }
        return Task.CompletedTask;
    }

    public void CancelDashboardLoad()
    {
        _openCoordinator.CancelDashboardLoad();
    }

    public void CancelDashboardLoad(string dashboardId) => _openCoordinator.CancelDashboardLoad(dashboardId);

    public Task CancelDashboardLoadAndWaitAsync(string dashboardId) => _openCoordinator.CancelDashboardLoadAndWaitAsync(dashboardId);

    public Task<long> RunDashboardTransitionAsync(string dashboardId, Func<Task> transitionAsync)
        => _openCoordinator.RunDashboardTransitionAsync(dashboardId, transitionAsync);

    public Task RunDashboardRolloverAsync(LogGroupViewModel group, Func<Task> transitionAsync, Func<bool> isCurrent)
    {
        var currentPaths = group.MemberFiles.Where(member => !member.HasPathResolutionError)
            .Select(member => NormalizeStatusPath(member.FilePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _openCoordinator.RunDashboardTransitionAsync(group.Id, transitionAsync,
            path => !currentPaths.Contains(NormalizeStatusPath(path)), isCurrent);
    }

    public void RefreshSettledLoadProgress(LogGroupViewModel group)
        => _openCoordinator.RefreshSettledLoadProgress(group);

    public bool IsOpeningDashboardMember(string dashboardId, string path)
        => _openCoordinator.TryGetMemberOpenTask(dashboardId, path, out _);

    public bool IsCurrentDashboardTransition(string dashboardId, long revision)
        => _openCoordinator.IsCurrentDashboardTransition(dashboardId, revision);

    public long GetDashboardTransitionRevision(string dashboardId)
        => _openCoordinator.GetDashboardTransitionRevision(dashboardId);

    public bool HasPendingExclusiveDashboardTransition(string dashboardId)
        => _openCoordinator.HasPendingExclusiveDashboardTransition(dashboardId);

    public Task CancelAndDrainInteractiveLoadsAsync() => _openCoordinator.CancelAndDrainInteractiveLoadsAsync();

    public bool TryGetInteractiveDashboardLoadTask(string dashboardId, out Task task)
        => _openCoordinator.TryGetInteractiveDashboardLoadTask(dashboardId, out task);

    public Task OpenDashboardMemberAsync(string dashboardId, string filePath, Func<CancellationToken, Func<bool>, Task> openAsync)
        => _openCoordinator.OpenDashboardMemberAsync(dashboardId, filePath, openAsync);

    public Task? TryReopenClosedMember(string dashboardId, string filePath)
        => _openCoordinator.TryReopenClosedMember(dashboardId, filePath);

    public Task<bool> WaitForMemberOpenPermissionAsync(string dashboardId, string filePath, CancellationToken ct)
        => _openCoordinator.WaitForMemberOpenPermissionAsync(dashboardId, filePath, ct);

    public void CancelClosedTabOpen(string dashboardId, string filePath)
        => _openCoordinator.CancelClosedTabOpen(dashboardId, filePath);

    public void LeaveActiveDashboardScope()
    {
        _openCoordinator.LeaveActiveDashboardScope();
    }

    public void PruneModifierState()
    {
        _modifierService.PruneModifierState(_host.Groups);
    }

    public Task OpenGroupFilesAsync(LogGroupViewModel group, string? requestedFileId = null)
        => _openCoordinator.OpenGroupFilesAsync(group, requestedFileId);

    public void PrioritizeDashboardMember(LogGroupViewModel group, string fileId)
        => _openCoordinator.PrioritizeDashboardMember(group.Id, fileId);

    public async Task<IReadOnlyList<string>> GetGroupFilePathsAsync(string groupId)
    {
        var allGroups = await _groupRepo.GetAllAsync();
        var resolvedIds = ResolveFileIdsFromModels(allGroups, groupId);
        var entriesById = await _fileRepo.GetByIdsAsync(resolvedIds);
        return resolvedIds
            .Where(entriesById.ContainsKey)
            .Select(fileId => entriesById[fileId].FilePath)
            .ToList()
            .AsReadOnly();
    }

    public Task RefreshAllMemberFilesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var refreshGeneration = RegisterFullRefreshRequest();
        return RefreshAllMemberFilesCoreAsync(refreshGeneration, cancellationToken);
    }

    private async Task RefreshAllMemberFilesCoreAsync(
        long refreshGeneration,
        CancellationToken cancellationToken)
    {
        var membershipSnapshots = _host.Groups.ToDictionary(group => group, group => group.Model.FileIds.ToArray());
        var modifierRevisions = _host.Groups.ToDictionary(group => group, group => _modifierService.GetDashboardRevision(group.Id));
        var capturedModifiers = _modifierService.CaptureRefresh(_host.Groups, includeAdHoc: true, ReadLocalDate());
        var adHocRevision = _modifierService.GetAdHocRevision();
        var adHocBasePaths = _modifierService.GetAdHocBasePathsSnapshot().ToArray();
        long nameGeneration;
        lock (_refreshGenerationGate)
            nameGeneration = _displayNameGeneration;
        var trackedFileIds = membershipSnapshots.Where(pair => pair.Key.Kind == LogGroupKind.Dashboard)
            .SelectMany(pair => pair.Value).Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
        trackedFileIds.UnionWith(_host.Tabs.Select(tab => tab.FileId));
        var entriesById = await _fileRepo.GetByIdsAsync(trackedFileIds).WaitAsync(cancellationToken);
        var adHocEntries = adHocBasePaths.Length > 0
            ? await _fileRepo.GetByPathsAsync(adHocBasePaths).WaitAsync(cancellationToken)
            : new Dictionary<string, LogFileEntry>(StringComparer.OrdinalIgnoreCase);
        if (_membershipRefreshShuttingDown) return;
        cancellationToken.ThrowIfCancellationRequested();
        var fileIdToPath = entriesById.ToDictionary(
            entry => entry.Key,
            entry => entry.Value.FilePath,
            StringComparer.Ordinal);
        var fileStatusById = await BuildFileProbeMapWithCancellationAsync(fileIdToPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var selectedTab = _host.SelectedTab;
        var openTabsByFileId = _host.Tabs
            .Where(tab => !IsStaleDailyFilenameTab(tab, fileIdToPath))
            .GroupBy(tab => tab.FileId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var openTabsByPath = _host.Tabs
            .GroupBy(tab => tab.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var modifierSnapshot = await Task.Run(() => capturedModifiers.Resolve(fileIdToPath, GetDailyFilenames(entriesById)), cancellationToken).WaitAsync(cancellationToken);
        lock (_refreshGenerationGate)
        {
            if (_membershipRefreshShuttingDown || _latestFullRefreshGeneration != refreshGeneration)
                return;

            cancellationToken.ThrowIfCancellationRequested();
        }

        var basePathStatuses = new Dictionary<string, DashboardFileProbeResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, path) in fileIdToPath)
            basePathStatuses[NormalizeStatusPath(path)] = fileStatusById[id];
        var modifiedPathExistence = await BuildPathExistenceMapAsync(
            modifierSnapshot.ModifiedPaths.Where(path => !basePathStatuses.ContainsKey(NormalizeStatusPath(path))),
            cancellationToken);
        foreach (var path in modifierSnapshot.ModifiedPaths)
            if (basePathStatuses.TryGetValue(NormalizeStatusPath(path), out var status))
                modifiedPathExistence[path] = status;
        cancellationToken.ThrowIfCancellationRequested();

        lock (_refreshGenerationGate)
        {
            if (_membershipRefreshShuttingDown || _latestFullRefreshGeneration != refreshGeneration)
                return;

            cancellationToken.ThrowIfCancellationRequested();
            var preservedFileIds = _latestTargetedRefreshGenerationByFileId
                .Where(entry => entry.Value > refreshGeneration)
                .Select(entry => entry.Key)
                .ToHashSet(StringComparer.Ordinal);

            var eligibleModifierIds = membershipSnapshots
                .Where(pair => !_membershipRefreshShuttingDown && _host.Groups.Contains(pair.Key) &&
                    pair.Key.Kind == LogGroupKind.Dashboard && pair.Key.Model.FileIds.SequenceEqual(pair.Value) &&
                    ReferenceEquals(_modifierService.GetDashboardRevision(pair.Key.Id), modifierRevisions[pair.Key]) &&
                    !pair.Value.Any(preservedFileIds.Contains))
                .Select(pair => pair.Key.Id).ToHashSet(StringComparer.Ordinal);
            capturedModifiers.Apply(modifierSnapshot with
            {
                DashboardMembers = modifierSnapshot.DashboardMembers.Where(pair => eligibleModifierIds.Contains(pair.Key))
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
            });

            foreach (var group in _host.Groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_membershipRefreshShuttingDown || !membershipSnapshots.TryGetValue(group, out var membership) ||
                    !group.Model.FileIds.SequenceEqual(membership) ||
                    !ReferenceEquals(_modifierService.GetDashboardRevision(group.Id), modifierRevisions[group]))
                    continue;

                if (group.Kind == LogGroupKind.Dashboard &&
                    modifierSnapshot.DashboardMembers.TryGetValue(group.Id, out var resolvedMembers))
                {
                    var currentMembers = group.MemberFiles.ToDictionary(member => member.FileId, StringComparer.Ordinal);
                    var refreshedMembers = DashboardModifierService.BuildModifierMemberViewModels(
                        resolvedMembers.Where(member => !preservedFileIds.Contains(member.BaseKey)).ToArray(),
                        entriesById,
                        openTabsByPath,
                        modifiedPathExistence,
                        GetSelectedFilePathForGroup(group, selectedTab),
                        _host.ShowFullPathsInDashboard).ToDictionary(member => member.FileId, StringComparer.Ordinal);
                    var nextMembers = new List<GroupFileMemberViewModel>();
                    foreach (var member in resolvedMembers)
                    {
                        var source = preservedFileIds.Contains(member.BaseKey) ? currentMembers : refreshedMembers;
                        if (source.TryGetValue(member.BaseKey, out var row))
                            nextMembers.Add(row);
                    }
                    group.ReconcileMemberFiles(nextMembers);
                    continue;
                }

                group.RefreshMemberFilesPreserving(
                    openTabsByFileId,
                    fileIdToPath,
                    fileStatusById,
                    GetSelectedFileIdForGroup(group, selectedTab),
                    _host.ShowFullPathsInDashboard,
                    preservedFileIds);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var applyAdHocNames = ReferenceEquals(adHocRevision, _modifierService.GetAdHocRevision());
            IEnumerable<LogFileEntry> nameEntries = entriesById.Values;
            if (applyAdHocNames)
                nameEntries = nameEntries.Concat(adHocEntries.Values);
            foreach (var entry in nameEntries)
            {
                if (!_displayNameEditGenerations.TryGetValue(entry.Id, out var editedAt) || editedAt <= nameGeneration)
                    _displayNamesById[entry.Id] = entry.DisplayName;
            }
            if (applyAdHocNames)
            {
                _adHocDisplayNameIdsByPath.Clear();
                foreach (var member in modifierSnapshot.AdHocMembers)
                {
                    if (adHocEntries.TryGetValue(member.BaseKey, out var entry))
                        _adHocDisplayNameIdsByPath[member.EffectivePath] = entry.Id;
                }
            }
            ApplyDisplayNames();
            _modifierService.SyncModifierLabels(_host.Groups);
        }
    }

    private bool UsesResolvedMemberPaths => HasActiveModifiers ||
        _host.Groups.Any(group => group.MemberFiles.Any(member => member.FollowsDailyFilename));

    internal void UpdateMemberFileSize(LogTabViewModel tab)
    {
        var usesResolvedPaths = UsesResolvedMemberPaths;
        var openTabs = _host.Tabs.Where(candidate => usesResolvedPaths
            ? string.Equals(candidate.FilePath, tab.FilePath, StringComparison.OrdinalIgnoreCase)
            : string.Equals(candidate.FileId, tab.FileId, StringComparison.Ordinal)).ToArray();
        if (usesResolvedPaths && !ReferenceEquals(openTabs.FirstOrDefault(), tab))
            return;

        var fileSizeText = GroupFileMemberViewModel.CreateFileSizeText(tab);
        foreach (var group in _host.Groups)
        {
            if (!usesResolvedPaths && !ReferenceEquals(ResolveOpenTabForGroup(openTabs, group.Id), tab))
                continue;

            foreach (var member in group.MemberFiles)
            {
                if ((usesResolvedPaths || string.Equals(member.FileId, tab.FileId, StringComparison.Ordinal)) &&
                    string.Equals(member.FilePath, tab.FilePath, StringComparison.OrdinalIgnoreCase))
                    member.FileSizeText = fileSizeText;
            }
        }
    }

    public Task RefreshMemberFilesForFileIdsAsync(
        IReadOnlyDictionary<string, string> changedFilePathsById,
        CancellationToken cancellationToken = default)
    {
        if (changedFilePathsById.Count == 0)
            return Task.CompletedTask;

        cancellationToken.ThrowIfCancellationRequested();

        if (UsesResolvedMemberPaths || HasEditedDailyFilenames(changedFilePathsById.Keys))
            return RefreshChangedModifierMembersAsync(changedFilePathsById, cancellationToken);

        var trackedFileIds = ResolveTrackedFileIdSnapshot();
        var changedFilePathSnapshot = changedFilePathsById
            .Where(entry => trackedFileIds.Contains(entry.Key))
            .ToDictionary(
                entry => entry.Key,
                entry => entry.Value,
                StringComparer.Ordinal);
        if (changedFilePathSnapshot.Count == 0)
            return Task.CompletedTask;

        var refreshGeneration = RegisterTargetedRefreshRequest(
            changedFilePathSnapshot.Keys,
            trackedFileIds);
        return RefreshMemberFilesForFileIdsCoreAsync(
            changedFilePathSnapshot,
            refreshGeneration,
            cancellationToken);
    }

    private async Task RefreshMemberFilesForFileIdsCoreAsync(
        IReadOnlyDictionary<string, string> changedFilePathsById,
        long refreshGeneration,
        CancellationToken cancellationToken)
    {
        var changedFileIds = changedFilePathsById.Keys.ToHashSet(StringComparer.Ordinal);
        var fileStatusById = await BuildFileProbeMapWithCancellationAsync(changedFilePathsById, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var openTabsByFileId = _host.Tabs
            .Where(tab => changedFileIds.Contains(tab.FileId))
            .GroupBy(tab => tab.FileId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var selectedTab = _host.SelectedTab;
        var affectedGroups = _host.Groups
            .Where(group => group.Kind == LogGroupKind.Dashboard &&
                            group.Model.FileIds.Any(changedFileIds.Contains))
            .ToList();

        lock (_refreshGenerationGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var eligibleFileIds = changedFileIds
                .Where(fileId =>
                    _latestTargetedRefreshGenerationByFileId.TryGetValue(fileId, out var latestGeneration) &&
                    latestGeneration == refreshGeneration &&
                    _latestFullRefreshGeneration <= refreshGeneration)
                .ToHashSet(StringComparer.Ordinal);
            if (eligibleFileIds.Count == 0)
                return;

            foreach (var group in affectedGroups)
            {
                foreach (var fileId in group.Model.FileIds.Where(eligibleFileIds.Contains))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var openTab = ResolveOpenTabForGroup(openTabsByFileId.GetValueOrDefault(fileId), group.Id);
                    changedFilePathsById.TryGetValue(fileId, out var storedFilePath);
                    if (!fileStatusById.TryGetValue(fileId, out var fileStatus))
                        fileStatus = DashboardFileProbeResult.Missing;

                    group.RefreshMemberFile(
                        fileId,
                        openTab,
                        storedFilePath,
                        fileStatus,
                        GetSelectedFileIdForGroup(group, selectedTab),
                        _host.ShowFullPathsInDashboard);
                }
            }
            ApplyDisplayNames();
        }
    }

    public void ApplyCommittedDisplayNames(IReadOnlyDictionary<string, string?> names)
    {
        lock (_refreshGenerationGate)
        {
            var generation = ++_displayNameGeneration;
            foreach (var (id, name) in names)
            {
                _displayNamesById[id] = name;
                _displayNameEditGenerations[id] = generation;
            }
            ApplyDisplayNames();
        }
        _host.NotifyScopeMetadataChanged();
    }

    private void ApplyDisplayNames()
    {
        foreach (var group in _host.Groups)
        {
            foreach (var member in group.MemberFiles)
            {
                if (_displayNamesById.TryGetValue(member.FileId, out var name))
                    member.CustomDisplayName = name;
            }
        }
        foreach (var tab in _host.Tabs)
        {
            var member = _host.Groups.FirstOrDefault(group => group.Id == tab.ScopeDashboardId)?
                .MemberFiles.FirstOrDefault(file => string.Equals(file.FilePath, tab.FilePath, StringComparison.OrdinalIgnoreCase));
            var id = member?.FileId ?? tab.FileId;
            if (tab.IsAdHocScope && _adHocDisplayNameIdsByPath.TryGetValue(tab.FilePath, out var baseId))
                id = baseId;
            if (_displayNamesById.TryGetValue(id, out var name))
                tab.CustomDisplayName = name;
        }
    }

    public void UpdateSelectedMemberFileHighlights()
    {
        foreach (var group in _host.Groups)
        {
            if (group.Kind == LogGroupKind.Dashboard && (HasDashboardModifier(group.Id) ||
                group.MemberFiles.Any(member => member.FollowsDailyFilename)))
                group.SetActiveDisplayedMemberFilePath(GetSelectedFilePathForGroup(group, _host.SelectedTab));
            else
                group.SetActiveDisplayedMemberFile(GetSelectedFileIdForGroup(group, _host.SelectedTab));
        }
    }

    private async Task<IReadOnlyList<DashboardOpenTarget>> ResolveOpenTargetsAsync(LogGroupViewModel group)
    {
        if (group.MemberFiles.Any(member => member.FollowsDailyFilename))
        {
            await PrepareMemberRowsAsync(new HashSet<string>(StringComparer.Ordinal) { group.Id },
                resolveModifiers: true, CancellationToken.None);
            return group.MemberFiles.Where(member => !member.HasPathResolutionError && !string.IsNullOrWhiteSpace(member.FilePath))
                .Select(member => new DashboardOpenTarget(member.FilePath)).ToList();
        }

        if (_modifierService.HasDashboardModifier(group.Id))
            return _modifierService.GetDashboardOpenTargets(group.Id).Select(path => new DashboardOpenTarget(path)).ToList();

        var fileIds = ResolveFileIdsInDisplayOrder(group);
        var entriesById = await _fileRepo.GetByIdsAsync(fileIds);
        var today = ReadLocalDate();
        return fileIds
            .Where(entriesById.ContainsKey)
            .Select(fileId => entriesById[fileId])
            .Select(entry => entry.DailyFilename is { } definition
                ? new DashboardOpenTarget(ResolveDailyOpenPath(entry, definition, today))
                : new DashboardOpenTarget(entry.FilePath, entry))
            .Where(target => !string.IsNullOrWhiteSpace(target.FilePath))
            .ToList();
    }

    private static string ResolveDailyOpenPath(LogFileEntry entry, DailyFilename definition, DateOnly date)
    {
        var member = DashboardModifierService.ResolveDailyMember(entry.Id, entry.FilePath, definition, date);
        return member.ErrorMessage == null ? member.EffectivePath : string.Empty;
    }

    private IReadOnlyList<string> ResolveCurrentAdHocBasePaths()
        => _host.Tabs
            .Where(tab => tab.IsAdHocScope)
            .Select(tab => tab.FilePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private async Task<Dictionary<string, DashboardFileProbeResult>> BuildPathExistenceMapAsync(
        IEnumerable<string> filePaths,
        CancellationToken cancellationToken)
    {
        var distinctPaths = filePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(path => path, path => path, StringComparer.OrdinalIgnoreCase);
        if (distinctPaths.Count == 0)
            return new Dictionary<string, DashboardFileProbeResult>(StringComparer.OrdinalIgnoreCase);

        var result = await BuildFileProbeMapWithCancellationAsync(distinctPaths, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return new Dictionary<string, DashboardFileProbeResult>(result, StringComparer.OrdinalIgnoreCase);
    }

    private async Task<Dictionary<string, DashboardFileProbeResult>> BuildFileProbeMapWithCancellationAsync(
        IReadOnlyDictionary<string, string> fileIdToPath,
        CancellationToken cancellationToken)
    {
        var result = await ProbeSharedPathsAsync(fileIdToPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private long RegisterFullRefreshRequest()
    {
        lock (_refreshGenerationGate)
        {
            var refreshGeneration = ++_nextRefreshGeneration;
            _latestFullRefreshGeneration = refreshGeneration;
            _latestTargetedRefreshGenerationByFileId.Clear();
            return refreshGeneration;
        }
    }

    private long RegisterTargetedRefreshRequest(
        IEnumerable<string> fileIds,
        IReadOnlySet<string> trackedFileIds)
    {
        lock (_refreshGenerationGate)
        {
            var refreshGeneration = ++_nextRefreshGeneration;
            foreach (var staleFileId in _latestTargetedRefreshGenerationByFileId.Keys
                         .Where(fileId => !trackedFileIds.Contains(fileId))
                         .ToArray())
            {
                _latestTargetedRefreshGenerationByFileId.Remove(staleFileId);
            }

            foreach (var fileId in fileIds)
                _latestTargetedRefreshGenerationByFileId[fileId] = refreshGeneration;

            return refreshGeneration;
        }
    }

    private bool HasEditedDailyFilenames(IEnumerable<string> fileIds)
    {
        lock (_refreshGenerationGate)
            return fileIds.Any(_dailyFilenameEditGenerations.ContainsKey);
    }

    private bool IsStaleDailyFilenameTab(LogTabViewModel tab, IReadOnlyDictionary<string, string> paths)
    {
        lock (_refreshGenerationGate)
            return _dailyFilenameEditGenerations.ContainsKey(tab.FileId) &&
                paths.TryGetValue(tab.FileId, out var savedPath) &&
                !string.Equals(savedPath, tab.FilePath, StringComparison.OrdinalIgnoreCase);
    }

    private HashSet<string> ResolveTrackedFileIdSnapshot()
        => _host.Groups
            .Where(group => group.Kind == LogGroupKind.Dashboard)
            .SelectMany(group => group.Model.FileIds)
            .Where(fileId => !string.IsNullOrWhiteSpace(fileId))
            .ToHashSet(StringComparer.Ordinal);

    private static IReadOnlyList<string> ResolveFileIdsInDisplayOrder(LogGroupViewModel group)
    {
        var orderedFileIds = new List<string>();
        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        var seenFileIds = new HashSet<string>(StringComparer.Ordinal);
        CollectFileIdsInDisplayOrder(group, seenGroups, seenFileIds, orderedFileIds);
        return orderedFileIds;
    }

    private static void CollectFileIdsInDisplayOrder(
        LogGroupViewModel group,
        HashSet<string> seenGroups,
        HashSet<string> seenFileIds,
        List<string> orderedFileIds)
    {
        if (!seenGroups.Add(group.Id))
            return;

        foreach (var fileId in group.Model.FileIds)
        {
            if (seenFileIds.Add(fileId))
                orderedFileIds.Add(fileId);
        }

        foreach (var child in group.Children.OrderBy(c => c.Model.SortOrder))
            CollectFileIdsInDisplayOrder(child, seenGroups, seenFileIds, orderedFileIds);
    }

    private static HashSet<string> ResolveFileIdsFromModels(
        List<LogGroup> allGroups,
        string groupId,
        HashSet<string>? visited = null)
    {
        visited ??= new HashSet<string>();
        if (!visited.Add(groupId))
            return new HashSet<string>();

        var result = new HashSet<string>();
        var group = allGroups.FirstOrDefault(g => g.Id == groupId);
        if (group == null)
            return result;

        result.UnionWith(group.FileIds);
        foreach (var child in allGroups.Where(g => g.ParentGroupId == groupId))
            result.UnionWith(ResolveFileIdsFromModels(allGroups, child.Id, visited));
        return result;
    }

    private static Func<IReadOnlyDictionary<string, string>, Task<Dictionary<string, DashboardFileProbeResult>>> AdaptFileExistenceMapAsync(
        Func<IReadOnlyDictionary<string, string>, Task<Dictionary<string, bool>>> buildFileExistenceMapAsync)
    {
        return async fileIdToPath =>
        {
            var existenceMap = await buildFileExistenceMapAsync(fileIdToPath);
            return existenceMap.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value ? DashboardFileProbeResult.Found : DashboardFileProbeResult.Missing,
                existenceMap.Comparer);
        };
    }

    private static Task<Dictionary<string, DashboardFileProbeResult>> BuildFileProbeMapAsync(IReadOnlyDictionary<string, string> fileIdToPath)
        => Task.Run(() => fileIdToPath.ToDictionary(
            kvp => kvp.Key,
            kvp => DashboardFileProbe.Probe(kvp.Value),
            StringComparer.Ordinal));

    private static string? GetSelectedFileIdForGroup(LogGroupViewModel group, LogTabViewModel? selectedTab)
    {
        return selectedTab != null && string.Equals(selectedTab.ScopeDashboardId, group.Id, StringComparison.Ordinal)
            ? selectedTab.FileId
            : null;
    }

    private static string? GetSelectedFilePathForGroup(LogGroupViewModel group, LogTabViewModel? selectedTab)
    {
        return selectedTab != null && string.Equals(selectedTab.ScopeDashboardId, group.Id, StringComparison.Ordinal)
            ? selectedTab.FilePath
            : null;
    }

    private static LogTabViewModel? ResolveOpenTabForGroup(
        IReadOnlyList<LogTabViewModel>? openTabs,
        string groupId)
        => openTabs?.FirstOrDefault(tab => string.Equals(tab.ScopeDashboardId, groupId, StringComparison.Ordinal))
            ?? openTabs?.FirstOrDefault(tab => tab.IsAdHocScope);
}
