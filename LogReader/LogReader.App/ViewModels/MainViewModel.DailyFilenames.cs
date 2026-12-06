namespace LogReader.App.ViewModels;

using System.Collections.Specialized;
using System.Windows;
using LogReader.App.Services;
using LogReader.Core;
using LogReader.Core.Models;

public partial class MainViewModel
{
    private readonly Dictionary<LogGroupViewModel, DailyFilenameRefresh> _dailyFilenameRefreshes = new();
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
        await Task.WhenAll(groups.Select(group => WaitForDashboardDatePathsAsync(group, CancellationToken.None)));
        if (IsShuttingDown || !groups.Any(group => Groups.Contains(group) && group.Model.FileIds.Contains(fileId)))
            return;

        var changed = new Dictionary<string, DailyFilename?> { [fileId] = definition };
        await _fileCatalogService.UpdateDailyFilenamesAsync(changed);
        _dashboardActivation.InvalidateDailyFilenameRows(fileId);
        if (!IsShuttingDown)
            await Task.WhenAll(Groups.Where(group => group.Kind == LogGroupKind.Dashboard && group.Model.FileIds.Contains(fileId))
                .Select(group => QueueDailyFilenameRefresh(group, DailyFilenameDateProvider(), force: true)));
    }

    private Task<bool> RefreshDailyFilenamesForNavigationAsync(LogGroupViewModel group)
    {
        if (IsShuttingDown)
            return Task.FromResult(false);

        var previous = _dailyFilenameRefreshes.GetValueOrDefault(group);
        if (group.MemberFiles.Any(member => member.FollowsDailyFilename))
        {
            var refresh = QueueDailyFilenameRefresh(group, DailyFilenameDateProvider());
            if (refresh != previous?.Task)
                _ = RunViewActionAsync(() => refresh);
        }
        else if (previous is not { MemberOpensReady.Task.IsCompleted: false } || !IsCurrentDailyFilenameRefresh(group, previous))
            return Task.FromResult(true);

        return WaitForDashboardDatePathsAsync(group, CancellationToken.None);
    }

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

    private Task QueueDailyFilenameRefresh(LogGroupViewModel group, DateOnly today, bool force = false,
        bool modifierChanged = false, bool openDashboard = false)
    {
        var previous = _dailyFilenameRefreshes.GetValueOrDefault(group);
        var transitionRevision = _dashboardActivation.GetDashboardTransitionRevision(group.Id);
        if (!force && !modifierChanged && previous?.Date == today && previous.TransitionRevision == transitionRevision &&
            !previous.Task.IsFaulted && !previous.Task.IsCanceled &&
            (!previous.MemberOpensReady.Task.IsCompleted || previous.MemberOpensReady.Task.Result))
            return previous.Task;

        var previousPaths = group.MemberFiles.Where(member => !modifierChanged || member.FollowsDailyFilename)
            .Select(member => (Path: member.FilePath, Id: member.FileId));
        if (previous?.PreviousMembers is { } previousMembers)
            previousPaths = previousPaths.Concat(previousMembers.SelectMany(paths => paths.Select(id => (paths.Key, id))));
        if (!modifierChanged && previous is { OpenDashboard: true, MemberOpensReady.Task.IsCompleted: false } &&
            previous.TransitionRevision == transitionRevision)
            openDashboard = true;

        var refresh = new DailyFilenameRefresh(today, openDashboard, transitionRevision)
        {
            PreviousMembers = previousPaths.ToLookup(member => member.Path, member => member.Id, StringComparer.OrdinalIgnoreCase)
        };
        _dailyFilenameRefreshes[group] = refresh;
        refresh.Task = RefreshDashboardDailyFilenamesAsync(group, refresh, previous, modifierChanged);
        return refresh.Task;
    }

    private async Task RefreshDashboardDailyFilenamesAsync(
        LogGroupViewModel group, DailyFilenameRefresh refresh, DailyFilenameRefresh? previous, bool modifierChanged)
    {
        // Register the task before row or tab changes can trigger another navigation.
        await Task.Yield();
        try
        {
            // Serialize row publication, while the previous date's reads remain cancelable.
            if (previous != null)
                await previous.MemberOpensReady.Task;
            if (!IsCurrentDailyFilenameRefresh(group, refresh))
                return;

            var selection = CaptureDailyTabSelection();
            await _dashboardActivation.RefreshDashboardDateRowsAsync(new HashSet<string>(StringComparer.Ordinal) { group.Id }, refresh.Date);
            if (!IsCurrentDailyFilenameRefresh(group, refresh) ||
                refresh.Date != DailyFilenameDateProvider() && group.MemberFiles.Any(member => member.FollowsDailyFilename))
                return;

            var openDashboard = refresh.OpenDashboard ||
                (!_dashboardActivation.HasPendingExclusiveDashboardTransition(group.Id) &&
                    _dashboardActivation.TryGetInteractiveDashboardLoadTask(group.Id, out _));
            await RebindDashboardDateTabsAsync(group, selection, refresh, modifierChanged, openDashboard);
            if (!IsCurrentDailyFilenameRefresh(group, refresh))
                return;
            if (!openDashboard)
                _dashboardActivation.RefreshSettledLoadProgress(group);
            NotifyFilteredTabsChanged();
            refresh.PreviousMembers = null;
        }
        finally
        {
            refresh.MemberOpensReady.TrySetResult(false);
            // Shutdown and callers draining the latest request also own superseded work.
            if (previous != null)
                await previous.Task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private bool IsCurrentDailyFilenameRefresh(LogGroupViewModel group, DailyFilenameRefresh refresh)
        => !IsShuttingDown && Groups.Contains(group) &&
            _dashboardActivation.IsCurrentDashboardTransition(group.Id, refresh.TransitionRevision) &&
            ReferenceEquals(_dailyFilenameRefreshes.GetValueOrDefault(group), refresh);

    private sealed class DailyFilenameRefresh(DateOnly date, bool openDashboard, long transitionRevision)
    {
        public DateOnly Date { get; } = date;
        public bool OpenDashboard { get; } = openDashboard;
        public long TransitionRevision { get; } = transitionRevision;
        public Task Task { get; set; } = Task.CompletedTask;
        public TaskCompletionSource<bool> MemberOpensReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ILookup<string, string>? PreviousMembers { get; set; }
    }

    private (LogGroupViewModel Group, string FileId)? FindDailyOpenMember(
        LogGroupViewModel? group, string path, bool includePreviousPath = false)
    {
        if (group == null)
            return null;

        if (group.MemberFiles.Any(row => row.FollowsDailyFilename) &&
            group.MemberFiles.FirstOrDefault(row => !row.HasPathResolutionError && SamePath(row.FilePath, path)) is { } member)
            return (group, member.FileId);

        if (includePreviousPath && _dailyFilenameRefreshes.GetValueOrDefault(group) is { } refresh &&
            IsCurrentDailyFilenameRefresh(group, refresh) && refresh.PreviousMembers?[path].FirstOrDefault() is { } fileId)
            return (group, fileId);

        return null;
    }

    private async Task<string?> ResolveRolloverMemberPathAsync(LogGroupViewModel group, string fileId, CancellationToken ct)
    {
        if (!await WaitForDashboardDatePathsAsync(group, ct) || IsShuttingDown || !Groups.Contains(group))
            return null;
        return group.MemberFiles.FirstOrDefault(row => row.FileId == fileId && !row.HasPathResolutionError)?.FilePath;
    }

    private async Task<bool> WaitForDashboardDatePathsAsync(LogGroupViewModel group, CancellationToken ct)
    {
        while (_dailyFilenameRefreshes.GetValueOrDefault(group) is { } refresh)
        {
            var ready = await refresh.MemberOpensReady.Task.WaitAsync(ct);
            if (ReferenceEquals(_dailyFilenameRefreshes.GetValueOrDefault(group), refresh))
                return ready && IsCurrentDailyFilenameRefresh(group, refresh);
        }
        return true;
    }

    private DailyTabSelection CaptureDailyTabSelection()
        => new(SelectedTab, _scopeNavigationRevision, _dashboardMemberSelectionRevision);

    private async Task RebindDashboardDateTabsAsync(
        LogGroupViewModel group, DailyTabSelection selection, DailyFilenameRefresh refresh, bool modifierChanged, bool openDashboard)
    {
        var previousMembers = refresh.PreviousMembers!;
        var followedIds = group.MemberFiles.Where(member => member.FollowsDailyFilename)
            .Select(member => member.FileId).ToHashSet(StringComparer.Ordinal);

        Task rebind = Task.CompletedTask;
        await _dashboardActivation.RunDashboardRolloverAsync(group, () =>
        {
            if (IsCurrentDailyFilenameRefresh(group, refresh))
                rebind = RebindAsync();
            return Task.CompletedTask;
        }, () => IsCurrentDailyFilenameRefresh(group, refresh));
        refresh.MemberOpensReady.TrySetResult(IsCurrentDailyFilenameRefresh(group, refresh));
        Task dashboardLoad = Task.CompletedTask;
        try
        {
            if (!IsCurrentDailyFilenameRefresh(group, refresh))
                return;

            // Discard canceled placeholders that the rebind did not take ownership of.
            foreach (var tab in Tabs.Where(tab => tab.ScopeDashboardId == group.Id &&
                (tab.IsShutdownOrDisposed || openDashboard && !tab.IsIndexReady && !tab.HasLoadError) &&
                !_dashboardActivation.IsOpeningDashboardMember(group.Id, tab.FilePath) &&
                (!previousMembers.Contains(tab.FilePath) ||
                    group.MemberFiles.Any(member => SamePath(member.FilePath, tab.FilePath)))).ToArray())
                await _tabWorkspace.CloseTabAsync(tab);

            NotifyFilteredTabsChanged();
            if (openDashboard)
            {
                // The cycle can join the replacements while it opens other current members.
                if (refresh.OpenDashboard)
                    dashboardLoad = _dashboardActivation.OpenGroupFilesAsync(group);
                else
                    _ = RunViewActionAsync(() => _dashboardActivation.OpenGroupFilesAsync(group));
            }
        }
        finally { await Task.WhenAll(rebind, dashboardLoad); }

        async Task RebindAsync()
        {
            var revision = _dashboardActivation.GetDashboardDateRevision(group.Id);
            var fallbackSelection = BuildFilteredTabsSnapshot().FirstOrDefault();
            var currentMembers = group.MemberFiles.Where(row => !row.HasPathResolutionError).ToArray();
            var rebinds = Tabs.Where(tab => tab.ScopeDashboardId == group.Id).Select(tab =>
            {
                var matchingIds = previousMembers[tab.FilePath].ToHashSet(StringComparer.Ordinal);
                if (followedIds.Contains(tab.FileId) || (modifierChanged && previousMembers.Any(paths => paths.Contains(tab.FileId))))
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
                await Task.WhenAll(rebinds.Select(item => RebindTabAsync(item.Tab, item.MemberIds, item.Paths)));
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
                await OpenFilePathInScopeAsync(path, group.Id, activateTab: false);
                if (!IsCurrent())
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
                ReferenceEquals(revision, _dashboardActivation.GetDashboardDateRevision(group.Id)) &&
                IsCurrentDailyFilenameRefresh(group, refresh);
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
