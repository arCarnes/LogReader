namespace LogReader.App.Services;

using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using LogReader.App.ViewModels;
using LogReader.Core;

internal sealed partial class DashboardOpenCoordinator
{
    private static readonly TimeSpan PlaceholderUiBudget = TimeSpan.FromMilliseconds(12);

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

    private Task OpenInteractiveDashboardAsync(LogGroupViewModel group, string? requestedFileId)
    {
        // A click during unload/reload must not start work outside that operation's drain.
        if (_dashboardTransitions.TryGetValue(group.Id, out var transition))
            return transition.Completion.Task;
        if (_interactiveLoads.TryGetValue(group.Id, out var existing))
        {
            if (requestedFileId != null)
                RequestInteractiveMember(existing, requestedFileId);
            return existing.Task;
        }
        if (group.LoadProgress.Phase is DashboardLoadPhase.Ready or DashboardLoadPhase.ReadyWithErrors or DashboardLoadPhase.Failed)
        {
            var paths = group.MemberFiles.Select(member => member.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var indexed = _host.Tabs.Where(tab => tab.ScopeDashboardId == group.Id && IsReady(tab))
                .Select(tab => tab.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var failed = _host.Tabs.Where(tab => tab.ScopeDashboardId == group.Id && IsFailed(tab))
                .Select(tab => tab.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (paths.Length == group.LoadProgress.Total && paths.All(path => indexed.Contains(path) || failed.Contains(path)) &&
                paths.Count(indexed.Contains) == group.LoadProgress.Ready && paths.Count(failed.Contains) == group.LoadProgress.Failed)
            {
                if (paths.Length == 0)
                    _host.ExitDashboardScopeIfCurrentDashboardFinishedEmpty(group.Id);
                return Task.CompletedTask;
            }
        }
        var cycle = new InteractiveDashboardCycle(group, ++_nextInteractiveRevision) { RequestedFileId = requestedFileId };
        _interactiveLoads.Add(group.Id, cycle);
        _interactiveRevisions[group.Id] = cycle.Revision;
        _ = CompleteInteractiveDashboardAsync(cycle);
        return cycle.Task;
    }

    private async Task CompleteInteractiveDashboardAsync(InteractiveDashboardCycle cycle)
    {
        try
        {
            await RunInteractiveDashboardAsync(cycle);
            cycle.Completion.TrySetResult();
        }
        catch (Exception ex)
        {
            cycle.Completion.TrySetException(ex);
            _ = cycle.Task.Exception;
        }
    }

    private async Task RunInteractiveDashboardAsync(InteractiveDashboardCycle cycle)
    {
        var ct = cycle.Cancellation.Token;
        var pending = new List<Task>();
        var attempts = new Dictionary<string, InteractivePathAttempt>(StringComparer.OrdinalIgnoreCase);
        var reopens = new Dictionary<string, Task>(StringComparer.OrdinalIgnoreCase);
        var openedFileIds = new HashSet<string>(StringComparer.Ordinal);
        var openedAtUtc = DateTime.UtcNow;
        var batchRecorded = false;
        Dictionary<string, DashboardOpenTarget> targetsByPath = null!;
        var drainedCount = 0;
        var canceled = false;
        ExceptionDispatchInfo? failure = null;
        try
        {
            _host.BeginDashboardLoadCycle(cycle.Group.Id);
            PublishCycle(cycle, force: true);
            ct.ThrowIfCancellationRequested();
            var targets = (await _resolveOpenTargetsAsync(cycle.Group))
                .DistinctBy(target => Path.GetFullPath(target.FilePath), StringComparer.OrdinalIgnoreCase).ToArray();
            ct.ThrowIfCancellationRequested();
            cycle.TargetCount = targets.Length;
            cycle.TargetsResolved = true;
            PublishCycle(cycle, force: true);
            targetsByPath = targets.ToDictionary(target => Path.GetFullPath(target.FilePath), StringComparer.OrdinalIgnoreCase);
            var plan = AdaptiveParallelismPolicy.CreatePlan(AdaptiveParallelismOperation.DashboardLoad,
                targets.Select(target => target.FilePath));
            targets = AdaptiveParallelismScheduler.BuildInterleavedWorkOrder(plan)
                .Select(index => targets[index]).ToArray();
            cycle.StartRequestedPath = StartRequestedPath;
            cycle.ReopenClosedPath = TryReopenPath;
            var requestedPath = GetRequestedPath(cycle, cycle.RequestedFileId);
            if (requestedPath != null && targetsByPath.TryGetValue(requestedPath, out var requested))
                targets = [requested, .. targets.Where(target => !ReferenceEquals(target, requested))];

            try
            {
                var firstPlaceholder = true;
                var uiWorkStarted = Stopwatch.GetTimestamp();
                for (var targetIndex = 0; targetIndex < targets.Length; targetIndex++)
                {
                    ct.ThrowIfCancellationRequested();
                    var target = targets[targetIndex];
                    var path = Path.GetFullPath(target.FilePath);
                    if (attempts.ContainsKey(path) || !await StartPlaceholder(target).Preparation.Task)
                        continue;

                    // Keep rendering and input responsive when metadata is ready for many tabs at once.
                    if (targetIndex + 1 < targets.Length && (firstPlaceholder || Stopwatch.GetElapsedTime(uiWorkStarted) >= PlaceholderUiBudget))
                    {
                        await _host.YieldDashboardPlaceholderCreationAsync();
                        uiWorkStarted = Stopwatch.GetTimestamp();
                    }
                    firstPlaceholder = false;
                }
            }
            finally
            {
                batchRecorded = true;
                if (openedFileIds.Count > 0)
                    pending.Add(RecordOpensAsync(openedFileIds.ToArray(), openedAtUtc));
            }
            await DrainPendingAsync();
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { canceled = true; }
        catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        finally
        {
            cycle.StartRequestedPath = null;
            cycle.ReopenClosedPath = null;
            try
            {
                try { await DrainPendingAsync(); }
                catch (OperationCanceledException) { canceled = true; }
                catch (Exception ex) { failure ??= ExceptionDispatchInfo.Capture(ex); }

                canceled |= ct.IsCancellationRequested;
                PublishCycle(cycle, terminal: true, canceled: canceled, faulted: failure != null);
                if (!canceled && (cycle.ClosedPaths.Count > 0 || (failure == null && cycle.TargetCount == 0)))
                    _host.ExitDashboardScopeIfCurrentDashboardFinishedEmpty(cycle.Group.Id);
            }
            finally
            {
                if (_interactiveLoads.TryGetValue(cycle.Group.Id, out var current) && ReferenceEquals(current, cycle))
                    _interactiveLoads.Remove(cycle.Group.Id);
                UpdateAggregateLoadingState();
                cycle.Cancellation.Dispose();
            }
        }
        failure?.Throw();

        async Task DrainPendingAsync()
        {
            ExceptionDispatchInfo? drainFailure = null;
            while (drainedCount < pending.Count)
            {
                var outstanding = pending.Skip(drainedCount).ToArray();
                drainedCount = pending.Count;
                try { await Task.WhenAll(outstanding); }
                catch (Exception ex) { drainFailure ??= ExceptionDispatchInfo.Capture(ex); }
            }
            drainFailure?.Throw();
        }

        void StartRequestedPath(string path)
        {
            if (ct.IsCancellationRequested || !targetsByPath.TryGetValue(path, out var target))
                return;
            if (cycle.ClosedPaths.Contains(path))
                _ = TryReopenPath(path);
            else if (!attempts.ContainsKey(path))
                StartPlaceholder(target);
        }

        Task? TryReopenPath(string path)
        {
            if (ct.IsCancellationRequested || !cycle.ClosedPaths.Contains(path) || !targetsByPath.TryGetValue(path, out var target))
                return null;
            if (reopens.TryGetValue(path, out var existing))
                return existing;

            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reopens.Add(path, completion.Task);
            pending.Add(completion.Task);
            _ = CompleteReopenAsync(target, path, completion);
            return completion.Task;
        }

        async Task CompleteReopenAsync(DashboardOpenTarget target, string path, TaskCompletionSource completion)
        {
            try
            {
                if (attempts.TryGetValue(path, out var previous))
                {
                    await previous.Preparation.Task;
                    await previous.LoadCompletion.WaitAsync(ct);
                }
                await WaitForMemberOpenPermissionAsync(cycle.Group.Id, path, ct);
                ct.ThrowIfCancellationRequested();
                cycle.ClosedPaths.Remove(path);
                reopens.Remove(path);
                if (cycle.FinishedPaths.Remove(path))
                    cycle.SettledCount--;
                var attempt = StartPlaceholder(target);
                await attempt.Preparation.Task;
                await attempt.LoadCompletion;
                completion.TrySetResult();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The dashboard owns this cancellation. A direct-open caller can still follow a rollover.
                completion.TrySetResult();
            }
            catch (Exception ex) { completion.TrySetException(ex); }
            finally
            {
                if (reopens.GetValueOrDefault(path) == completion.Task)
                    reopens.Remove(path);
            }
        }

        InteractivePathAttempt StartPlaceholder(DashboardOpenTarget target)
        {
            var path = Path.GetFullPath(target.FilePath);
            // Register admission before publishing a tab, which can run selection callbacks synchronously.
            var attempt = new InteractivePathAttempt();
            attempts[path] = attempt;
            pending.Add(attempt.Preparation.Task);
            _ = PrepareAsync();
            return attempt;

            async Task PrepareAsync()
            {
                try
                {
                    attempt.Preparation.TrySetResult(await PreparePlaceholderAsync(target, path, attempt));
                }
                catch (Exception ex)
                {
                    if (ex is not OperationCanceledException)
                        SettleFile(path, succeeded: false);
                    attempt.Preparation.TrySetException(ex);
                }
            }
        }

        async Task<bool> PreparePlaceholderAsync(DashboardOpenTarget target, string path, InteractivePathAttempt attempt)
        {
            if (cycle.ClosedPaths.Contains(path))
            {
                SettleFile(path, succeeded: false, failed: false);
                return false;
            }
            if (TryGetMemberOpenTask(cycle.Group.Id, path, out var memberOpen))
            {
                attempt.LoadCompletion = FinishMemberOpenAsync(target.FilePath, path, memberOpen);
                pending.Add(attempt.LoadCompletion);
                return false;
            }
            var existing = _host.FindTabInScope(target.FilePath, cycle.Group.Id);
            if (existing != null)
            {
                SettleFile(path, IsReady(existing), IsFailed(existing));
                return false;
            }
            var prepared = await _host.CreateDashboardPlaceholderAsync(target, cycle.Group.Id, ct);
            if (prepared == null)
            {
                SettleFile(path, succeeded: false);
                return false;
            }
            if (cycle.ClosedPaths.Contains(path) || prepared.Tab.IsShutdownOrDisposed)
            {
                prepared.Dispose();
                SettleFile(path, succeeded: false, failed: false);
                return false;
            }
            if (target.CatalogEntry?.Id == prepared.Tab.FileId)
            {
                if (batchRecorded)
                    pending.Add(RecordOpensAsync([prepared.Tab.FileId], DateTime.UtcNow));
                else
                    openedFileIds.Add(prepared.Tab.FileId);
            }
            if (_host.ActiveDashboardId == cycle.Group.Id && _host.SelectedTab?.ScopeDashboardId != cycle.Group.Id)
                _host.EnsureSelectedTabInCurrentScope();
            if (ct.IsCancellationRequested)
            {
                prepared.Dispose();
                ct.ThrowIfCancellationRequested();
            }

            // A rollover replaces the progress cycle while unchanged paths keep their opens.
            memberOpen = OpenDashboardMemberAsync(cycle.Group.Id, path,
                (memberCt, superseded) => FinishFileAsync(prepared, memberCt, superseded), hasPreparedPlaceholder: true);
            attempt.LoadCompletion = FinishMemberOpenAsync(target.FilePath, path, memberOpen, startedByCycle: true);
            pending.Add(attempt.LoadCompletion);
            return true;
        }

        async Task RecordOpensAsync(IReadOnlyCollection<string> fileIds, DateTime openedAt)
        {
            try { await _host.RecordDashboardOpensAsync(fileIds, openedAt); }
            catch (Exception ex)
            {
                Trace.TraceWarning("Could not record dashboard file open times ({0}, HRESULT 0x{1:X8}).", ex.GetType().Name, ex.HResult);
            }
        }

        async Task FinishMemberOpenAsync(string filePath, string path, Task memberOpen, bool startedByCycle = false)
        {
            if (!startedByCycle)
                MarkWorkStarted();
            var succeeded = false;
            try
            {
                await memberOpen.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                succeeded = _host.FindTabInScope(filePath, cycle.Group.Id) is { } tab && IsReady(tab);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (startedByCycle && (cycle.IsSupersededPath == null || cycle.IsSupersededPath(path)))
                    await memberOpen;
                throw;
            }
            finally
            {
                SettleFile(path, succeeded);
            }
        }

        void MarkWorkStarted()
        {
            if (cycle.WorkStarted || ct.IsCancellationRequested)
                return;
            cycle.WorkStarted = true;
            PublishCycle(cycle, force: true);
        }

        void SettleFile(string path, bool succeeded, bool failed = true)
        {
            if (ct.IsCancellationRequested)
                return;
            if (cycle.FinishedPaths.Add(path))
                cycle.SettledCount++;
            if (!cycle.ClosedPaths.Contains(path) && (succeeded || failed))
            {
                cycle.SettledPaths[path] = succeeded;
                if (succeeded) cycle.ReadyCount++;
                else cycle.FailedCount++;
            }
            // A first completed file may be the only progress while another location is stalled.
            PublishCycle(cycle, force: cycle.SettledCount == 1);
        }

        async Task FinishFileAsync(TabWorkspaceService.PreparedTabOpen prepared, CancellationToken memberCt, Func<bool> supersededByRollover)
        {
            var tab = prepared.Tab;
            try
            {
                if (!tab.UsesByteNavigation)
                {
                    // The tab can close without releasing the scheduler lease on a still-running filesystem call.
                    var admittedProbe = tab.ActiveSession.RunInteractiveReadAsync(() => _probeFileAsync(prepared.FilePath, memberCt), memberCt);
                    var probe = await DashboardFileProbe.WaitForResultAsync(admittedProbe, memberCt);
                    memberCt.ThrowIfCancellationRequested();
                    if (!probe.IsFound)
                        throw new IOException($"Could not read '{tab.DisplayName}'.");
                }
                MarkWorkStarted();
                await tab.AwaitDashboardLoadAsync(prepared.LoadAsync(), memberCt, supersededByRollover);
                memberCt.ThrowIfCancellationRequested();
                if (tab.IsShutdownOrDisposed)
                    return;
                if (tab.HasLoadError)
                    tab.SetDashboardContentRestoring(false);
                else
                    await _host.CompleteDashboardPlaceholderAsync(prepared, memberCt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                memberCt.ThrowIfCancellationRequested();
                await tab.SetDashboardLoadFailureAsync(ex.Message, memberCt);
            }
            finally { prepared.Dispose(); }
        }
    }

    private void PublishCycle(InteractiveDashboardCycle cycle, bool terminal = false, bool canceled = false,
        bool force = false, bool faulted = false)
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
            : canceled ? DashboardLoadPhase.Canceled
            : GetTerminalPhase(cycle.ReadyCount, cycle.FailedCount, faulted);
        PublishProgress(group, new DashboardLoadProgress(cycle.Revision, phase, cycle.TargetCount,
            cycle.ReadyCount, cycle.SettledCount, cycle.FailedCount));
        if (terminal && !canceled && cycle.ReadyCount > 0 && _host.ActiveDashboardId != group.Id)
            group.DashboardReadyRevision = cycle.Revision;
        UpdateAggregateLoadingState();
    }

    private static bool IsReady(LogTabViewModel tab)
        => tab.IsOpenReady && !tab.IsAutomaticReloadPaused;

    private static bool IsFailed(LogTabViewModel tab)
        => tab.HasLoadError || tab.IsAutomaticReloadPaused;

    internal void RefreshSettledLoadProgress(LogGroupViewModel group)
    {
        if (_interactiveLoads.TryGetValue(group.Id, out var cycle))
        {
            // A member can recover while a different member is still opening.
            var changed = false;
            foreach (var tab in _host.Tabs.Where(tab => tab.ScopeDashboardId == group.Id))
            {
                if (!cycle.SettledPaths.TryGetValue(tab.FilePath, out var wasReady) || wasReady == IsReady(tab))
                    continue;

                cycle.SettledPaths[tab.FilePath] = !wasReady;
                cycle.ReadyCount += wasReady ? -1 : 1;
                cycle.FailedCount += wasReady ? 1 : -1;
                changed = true;
            }
            if (changed)
                PublishCycle(cycle, force: true);
            return;
        }

        var progress = group.LoadProgress;
        if (progress.Phase is not (DashboardLoadPhase.Ready or DashboardLoadPhase.ReadyWithErrors or DashboardLoadPhase.Failed))
            return;

        var paths = group.MemberFiles.Where(member => !member.HasPathResolutionError)
            .Select(member => member.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tabs = _host.Tabs.Where(tab => tab.ScopeDashboardId == group.Id && paths.Contains(tab.FilePath)).ToArray();
        var ready = tabs.Count(IsReady);
        var failed = tabs.Count(IsFailed);
        PublishProgress(group, new DashboardLoadProgress(progress.Revision, GetTerminalPhase(ready, failed),
            paths.Count, ready, ready + failed, failed));
    }

    private static DashboardLoadPhase GetTerminalPhase(int ready, int failed, bool faulted = false)
        => failed == 0 && !faulted ? DashboardLoadPhase.Ready
            : ready == 0 ? DashboardLoadPhase.Failed : DashboardLoadPhase.ReadyWithErrors;

    private void PublishProgress(LogGroupViewModel group, DashboardLoadProgress progress)
    {
        group.SetLoadProgress(progress);
        _host.NotifyDashboardLoadStateChanged();
        if (_host.ActiveDashboardId == group.Id)
            _host.DashboardLoadingStatusText = group.DashboardLoadStatus;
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

    private sealed class InteractivePathAttempt
    {
        public TaskCompletionSource<bool> Preparation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task LoadCompletion { get; set; } = Task.CompletedTask;
    }

    private sealed class InteractiveDashboardCycle
    {
        public InteractiveDashboardCycle(LogGroupViewModel group, long revision) => (Group, Revision) = (group, revision);
        public LogGroupViewModel Group { get; }
        public long Revision { get; }
        public string? RequestedFileId { get; set; }
        public Action<string>? StartRequestedPath { get; set; }
        public Func<string, Task?>? ReopenClosedPath { get; set; }
        public CancellationTokenSource Cancellation { get; } = new();
        public Func<string, bool>? IsSupersededPath { get; set; }
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Task => Completion.Task;
        public int TargetCount { get; set; }
        public int ReadyCount { get; set; }
        public int SettledCount { get; set; }
        public int FailedCount { get; set; }
        public HashSet<string> ClosedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FinishedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool> SettledPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool TargetsResolved { get; set; }
        public bool WorkStarted { get; set; }
        public long LastPublication { get; set; }
    }
}
