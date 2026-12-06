namespace LogReader.App.Services;

using System.ComponentModel;
using System.IO;
using LogReader.App.ViewModels;
using LogReader.Core;

internal sealed partial class DashboardOpenCoordinator
{
    private readonly Dictionary<string, InteractiveDashboardCycle> _interactiveLoads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _interactiveRevisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DashboardTransition> _dashboardTransitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _dashboardTransitionRevisions = new(StringComparer.Ordinal);
    private long _nextInteractiveRevision;
    private long _nextDashboardTransitionRevision;
    private int _publishedInteractiveLoadDepth;

    public void CancelDashboardLoad(string dashboardId)
    {
        CancelInteractiveDashboardLoad(dashboardId);
        CancelMemberOpens(dashboardId);
    }

    private void CancelInteractiveDashboardLoad(string dashboardId, Func<string, bool>? supersededPath = null)
    {
        if (_interactiveLoads.TryGetValue(dashboardId, out var cycle))
        {
            cycle.IsSupersededPath ??= supersededPath;
            cycle.Cancellation.Cancel();
            PublishCycle(cycle, terminal: true, canceled: true);
        }
    }

    public Task CancelDashboardLoadAndWaitAsync(string dashboardId)
        => RunDashboardTransitionAsync(dashboardId, () => Task.CompletedTask);

    public bool IsCurrentDashboardTransition(string dashboardId, long revision)
        => GetDashboardTransitionRevision(dashboardId) == revision;

    public long GetDashboardTransitionRevision(string dashboardId)
        => _dashboardTransitionRevisions.GetValueOrDefault(dashboardId);

    public bool HasPendingExclusiveDashboardTransition(string dashboardId)
        => _dashboardTransitions.GetValueOrDefault(dashboardId)?.PendingExclusiveCount > 0;

    public async Task<long> RunDashboardTransitionAsync(
        string dashboardId, Func<Task> transitionAsync, Func<string, bool>? supersededPath = null, Func<bool>? isCurrent = null)
    {
        var exclusive = supersededPath == null;
        var revision = GetDashboardTransitionRevision(dashboardId);
        if (exclusive)
            _dashboardTransitionRevisions[dashboardId] = revision = ++_nextDashboardTransitionRevision;
        if (!_dashboardTransitions.TryGetValue(dashboardId, out var transition))
            _dashboardTransitions.Add(dashboardId, transition = new DashboardTransition());
        transition.PendingCount++;
        if (exclusive)
            transition.PendingExclusiveCount++;
        try
        {
            await transition.Gate.WaitAsync();
            try
            {
                if (isCurrent?.Invoke() == false)
                    return revision;
                await CancelDashboardLoadAndWaitCoreAsync(dashboardId, supersededPath);
                // Once stale opens drain, individual current paths can load during rollover.
                transition.SupersededPath = supersededPath;
                await transitionAsync();
            }
            finally
            {
                transition.SupersededPath = null;
                transition.Gate.Release();
            }
        }
        finally
        {
            if (exclusive)
                transition.PendingExclusiveCount--;
            if (--transition.PendingCount == 0)
            {
                _dashboardTransitions.Remove(dashboardId);
                transition.Completion.TrySetResult();
                transition.Gate.Dispose();
            }
        }
        return revision;
    }

    private async Task CancelDashboardLoadAndWaitCoreAsync(string dashboardId, Func<string, bool>? supersededPath)
    {
        var tasks = GetMemberOpenTasks(dashboardId, supersededPath)
            .Append(_interactiveLoads.GetValueOrDefault(dashboardId)?.Task ?? Task.CompletedTask).ToArray();
        CancelInteractiveDashboardLoad(dashboardId, supersededPath);
        CancelMemberOpens(dashboardId, supersededPath);
        await Task.WhenAll(tasks);
    }

    private void CancelInteractiveLoads()
    {
        foreach (var dashboardId in _interactiveLoads.Keys.Concat(_memberOpens.Keys).Distinct(StringComparer.Ordinal).ToArray())
            CancelDashboardLoad(dashboardId);
    }

