namespace LogReader.App.Services;

using System.IO;
using LogReader.Core;
using LogReader.App.ViewModels;
using LogReader.Core.Models;

internal sealed partial class DashboardActivationService
{
    private readonly TabMemberRefreshScheduler _membershipRefreshScheduler;
    private readonly Dictionary<string, DashboardFileProbeResult> _statusByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<DashboardFileProbeResult>> _pendingProbes = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _membershipRefreshShuttingDown;
    private Task _lastMembershipRefresh = Task.CompletedTask;
    private readonly object _membershipPublicationGate = new();
    private readonly Dictionary<GroupFileMemberViewModel, long> _startupMemberRevisions = new();

    internal Func<TabMemberRefreshRequest, Task>? QueueMemberRefresh { get; set; }
    internal IUiDispatcher? MembershipDispatcher { get; set; }

    internal Task DrainMembershipRefreshAsync() => _lastMembershipRefresh;

    internal Task DrainMemberProbesAsync()
    {
        lock (_refreshGenerationGate)
            return Task.WhenAll(_pendingProbes.Values);
    }

    internal Task MembershipShutdownTask
        => Task.WhenAll(_membershipRefreshScheduler.ShutdownTask, DrainMembershipAfterCancellationAsync());

    private async Task DrainMembershipAfterCancellationAsync()
    {
        try { await _lastMembershipRefresh.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_membershipRefreshShuttingDown) { }
    }

    internal void ShutdownMembershipRefresh()
    {
        _membershipRefreshShuttingDown = true;
        _membershipRefreshScheduler.Shutdown();
    }

    internal Task PublishSavedMemberRowsAsync()
    {
        var ids = _host.Groups.Where(group => group.Kind == LogGroupKind.Dashboard)
            .Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        return ids.Count == 0 ? Task.CompletedTask : PrepareMemberRowsAsync(ids, resolveModifiers: false, CancellationToken.None);
    }

    internal void StartStartupMemberStatusChecks()
    {
        if (_membershipRefreshShuttingDown || _host.Groups.Count == 0)
            return;

        var ids = _host.Groups.Select(group => group.Id).ToHashSet(StringComparer.Ordinal);
        _lastMembershipRefresh = _membershipRefreshScheduler.Queue(
            new TabMemberRefreshRequest(false, new Dictionary<string, string>(), ids, CheckPublishedRowsOnly: true));
    }

