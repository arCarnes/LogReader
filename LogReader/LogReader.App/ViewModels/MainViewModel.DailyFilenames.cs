namespace LogReader.App.ViewModels;

using System.Collections.Specialized;
using System.Windows;
using LogReader.App.Services;
using LogReader.Core;
using LogReader.Core.Models;

public partial class MainViewModel
{
    private readonly Dictionary<LogGroupViewModel, DailyFilenameRefresh> _dailyFilenameRefreshes = new();
    private readonly Dictionary<LogGroupViewModel, IReadOnlyDictionary<string, string>> _preRolloverPaths = new();
    private readonly CancellationTokenSource _dailyFilenameRetryCancellation = new();
    private readonly Dictionary<RecentTabStateKey, Task> _dailyFilenameRetries = new();
    private readonly Dictionary<string, Task<DashboardFileProbeResult>> _dailyFilenameRetryProbes = new(StringComparer.OrdinalIgnoreCase);

    internal Task DrainDailyFilenameRefreshAsync()
        => Task.WhenAll(_dailyFilenameRefreshes.Values.Select(refresh => refresh.Task).Concat(_dailyFilenameRetries.Values));

    private async Task DrainDailyFilenameRefreshForShutdownAsync()
    {
        // The view action reports refresh failures. Shutdown only needs to drain the work.
        await DrainDailyFilenameRefreshAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    internal Func<DateOnly> DailyFilenameDateProvider
    {
        get => _dashboardActivation.ReadLocalDate;
        set => _dashboardActivation.ReadLocalDate = value;
    }

    internal async Task ToggleDailyFilenameAsync(string fileId)
    {
        var entries = await _fileCatalogService.GetByIdsAsync([fileId]);
        if (!entries.TryGetValue(fileId, out var entry))
            return;

        if (entry.DailyFilename != null)
            await SetDailyFilenameAsync(fileId, null);
        else
            await OfferDailyFilenameAsync(entry, showNoMatch: true);
    }

    private async Task OfferDailyFilenameAsync(LogFileEntry entry, bool showNoMatch)
    {
        var today = DailyFilenameDateProvider();
        var choices = new List<DailyFilenameChoice>();
        foreach (var rule in _settings.DateRollingPatterns ?? [])
        {
            var definition = DailyFilenameResolver.Match(entry.FilePath, rule);
            if (definition != null &&
                DailyFilenameResolver.TryResolve(entry.FilePath, definition, today, out var todayPath) &&
                DailyFilenameResolver.TryResolve(entry.FilePath, definition, today.AddDays(-1), out var previousPath))
                choices.Add(new(rule.Name, todayPath, previousPath, definition));
        }

        if (choices.Count == 0)
        {
            if (showNoMatch)
                _messageBoxService.Show("Add a date rolling regex with a named date capture and a daily filename format that matches this file.",
                    "Follow Daily Filename", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (_messageBoxService.ChooseDailyFilename(choices) is { } selection)
            await SetDailyFilenameAsync(entry.Id, choices[selection].Definition);
    }

    internal async Task SetDailyFilenameAsync(string fileId, DailyFilename? definition)
    {
        var groups = Groups.Where(group => group.Kind == LogGroupKind.Dashboard &&
            group.Model.FileIds.Contains(fileId)).ToArray();
        var pending = groups.Select(group => _dailyFilenameRefreshes.GetValueOrDefault(group)?.Task)
            .OfType<Task>().Where(task => !task.IsCompleted).ToArray();
        await Task.WhenAll(pending);
        if (IsShuttingDown || !groups.Any(group => Groups.Contains(group) && group.Model.FileIds.Contains(fileId)))
            return;

        var changed = new Dictionary<string, DailyFilename?> { [fileId] = definition };
        await _fileCatalogService.UpdateDailyFilenamesAsync(changed);
        _dashboardActivation.InvalidateDailyFilenameRows(fileId);
        if (!IsShuttingDown)
            await Task.WhenAll(Groups.Where(group => group.Kind == LogGroupKind.Dashboard && group.Model.FileIds.Contains(fileId))
                .Select(group => QueueDailyFilenameRefresh(group, DailyFilenameDateProvider(), force: true)));
    }

    private Task RefreshDailyFilenamesForNavigationAsync(LogGroupViewModel group)
        => !IsShuttingDown && (group.MemberFiles.Any(member => member.FollowsDailyFilename) ||
            _dailyFilenameRefreshes.GetValueOrDefault(group)?.Task.IsCompleted == false)
            ? QueueDailyFilenameRefresh(group, DailyFilenameDateProvider())
            : Task.CompletedTask;

    private Task RefreshDailyFilenamesIfNeededAsync()
    {
        if (IsShuttingDown)
            return Task.CompletedTask;

        foreach (var (group, refresh) in _dailyFilenameRefreshes.ToArray())
            if (refresh.Task.IsCompleted && !Groups.Contains(group))
                _dailyFilenameRefreshes.Remove(group);

        var today = DailyFilenameDateProvider();
        var refreshes = Groups.Where(group => group.Kind == LogGroupKind.Dashboard &&
            group.MemberFiles.Any(member => member.FollowsDailyFilename))
            .Select(group => QueueDailyFilenameRefresh(group, today)).ToArray();
        QueueDailyFilenameRetries();

        return Task.WhenAll(refreshes);
    }

    private Task QueueDailyFilenameRefresh(LogGroupViewModel group, DateOnly today, bool force = false)
    {
        var previous = _dailyFilenameRefreshes.GetValueOrDefault(group);
        if (!force && previous?.Date == today && !previous.Task.IsFaulted && !previous.Task.IsCanceled)
            return previous.Task;

        var memberOpensReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = RefreshDashboardDailyFilenamesAsync(group, today, previous?.Task ?? Task.CompletedTask, memberOpensReady);
        _dailyFilenameRefreshes[group] = new(today, task, memberOpensReady.Task);
        return task;
    }

    private async Task RefreshDashboardDailyFilenamesAsync(
        LogGroupViewModel group, DateOnly today, Task previous, TaskCompletionSource memberOpensReady)
    {
        // Register the task before row or tab changes can trigger another navigation.
        await Task.Yield();
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        if (IsShuttingDown || !Groups.Contains(group) || today != DailyFilenameDateProvider())
            return;

        var selection = CaptureDailyTabSelection();
        var previousPaths = group.MemberFiles.ToDictionary(member => member.FileId, member => member.FilePath, StringComparer.Ordinal);
        _preRolloverPaths.Add(group, previousPaths);
        try
        {
            await _dashboardActivation.RefreshDashboardDateRowsAsync(new HashSet<string>(StringComparer.Ordinal) { group.Id }, today);
            if (IsShuttingDown || !Groups.Contains(group) || today != DailyFilenameDateProvider())
                return;

            var wasOpening = _dashboardActivation.TryGetInteractiveDashboardLoadTask(group.Id, out _);
            await RebindDashboardDateTabsAsync(group, selection, previousPaths, memberOpensReady, restartLoad: wasOpening);
            if (IsShuttingDown || !Groups.Contains(group))
                return;
            if (wasOpening)
            {
                // The coordinator owns the restarted load, so a later date change can reuse pending opens too.
                _ = RunViewActionAsync(() => _dashboardActivation.OpenGroupFilesAsync(group));
            }
            else
                _dashboardActivation.RefreshSettledLoadProgress(group);
            NotifyFilteredTabsChanged();
        }
        finally { _preRolloverPaths.Remove(group); }
    }

    private sealed record DailyFilenameRefresh(DateOnly Date, Task Task, Task MemberOpensReady);

    private (LogGroupViewModel Group, string FileId)? FindDailyOpenMember(
        LogGroupViewModel? group, string path, bool includePreviousPath = false)
    {
        if (group == null)
            return null;

        if (group.MemberFiles.Any(row => row.FollowsDailyFilename) &&
            group.MemberFiles.FirstOrDefault(row => !row.HasPathResolutionError && SamePath(row.FilePath, path)) is { } member)
            return (group, member.FileId);

        if (includePreviousPath && _preRolloverPaths.TryGetValue(group, out var previousPaths))
            foreach (var (fileId, previousPath) in previousPaths)
                if (SamePath(previousPath, path))
                    return (group, fileId);

        return null;
    }

    private async Task<string?> ResolveRolloverMemberPathAsync(LogGroupViewModel group, string fileId, CancellationToken ct)
    {
        while (_dailyFilenameRefreshes.GetValueOrDefault(group) is { Task.IsCompleted: false, MemberOpensReady.IsCompleted: false } refresh)
        {
            var completed = await Task.WhenAny(refresh.MemberOpensReady, refresh.Task).WaitAsync(ct);
            await completed;
        }

        if (IsShuttingDown || !Groups.Contains(group))
            return null;
        return group.MemberFiles.FirstOrDefault(row => row.FileId == fileId && !row.HasPathResolutionError)?.FilePath;
    }

    private DailyTabSelection CaptureDailyTabSelection()
        => new(SelectedTab, _scopeNavigationRevision, _dashboardMemberSelectionRevision);

    private static Dictionary<string, string> CaptureFollowedPaths(LogGroupViewModel group)
        => group.MemberFiles.Where(member => member.FollowsDailyFilename)
            .ToDictionary(member => member.FileId, member => member.FilePath, StringComparer.Ordinal);

    private Task RebindDashboardDateTabsAsync(
        LogGroupViewModel group, DailyTabSelection selection, IReadOnlyDictionary<string, string> previousPaths,
        TaskCompletionSource? rolloverMemberOpensReady = null, bool restartLoad = false)
    {
        var rollover = rolloverMemberOpensReady != null;
        var followedIds = group.MemberFiles.Where(member => member.FollowsDailyFilename)
            .Select(member => member.FileId).ToHashSet(StringComparer.Ordinal);
        if (followedIds.Count == 0 && previousPaths.Count == 0)
            return Task.CompletedTask;

        return rollover
            ? _dashboardActivation.RunDashboardRolloverAsync(group, RebindForRolloverAsync)
            : _dashboardActivation.RunDashboardTransitionAsync(group.Id, RebindAsync);

        async Task RebindForRolloverAsync()
        {
            var rebind = RebindAsync();
            // The row paths are published and current-path opens can join the replacement reads.
            rolloverMemberOpensReady!.TrySetResult();
            await rebind;
            if (!restartLoad || IsShuttingDown || !Groups.Contains(group))
                return;

            // A restarted cycle can reuse settled tabs and independently opening members.
            foreach (var tab in Tabs.Where(tab => tab.ScopeDashboardId == group.Id &&
                (tab.IsShutdownOrDisposed || !tab.IsIndexReady && !tab.HasLoadError) &&
                !_dashboardActivation.IsOpeningDashboardMember(group.Id, tab.FilePath)).ToArray())
                await _tabWorkspace.CloseTabAsync(tab);
        }

        async Task RebindAsync()
        {
            var revision = _dashboardActivation.GetDashboardDateRevision(group.Id);
            var fallbackSelection = BuildFilteredTabsSnapshot().FirstOrDefault();
            var currentMembers = group.MemberFiles.Where(row => !row.HasPathResolutionError).ToArray();
            var rebinds = Tabs.Where(tab => tab.ScopeDashboardId == group.Id).Select(tab =>
            {
                var matchingIds = previousPaths.Where(pair => SamePath(pair.Value, tab.FilePath))
                    .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
                // During rollover, ordinary tabs must have belonged to the previous effective view.
                if (followedIds.Contains(tab.FileId) || (!rollover && previousPaths.ContainsKey(tab.FileId)))
                    matchingIds.Add(tab.FileId);

                var paths = currentMembers.Where(row => matchingIds.Contains(row.FileId) && !SamePath(row.FilePath, tab.FilePath))
                    .Select(row => row.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return (Tab: tab, MemberIds: matchingIds, Paths: paths);
            }).Where(item => item.MemberIds.Count > 0).ToArray();
            var sourcesByPath = rebinds.SelectMany(item => item.Paths.Select(path => (Path: path, item.Tab)))
                .ToLookup(item => item.Path, item => item.Tab, StringComparer.OrdinalIgnoreCase);
            var replacements = new Dictionary<string, Task<LogTabViewModel?>>(StringComparer.OrdinalIgnoreCase);

            Tabs.CollectionChanged += CaptureFallback;
            try
            {
                if (rollover)
                    await Task.WhenAll(rebinds.Select(item => RebindTabAsync(item.Tab, item.MemberIds, item.Paths)));
                else
                    foreach (var item in rebinds)
                        await RebindTabAsync(item.Tab, item.MemberIds, item.Paths);
            }
            finally { Tabs.CollectionChanged -= CaptureFallback; }

            void CaptureFallback(object? sender, NotifyCollectionChangedEventArgs args)
            {
                // The first placeholder can become selected when the date change emptied the visible scope.
                if (fallbackSelection == null && SelectedTab is { } tab && args.NewItems?.Contains(tab) == true)
                    fallbackSelection = tab;
            }

            async Task RebindTabAsync(LogTabViewModel oldTab, HashSet<string> matchingIds, string[] nextPaths)
            {
                if (!IsCurrent() || !Tabs.Contains(oldTab))
                    return;

                LogTabViewModel? replacement = null;
                foreach (var path in nextPaths)
                {
                    if (!replacements.TryGetValue(path, out var opening))
                        replacements.Add(path, opening = OpenReplacementAsync(path));
                    var nextTab = await opening;
                    if (!IsCurrent() || !Tabs.Contains(oldTab))
                        return;

                    if (nextTab != null && Tabs.Contains(nextTab))
                    {
                        if (oldTab.IsPinned)
                            _tabWorkspace.PreservePinOrder(oldTab, nextTab);
                        replacement ??= nextTab;
                    }
                }

                var remainingMembers = group.MemberFiles.Where(row => !row.HasPathResolutionError &&
                    SamePath(row.FilePath, oldTab.FilePath)).ToArray();
                if (remainingMembers.Length > 0)
                {
                    if (matchingIds.Contains(oldTab.FileId) && !remainingMembers.Any(row => row.FileId == oldTab.FileId))
                    {
                        oldTab.UpdateFileId(remainingMembers[0].FileId);
                        oldTab.CustomDisplayName = remainingMembers[0].CustomDisplayName;
                    }
                    return;
                }

                if (replacement != null && Tabs.Contains(replacement) && ActiveDashboardId == group.Id &&
                    (SelectedTab == oldTab || (selection.Tab == oldTab && SelectedTab == fallbackSelection &&
                    selection.NavigationRevision == _scopeNavigationRevision &&
                    selection.MemberRevision == _dashboardMemberSelectionRevision)))
                    SelectedTab = replacement;
                await _tabWorkspace.CloseTabAsync(oldTab);
            }

            async Task<LogTabViewModel?> OpenReplacementAsync(string path)
            {
                var previouslyOpen = FindTabInScope(path, group.Id);
                if (rollover)
                    await OpenFilePathInScopeAsync(path, group.Id, activateTab: false);
                else
                    await _tabWorkspace.OpenFilePathAsync(path, group.Id, _settings, activateTab: false);
                if (IsShuttingDown)
                    return null;

                var nextTab = FindTabInScope(path, group.Id);
                var stillUsed = group.MemberFiles.Any(row => !row.HasPathResolutionError && SamePath(row.FilePath, path));
                if (stillUsed && sourcesByPath[path].Any(Tabs.Contains))
                    return nextTab;
                if (nextTab != null && previouslyOpen == null)
                    await _tabWorkspace.CloseTabAsync(nextTab);
                return null;
            }

            bool IsCurrent() => !IsShuttingDown && Groups.Contains(group) &&
                ReferenceEquals(revision, _dashboardActivation.GetDashboardDateRevision(group.Id));
        }
    }

    private static bool SamePath(string first, string second)
        => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private sealed record DailyTabSelection(LogTabViewModel? Tab, long NavigationRevision, long MemberRevision);

    private void QueueDailyFilenameRetries()
    {
        foreach (var (key, task) in _dailyFilenameRetries.ToArray())
            if (task.IsCompleted)
                _dailyFilenameRetries.Remove(key);

        var refreshingIds = _dailyFilenameRefreshes.Where(pair => !pair.Value.Task.IsCompleted)
            .Select(pair => pair.Key.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var tab in Tabs)
        {
            if (!tab.HasLoadError || tab.ScopeDashboardId is not { } id || refreshingIds.Contains(id) ||
                _dashboardActivation.FindFollowedMember(id, tab.FilePath) == null)
                continue;

            var key = new RecentTabStateKey(tab.FilePath, id);
            if (!_dailyFilenameRetries.ContainsKey(key))
                _dailyFilenameRetries.Add(key, RunViewActionAsync(() => RetryFollowedTabAsync(tab, key)));
        }
    }

    private async Task RetryFollowedTabAsync(LogTabViewModel tab, RecentTabStateKey key)
    {
        var dashboardId = key.ScopeDashboardId;
        var ct = _dailyFilenameRetryCancellation.Token;
        // Register the retry before probing or publishing tab changes.
        await Task.Yield();
        if (!tab.HasLoadError || !IsCurrentMember())
            return;

        try
        {
            var status = await GetDailyFilenameRetryProbe(key.FilePath, ct);
            if (!status.IsFound || !IsCurrentMember())
                return;

            if (tab.HasLoadError)
                await OpenFilePathInScopeAsync(tab.FilePath, dashboardId, reloadIfLoadError: true, activateTab: false);

            // Another dashboard can already be reloading the session attached to this tab.
            if (IsCurrentMember())
                await tab.ActiveSession.WaitForInteractiveLoadAsync(ct);
            if (IsCurrentMember() && Groups.FirstOrDefault(group => group.Id == dashboardId) is { } group)
                _dashboardActivation.RefreshSettledLoadProgress(group);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }

        bool IsCurrentMember() => !IsShuttingDown && !tab.IsShutdownOrDisposed && Tabs.Contains(tab) &&
            _dashboardActivation.FindFollowedMember(dashboardId, tab.FilePath) != null;
    }

    private Task<DashboardFileProbeResult> GetDailyFilenameRetryProbe(string path, CancellationToken ct)
    {
        if (!_dailyFilenameRetryProbes.TryGetValue(path, out var probe))
            _dailyFilenameRetryProbes.Add(path, probe = ProbeAsync());
        return probe;

        async Task<DashboardFileProbeResult> ProbeAsync()
        {
            // Publish the shared task before probing, including when the probe completes synchronously.
            await Task.Yield();
            try
            {
                ct.ThrowIfCancellationRequested();
                return await DashboardFileProbe.WaitForResultAsync(_dashboardActivation.ProbeFileAsync(path, ct), ct);
            }
            finally { _dailyFilenameRetryProbes.Remove(path); }
        }
    }
}