    public async Task CancelAndDrainInteractiveLoadsAsync()
    {
        var tasks = _interactiveLoads.Values.Select(cycle => cycle.Task).Concat(GetMemberOpenTasks())
            .Concat(_dashboardTransitions.Values.Select(transition => transition.Completion.Task)).ToArray();
        CancelInteractiveLoads();
        await Task.WhenAll(tasks);
    }

    private Task OpenInteractiveDashboardAsync(LogGroupViewModel group)
    {
        // A click during unload/reload must not start work outside that operation's drain.
        if (_dashboardTransitions.TryGetValue(group.Id, out var transition))
            return transition.Completion.Task;
        if (_interactiveLoads.TryGetValue(group.Id, out var existing))
            return existing.Task;
        if (group.LoadProgress.Phase is DashboardLoadPhase.Ready or DashboardLoadPhase.ReadyWithErrors or DashboardLoadPhase.Failed)
        {
            var paths = group.MemberFiles.Select(member => member.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var indexed = _host.Tabs.Where(tab => tab.ScopeDashboardId == group.Id && tab.IsIndexReady)
                .Select(tab => tab.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var failed = _host.Tabs.Where(tab => tab.ScopeDashboardId == group.Id && tab.HasLoadError)
                .Select(tab => tab.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (paths.Length == group.LoadProgress.Total && paths.All(path => indexed.Contains(path) || failed.Contains(path)) &&
                paths.Count(indexed.Contains) == group.LoadProgress.Ready && paths.Count(failed.Contains) == group.LoadProgress.Failed)
            {
                if (paths.Length == 0)
                    _host.ExitDashboardScopeIfCurrentDashboardFinishedEmpty(group.Id);
                return Task.CompletedTask;
            }
        }
        var cycle = new InteractiveDashboardCycle(group, ++_nextInteractiveRevision);
        _interactiveLoads.Add(group.Id, cycle);
        _interactiveRevisions[group.Id] = cycle.Revision;
        _host.BeginDashboardLoadCycle(group.Id);
        PublishCycle(cycle, force: true);
        cycle.Task = RunInteractiveDashboardAsync(cycle);
        return cycle.Task;
    }

    private async Task RunInteractiveDashboardAsync(InteractiveDashboardCycle cycle)
    {
        var ct = cycle.Cancellation.Token;
        var pending = new List<Task>();
        try
        {
            var targets = (await _resolveOpenTargetsAsync(cycle.Group)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            ct.ThrowIfCancellationRequested();
            cycle.TargetCount = targets.Length;
            cycle.TargetsResolved = true;
            PublishCycle(cycle, force: true);
            var preparedTargets = new TabWorkspaceService.PreparedTabOpen?[targets.Length];
            var memberOpenTargets = new Task?[targets.Length];
            for (var targetIndex = 0; targetIndex < targets.Length; targetIndex++)
            {
                var path = targets[targetIndex];
                ct.ThrowIfCancellationRequested();
                if (TryGetMemberOpenTask(cycle.Group.Id, path, out var memberOpen))
                {
                    memberOpenTargets[targetIndex] = memberOpen;
                    continue;
                }
                var existing = _host.FindTabInScope(path, cycle.Group.Id);
                if (existing != null)
                {
                    if (existing.IsIndexReady) cycle.ReadyCount++;
                    else if (existing.HasLoadError) cycle.FailedCount++;
                    cycle.SettledCount++;
                    continue;
                }
                var prepared = await _host.CreateDashboardPlaceholderAsync(path, cycle.Group.Id, ct);
                if (prepared == null)
                {
                    cycle.FailedCount++;
                    cycle.SettledCount++;
                    continue;
                }
                if (_host.ActiveDashboardId == cycle.Group.Id)
                    _host.EnsureSelectedTabInCurrentScope();
                preparedTargets[targetIndex] = prepared;
            }
            var workOrder = AdaptiveParallelismScheduler.BuildInterleavedWorkOrder(
                AdaptiveParallelismPolicy.CreatePlan(AdaptiveParallelismOperation.DashboardLoad, targets));
            foreach (var targetIndex in workOrder)
            {
                ct.ThrowIfCancellationRequested();
                if (preparedTargets[targetIndex] is { } prepared)
                {
                    // A rollover replaces the progress cycle while unchanged paths keep their opens.
                    var memberOpen = OpenDashboardMemberAsync(cycle.Group.Id, prepared.FilePath,
                        (memberCt, superseded) => FinishFileAsync(prepared, memberCt, superseded), hasPreparedPlaceholder: true);
                    pending.Add(FinishMemberOpenAsync(prepared.FilePath, memberOpen, startedByCycle: true));
                }
                else if (memberOpenTargets[targetIndex] is { } memberOpen)
                    pending.Add(FinishMemberOpenAsync(targets[targetIndex], memberOpen));
            }
            await Task.WhenAll(pending);
            ct.ThrowIfCancellationRequested();
            PublishCycle(cycle, terminal: true);
            if (cycle.TargetCount == 0)
                _host.ExitDashboardScopeIfCurrentDashboardFinishedEmpty(cycle.Group.Id);
        }
        catch (OperationCanceledException)
        {
            PublishCycle(cycle, terminal: true, canceled: true);
        }
        catch
        {
            PublishCycle(cycle, terminal: true);
            throw;
        }
        finally
        {
            try
            {
                if (pending.Count > 0)
                {
                    try { await Task.WhenAll(pending); }
                    catch (OperationCanceledException) { }
                }
            }
            finally
            {
                if (_interactiveLoads.TryGetValue(cycle.Group.Id, out var current) && ReferenceEquals(current, cycle))
                    _interactiveLoads.Remove(cycle.Group.Id);
                UpdateAggregateLoadingState();
                cycle.Cancellation.Dispose();
            }
        }

        async Task FinishMemberOpenAsync(string path, Task memberOpen, bool startedByCycle = false)
        {
            if (!startedByCycle)
                MarkWorkStarted();
            var tab = _host.FindTabInScope(path, cycle.Group.Id);
            if (tab != null)
                tab.PropertyChanged += ProgressChanged;
            var succeeded = false;
            try
            {
                await memberOpen.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                succeeded = _host.FindTabInScope(path, cycle.Group.Id)?.IsIndexReady == true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (startedByCycle && (cycle.IsSupersededPath == null || cycle.IsSupersededPath(path)))
                    await memberOpen;
                throw;
            }
            finally
            {
                if (tab != null)
                    tab.PropertyChanged -= ProgressChanged;
                SettleFile(succeeded);
            }
        }

        void ProgressChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(LogTabViewModel.LoadingProgressText))
                PublishCycle(cycle);
        }

        void MarkWorkStarted()
        {
            if (cycle.WorkStarted || ct.IsCancellationRequested)
                return;
            cycle.WorkStarted = true;
            PublishCycle(cycle, force: true);
        }

        void SettleFile(bool succeeded)
        {
            if (ct.IsCancellationRequested)
                return;
            if (succeeded) cycle.ReadyCount++; else cycle.FailedCount++;
            cycle.SettledCount++;
            // A first completed file may be the only progress while another location is stalled.
            PublishCycle(cycle, force: cycle.SettledCount == 1);
        }

        async Task FinishFileAsync(TabWorkspaceService.PreparedTabOpen prepared, CancellationToken memberCt, Func<bool> supersededByRollover)
        {
            var tab = prepared.Tab;
            try
            {
                var probe = await tab.ActiveSession.RunInteractiveReadAsync(() => _probeFileAsync(prepared.FilePath, memberCt), memberCt);
                if (!probe.IsFound)
                    throw new IOException($"Could not read '{tab.DisplayName}'.");
                MarkWorkStarted();
                await tab.AwaitDashboardLoadAsync(prepared.LoadAsync(), memberCt, supersededByRollover);
                memberCt.ThrowIfCancellationRequested();
                if (tab.HasLoadError)
                    throw new IOException(tab.DisplayStatusText);
                await _host.CompleteDashboardPlaceholderAsync(prepared, memberCt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await tab.SetDashboardLoadFailureAsync(ex.Message);
            }
            finally { prepared.Dispose(); }
        }
    }

    private void PublishCycle(InteractiveDashboardCycle cycle, bool terminal = false, bool canceled = false, bool force = false)
    {
        if (cycle.Cancellation.IsCancellationRequested && !canceled || _interactiveRevisions.GetValueOrDefault(cycle.Group.Id) != cycle.Revision)
            return;
        var now = Environment.TickCount64;
        if (!terminal && !force && now - cycle.LastPublication < ProgressPublicationIntervalMs)
            return;
        cycle.LastPublication = now;
        var group = _host.Groups.FirstOrDefault(item => item.Id == cycle.Group.Id) ?? cycle.Group;
        var phase = !terminal ? !cycle.TargetsResolved ? DashboardLoadPhase.Resolving
            : cycle.WorkStarted ? DashboardLoadPhase.Working : DashboardLoadPhase.Queued
            : canceled ? DashboardLoadPhase.Canceled : GetTerminalPhase(cycle.ReadyCount, cycle.FailedCount);
        PublishProgress(group, new DashboardLoadProgress(cycle.Revision, phase, cycle.TargetCount,
            cycle.ReadyCount, cycle.SettledCount, cycle.FailedCount,
            _host.SelectedTab?.ScopeDashboardId == group.Id ? _host.SelectedTab.ActiveSession.IndexProgress : null));
        if (terminal && !canceled && cycle.ReadyCount > 0 && _host.ActiveDashboardId != group.Id)
            group.DashboardReadyRevision = cycle.Revision;
        UpdateAggregateLoadingState();
    }

    internal void RefreshSettledLoadProgress(LogGroupViewModel group)
    {
        var progress = group.LoadProgress;
        if (progress.Phase is not (DashboardLoadPhase.Ready or DashboardLoadPhase.ReadyWithErrors or DashboardLoadPhase.Failed))
            return;

        var paths = group.MemberFiles.Where(member => !member.HasPathResolutionError)
            .Select(member => member.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tabs = _host.Tabs.Where(tab => tab.ScopeDashboardId == group.Id && paths.Contains(tab.FilePath)).ToArray();
        var ready = tabs.Count(tab => tab.IsIndexReady);
        var failed = tabs.Count(tab => tab.HasLoadError);
        PublishProgress(group, new DashboardLoadProgress(progress.Revision, GetTerminalPhase(ready, failed),
            paths.Count, ready, ready + failed, failed));
    }

    private static DashboardLoadPhase GetTerminalPhase(int ready, int failed)
        => ready == 0 ? DashboardLoadPhase.Failed : failed > 0 ? DashboardLoadPhase.ReadyWithErrors : DashboardLoadPhase.Ready;

    private void PublishProgress(LogGroupViewModel group, DashboardLoadProgress progress)
    {
        group.SetLoadProgress(progress);
        _host.NotifyDashboardLoadStateChanged();
        if (_host.ActiveDashboardId == group.Id)
        {
            var tabProgress = _host.SelectedTab?.LoadingProgressText;
            _host.DashboardLoadingStatusText = progress.IsLoading && tabProgress != null
                ? group.DashboardLoadStatus + $" — {tabProgress}"
                : group.DashboardLoadStatus;
        }
    }

    private void UpdateAggregateLoadingState()
    {
        var interactiveDepth = _interactiveLoads.Count;
        // Preserve independent workspace loading leases in the shared depth.
        _host.DashboardLoadDepth += interactiveDepth - _publishedInteractiveLoadDepth;
        _publishedInteractiveLoadDepth = interactiveDepth;
        _host.IsDashboardLoading = _host.DashboardLoadDepth > 0;
    }

    private sealed class DashboardTransition
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PendingCount { get; set; }
        public int PendingExclusiveCount { get; set; }
        public Func<string, bool>? SupersededPath { get; set; }
    }

    private sealed class InteractiveDashboardCycle
    {
        public InteractiveDashboardCycle(LogGroupViewModel group, long revision) => (Group, Revision) = (group, revision);
        public LogGroupViewModel Group { get; }
        public long Revision { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public Func<string, bool>? IsSupersededPath { get; set; }
        public Task Task { get; set; } = Task.CompletedTask;
        public int TargetCount { get; set; }
        public int ReadyCount { get; set; }
        public int SettledCount { get; set; }
        public int FailedCount { get; set; }
        public bool TargetsResolved { get; set; }
        public bool WorkStarted { get; set; }
        public long LastPublication { get; set; }
    }
}