    internal async Task ReconcileMembershipAsync(IEnumerable<string> dashboardIds, bool checkNewPaths = true)
    {
        if (_membershipRefreshShuttingDown)
            return;
        var ids = dashboardIds.ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0)
            return;
        await PrepareMemberRowsAsync(ids, resolveModifiers: false, CancellationToken.None);
        if (!checkNewPaths)
            return;
        var request = new TabMemberRefreshRequest(false, new Dictionary<string, string>(), ids);
        _lastMembershipRefresh = QueueMemberRefresh?.Invoke(request) ?? _membershipRefreshScheduler.Queue(request);
    }

    private Task RunMembershipRefreshAsync(TabMemberRefreshRequest request, CancellationToken ct)
        => request.CheckPublishedRowsOnly ? CheckStartupMemberStatusesAsync(request.DashboardIds!, ct)
            : RefreshQueuedMembersAsync(request, ct);

    private async Task CheckStartupMemberStatusesAsync(IReadOnlySet<string> dashboardIds, CancellationToken ct)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        var activeDashboardId = _host.ActiveDashboardId;
        var targetsByPath = _host.Groups.Where(group => dashboardIds.Contains(group.Id))
            .OrderByDescending(group => group.Id == activeDashboardId)
            .ThenByDescending(group => group.IsTreeVisible && group.IsExpanded)
            .ThenByDescending(group => group.IsTreeVisible)
            .SelectMany(group => group.MemberFiles
                .Where(member => member.IsChecking && !member.HasPathResolutionError && !string.IsNullOrWhiteSpace(member.FilePath))
                .Select(member => (Group: group, Member: member, Revision: member.PresentationRevision)))
            .GroupBy(target => NormalizeStatusPath(target.Member.FilePath), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (targetsByPath.Length == 0)
            return;

        var plan = AdaptiveParallelismPolicy.CreatePlan(AdaptiveParallelismOperation.DashboardLoad,
            targetsByPath.Select(targets => targets.Key));
        var groups = plan.Groups.ToDictionary(group => group.Key, StringComparer.Ordinal);
        var hasLocalPaths = plan.Groups.Any(group => group.Kind == ParallelismGroupKind.LocalRoot);
        using var global = new SemaphoreSlim(plan.GlobalLimit);
        using var nonLocal = new SemaphoreSlim(Math.Max(1, plan.GlobalLimit - (hasLocalPaths ? 1 : 0)));
        foreach (var (group, member, revision) in targetsByPath.SelectMany(targets => targets))
            _startupMemberRevisions[member] = revision;
        try
        {
            var locations = targetsByPath.Zip(plan.Targets)
                .GroupBy(pair => pair.Second.TopLevelGroupKey, pair => pair.First, StringComparer.Ordinal);
            await Task.WhenAll(locations.Select(location => Parallel.ForEachAsync(location,
                new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = groups[location.Key].Limit },
                async (targets, token) =>
                {
                    if (groups[location.Key].Kind == ParallelismGroupKind.LocalRoot)
                    {
                        await CheckPathAsync(targets, token);
                        return;
                    }

                    await nonLocal.WaitAsync(token);
                    try { await CheckPathAsync(targets, token); }
                    finally { nonLocal.Release(); }
                })));
        }
        finally
        {
            await PublishMembershipAsync(_startupMemberRevisions.Clear);
        }

        async ValueTask CheckPathAsync(IGrouping<string, (LogGroupViewModel Group, GroupFileMemberViewModel Member, long Revision)> targets,
            CancellationToken token)
        {
            var path = targets.First().Member.FilePath;
            await global.WaitAsync(token);
            try
            {
                var statuses = await ProbeSharedPathsAsync(new Dictionary<string, string> { [path] = path }, token, reuseKnown: true);
                await PublishMembershipAsync(() =>
                {
                    if (_membershipRefreshShuttingDown || token.IsCancellationRequested)
                        return;
                    foreach (var (group, member, revision) in targets)
                        ApplyMemberStatus(group, member, revision, statuses[path]);
                });
            }
            finally { global.Release(); }
        }
    }

    private Task RefreshDashboardModifierRowsAsync(string dashboardId)
        => RefreshDashboardDateRowsAsync(new HashSet<string>(StringComparer.Ordinal) { dashboardId });

    internal async Task RefreshDashboardDateRowsAsync(IReadOnlySet<string> dashboardIds, DateOnly? referenceDate = null)
    {
        await PrepareMemberRowsAsync(dashboardIds, resolveModifiers: true, CancellationToken.None, referenceDate);
        var paths = _host.Groups.Where(group => dashboardIds.Contains(group.Id))
            .SelectMany(group => group.MemberFiles)
            .GroupBy(member => member.FileId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().FilePath, StringComparer.Ordinal);
        var request = new TabMemberRefreshRequest(false, paths, dashboardIds);
        _lastMembershipRefresh = QueueMemberRefresh?.Invoke(request) ?? _membershipRefreshScheduler.Queue(request);
    }

    private async Task ResolveAdHocModifierAsync()
    {
        var revision = _modifierService.GetAdHocRevision();
        var basePaths = _modifierService.GetAdHocBasePathsSnapshot().ToArray();
        var captured = _modifierService.CaptureRefresh(Array.Empty<LogGroupViewModel>(), includeAdHoc: true, ReadLocalDate());
        var entries = await _fileRepo.GetByPathsAsync(basePaths);
        var snapshot = await Task.Run(() => captured.Resolve(new Dictionary<string, string>()));
        if (_membershipRefreshShuttingDown || !ReferenceEquals(revision, _modifierService.GetAdHocRevision()))
            return;
        captured.Apply(snapshot);
        _adHocDisplayNameIdsByPath.Clear();
        foreach (var member in snapshot.AdHocMembers)
            if (entries.TryGetValue(member.BaseKey, out var entry))
            {
                _adHocDisplayNameIdsByPath[member.EffectivePath] = entry.Id;
                if (!_displayNameEditGenerations.ContainsKey(entry.Id))
                    _displayNamesById[entry.Id] = entry.DisplayName;
            }
        ApplyDisplayNames();
    }

    internal async Task RefreshQueuedMembersAsync(TabMemberRefreshRequest request, CancellationToken ct)
    {
        await Task.Yield();
        if (_membershipRefreshShuttingDown)
            return;
        var ids = request.DashboardIds?.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var needsResolution = false;
        await PublishMembershipAsync(() =>
        {
            foreach (var group in _host.Groups)
                if (group.Model.FileIds.Any(request.ChangedFilePaths.ContainsKey) ||
                    group.MemberFiles.Any(member => request.ChangedFilePaths.Values.Contains(member.FilePath, StringComparer.OrdinalIgnoreCase)))
                    ids.Add(group.Id);
            needsResolution = _host.Groups.Where(group => ids.Contains(group.Id))
                .Any(group => group.MemberFiles.Any(member => member.RequiresPathResolution));
        });
        await PrepareMemberRowsAsync(ids, resolveModifiers: needsResolution, ct);
        ct.ThrowIfCancellationRequested();
        if (_membershipRefreshShuttingDown)
            return;

        var force = request.ChangedFilePaths.Count > 0;
        var changedPaths = request.ChangedFilePaths.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        (LogGroupViewModel Group, GroupFileMemberViewModel Member)[] targets = Array.Empty<(LogGroupViewModel, GroupFileMemberViewModel)>();
        var revisions = new Dictionary<GroupFileMemberViewModel, long>();
        await PublishMembershipAsync(() =>
        {
            targets = _host.Groups.Where(group => ids.Contains(group.Id))
                .SelectMany(group => group.MemberFiles
                    .Where(member => !_startupMemberRevisions.TryGetValue(member, out var startupRevision) ||
                        startupRevision != member.PresentationRevision)
                    .Where(member => !member.HasPathResolutionError && !string.IsNullOrWhiteSpace(member.FilePath) &&
                        (member.IsChecking || (force && (request.ChangedFilePaths.ContainsKey(member.FileId) || changedPaths.Contains(member.FilePath)))))
                    .Select(member => (Group: group, Member: member))).ToArray();
            foreach (var target in targets)
            {
                target.Member.IsChecking = true;
                target.Member.PresentationRevision++;
                revisions[target.Member] = target.Member.PresentationRevision;
            }
        });
        var paths = targets.Select(target => target.Member.FilePath).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(path => path, path => path, StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0)
            return;
        try
        {
            var statuses = new Dictionary<string, DashboardFileProbeResult>(
                await ProbeSharedPathsAsync(paths, ct), StringComparer.OrdinalIgnoreCase);
            await PublishMembershipAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (_membershipRefreshShuttingDown)
                    return;
                foreach (var (group, member) in targets)
                    ApplyMemberStatus(group, member, revisions[member], statuses[member.FilePath]);
                UpdateSelectedMemberFileHighlights();
            });
        }
        catch
        {
            await PublishMembershipAsync(() =>
            {
                if (_membershipRefreshShuttingDown)
                    return;
                foreach (var (group, member) in targets)
                    if (_host.Groups.Contains(group) && group.ContainsMemberFile(member) && member.PresentationRevision == revisions[member])
                        member.IsChecking = false;
            });
            throw;
        }
    }

    private void ApplyMemberStatus(LogGroupViewModel group, GroupFileMemberViewModel member, long revision, DashboardFileProbeResult status)
    {
        if (!_host.Groups.Contains(group) || !group.ContainsMemberFile(member) || member.PresentationRevision != revision)
            return;
        var error = status.ErrorMessage;
        if (error != null && _host.Tabs.Any(tab => string.Equals(tab.FilePath, member.FilePath, StringComparison.OrdinalIgnoreCase) &&
            !tab.HasLoadError && !tab.HasNoLineIndex))
            error = null;
        group.ApplyMemberProbeError(member, error);
        member.IsChecking = false;
        member.PresentationRevision++;
    }

    private Task PublishMembershipAsync(Action action)
        => MembershipDispatcher?.InvokeAsync(action) ?? InvokeInlineAsync(action);

    private Task InvokeInlineAsync(Action action)
    {
        // Direct service hosts have no dispatcher to serialize command and worker publication.
        lock (_membershipPublicationGate)
            action();
        return Task.CompletedTask;
    }

    internal Task PrepareDashboardReloadAsync(string dashboardId)
        => PrepareMemberRowsAsync(new HashSet<string>(StringComparer.Ordinal) { dashboardId },
            resolveModifiers: true, CancellationToken.None);

    private async Task PrepareMemberRowsAsync(IReadOnlySet<string> ids, bool resolveModifiers, CancellationToken ct, DateOnly? referenceDate = null)
    {
        var groups = _host.Groups.Where(group => ids.Contains(group.Id) && group.Kind == LogGroupKind.Dashboard).ToArray();
        var snapshots = groups.ToDictionary(group => group, group => group.Model.FileIds.ToArray());
        var revisions = groups.ToDictionary(group => group, group => _modifierService.GetDashboardRevision(group.Id));
        var today = referenceDate ?? ReadLocalDate();
        var resolve = resolveModifiers ? _modifierService.CaptureRefresh(groups, includeAdHoc: false, today).Resolve : null;
        var trackedIds = snapshots.Values.SelectMany(fileIds => fileIds).ToHashSet(StringComparer.Ordinal);
        trackedIds.UnionWith(_host.Tabs.Where(tab => tab.ScopeDashboardId != null && ids.Contains(tab.ScopeDashboardId)).Select(tab => tab.FileId));
        var generation = RegisterTargetedRefreshRequest(trackedIds, ResolveTrackedFileIdSnapshot());
        long nameGeneration;
        lock (_refreshGenerationGate)
            nameGeneration = _displayNameGeneration;
        var entries = await _fileRepo.GetByIdsAsync(trackedIds).WaitAsync(ct);
        var resolved = resolve == null ? null : await Task.Run(() => resolve(
            entries.ToDictionary(pair => pair.Key, pair => pair.Value.FilePath, StringComparer.Ordinal), GetDailyFilenames(entries)), ct).WaitAsync(ct);

        await PublishMembershipAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (_membershipRefreshShuttingDown)
                return;
            if (resolve == null && referenceDate == null)
                today = ReadLocalDate();
            var activeDashboardId = _host.ActiveDashboardId;
            var previousActivePaths = activeDashboardId != null &&
                _modifierService.TryGetDashboardEffectivePaths(activeDashboardId, out var activePaths)
                    ? activePaths.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
            foreach (var entry in entries.Values)
                if (!_displayNameEditGenerations.TryGetValue(entry.Id, out var editedAt) || editedAt <= nameGeneration)
                    _displayNamesById[entry.Id] = entry.DisplayName;
            foreach (var group in groups)
            {
                if (!_host.Groups.Contains(group) || !group.Model.FileIds.SequenceEqual(snapshots[group]) ||
                    !ReferenceEquals(_modifierService.GetDashboardRevision(group.Id), revisions[group]))
                    continue;
                lock (_refreshGenerationGate)
                {
                    if (snapshots[group].Any(id => _dailyFilenameEditGenerations.GetValueOrDefault(id) > generation))
                        continue;
                }
                if (today != ReadLocalDate() && snapshots[group].Any(id => entries.GetValueOrDefault(id)?.DailyFilename != null))
                    continue;

                var members = new List<GroupFileMemberViewModel>();
                var oldMembers = group.MemberFiles.ToDictionary(member => member.FileId, StringComparer.Ordinal);
                foreach (var id in snapshots[group])
                {
                    if (!entries.TryGetValue(id, out var entry))
                        continue;
                    var path = entry.FilePath;
                    string? error = null;
                    if (resolved?.DashboardMembers.TryGetValue(group.Id, out var modified) == true)
                    {
                        var transformed = modified.FirstOrDefault(member => member.BaseKey == id);
                        if (transformed != null)
                        {
                            path = transformed.EffectivePath;
                            error = transformed.ErrorMessage;
                        }
                    }
                    else if (revisions[group] != null && oldMembers.TryGetValue(id, out var old))
                    {
                        // Keep a modifier's last resolved path until its worker result arrives.
                        var currentTab = _host.Tabs.FirstOrDefault(tab => string.Equals(tab.FilePath, old.FilePath, StringComparison.OrdinalIgnoreCase));
                        old.FileSizeText = currentTab == null ? null : GroupFileMemberViewModel.CreateFileSizeText(currentTab);
                        members.Add(old);
                        continue;
                    }
                    else if (revisions[group] == null && entry.DailyFilename is { } definition)
                    {
                        var daily = DashboardModifierService.ResolveDailyMember(id, path, definition, today);
                        path = daily.EffectivePath;
                        error = daily.ErrorMessage;
                    }
                    var tab = _host.Tabs.FirstOrDefault(tab => string.Equals(tab.FilePath, path, StringComparison.OrdinalIgnoreCase));
                    DashboardFileProbeResult status;
                    bool known;
                    bool pending;
                    lock (_refreshGenerationGate)
                    {
                        known = _statusByPath.TryGetValue(NormalizeStatusPath(path), out status);
                        pending = _pendingProbes.ContainsKey(NormalizeStatusPath(path));
                        if (!_displayNameEditGenerations.TryGetValue(id, out var editedAt) || editedAt <= nameGeneration)
                            _displayNamesById[id] = entry.DisplayName;
                    }
                    members.Add(new GroupFileMemberViewModel(id, Path.GetFileName(path), path,
                        _host.ShowFullPathsInDashboard,
                        error ?? (tab is { HasLoadError: false, HasNoLineIndex: false } ? null : known ? status.ErrorMessage :
                            oldMembers.TryGetValue(id, out var previous) && string.Equals(previous.FilePath, path, StringComparison.OrdinalIgnoreCase)
                                ? previous.ErrorMessage : null),
                        fileSizeText: tab == null ? null : GroupFileMemberViewModel.CreateFileSizeText(tab),
                        customDisplayName: _displayNamesById.GetValueOrDefault(id))
                    {
                        IsChecking = error == null && (!known || pending),
                        HasPathResolutionError = error != null,
                        FollowedFile = entry.DailyFilename != null ? entry : null,
                        RequiresPathResolution = revisions[group] != null && !resolveModifiers
                    });
                }
                group.ReconcileMemberFiles(members);
                if (resolved?.DashboardMembers.TryGetValue(group.Id, out var resolvedMembers) == true)
                    _modifierService.ApplyDashboardMembers(group.Id, revisions[group], resolvedMembers);
                else
                    _modifierService.ReconcileDashboardMembers(group.Id, revisions[group], snapshots[group]);
            }
            _modifierService.SyncModifierLabels(groups);
            ApplyDisplayNames();
            UpdateSelectedMemberFileHighlights();
            if (previousActivePaths != null && string.Equals(activeDashboardId, _host.ActiveDashboardId, StringComparison.Ordinal) &&
                _modifierService.TryGetDashboardEffectivePaths(activeDashboardId!, out var currentActivePaths) &&
                !previousActivePaths.SetEquals(currentActivePaths))
                _host.NotifyFilteredTabsChanged();
        });
    }

    private Task RefreshChangedModifierMembersAsync(IReadOnlyDictionary<string, string> paths, CancellationToken ct)
        => RefreshQueuedMembersAsync(new TabMemberRefreshRequest(false, paths), ct);

    private async Task<Dictionary<string, DashboardFileProbeResult>> ProbeSharedPathsAsync(
        IReadOnlyDictionary<string, string> fileIdToPath, CancellationToken ct, bool reuseKnown = false)
    {
        var newProbes = new Dictionary<string, TaskCompletionSource<DashboardFileProbeResult>>(StringComparer.OrdinalIgnoreCase);
        var tasks = new Dictionary<string, Task<DashboardFileProbeResult>>(StringComparer.Ordinal);
        var representatives = new Dictionary<string, string>(StringComparer.Ordinal);
        lock (_refreshGenerationGate)
        {
            foreach (var (id, path) in fileIdToPath)
            {
                var key = NormalizeStatusPath(path);
                if (!_pendingProbes.TryGetValue(key, out var task))
                {
                    if (reuseKnown && _statusByPath.TryGetValue(key, out var cached))
                    {
                        tasks[id] = Task.FromResult(cached);
                        continue;
                    }
                    var completion = new TaskCompletionSource<DashboardFileProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    newProbes[key] = completion;
                    representatives[id] = path;
                    task = completion.Task;
                    _pendingProbes[key] = task;
                }
                tasks[id] = task;
            }
        }
        if (representatives.Count > 0)
            _ = CompleteProbeBatchAsync(representatives, newProbes);
        await Task.WhenAll(tasks.Values).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        return tasks.ToDictionary(pair => pair.Key, pair => pair.Value.GetAwaiter().GetResult(), StringComparer.Ordinal);
    }

    private async Task CompleteProbeBatchAsync(
        IReadOnlyDictionary<string, string> representatives,
        IReadOnlyDictionary<string, TaskCompletionSource<DashboardFileProbeResult>> completions)
    {
        try
        {
            var result = await _buildFileProbeMapAsync(representatives).ConfigureAwait(false);
            lock (_refreshGenerationGate)
            {
                foreach (var (id, path) in representatives)
                {
                    var status = result.GetValueOrDefault(id, DashboardFileProbeResult.Unavailable);
                    var key = NormalizeStatusPath(path);
                    _statusByPath[key] = status;
                    completions[key].TrySetResult(status);
                    _pendingProbes.Remove(key);
                }
            }
        }
        catch (Exception ex)
        {
            lock (_refreshGenerationGate)
                foreach (var (path, completion) in completions)
                {
                    completion.TrySetException(ex);
                    _pendingProbes.Remove(path);
                    // A canceled waiter may have stopped observing its still-running probe.
                    _ = completion.Task.Exception;
                }
        }
    }

    private static string NormalizeStatusPath(string path)
    {
        try { return Path.GetFullPath(path).Replace('/', '\\'); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.Replace('/', '\\');
        }
    }
}
