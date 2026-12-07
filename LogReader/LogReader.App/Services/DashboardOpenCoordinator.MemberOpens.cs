namespace LogReader.App.Services;

using System.IO;

internal sealed partial class DashboardOpenCoordinator
{
    private readonly Dictionary<string, Dictionary<string, DashboardMemberOpen>> _memberOpens = new(StringComparer.Ordinal);

    public async Task<bool> WaitForMemberOpenPermissionAsync(string dashboardId, string filePath, CancellationToken ct)
    {
        var path = Path.GetFullPath(filePath);
        var transitionRevision = GetDashboardTransitionRevision(dashboardId);
        var waitedForExclusiveTransition = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_dashboardTransitions.TryGetValue(dashboardId, out var transition) &&
                transition.SupersededPath?.Invoke(path) != false)
            {
                waitedForExclusiveTransition |= transition.PendingExclusiveCount > 0;
                await transition.Completion.Task.WaitAsync(ct);
                continue;
            }
            var existing = _memberOpens.GetValueOrDefault(dashboardId)?.GetValueOrDefault(path);
            if (existing?.Cancellation.IsCancellationRequested != true)
                return waitedForExclusiveTransition || GetDashboardTransitionRevision(dashboardId) != transitionRevision;
            await existing.Completion.Task.WaitAsync(ct);
        }
    }

    public void CancelClosedTabOpen(string dashboardId, string filePath)
    {
        var path = Path.GetFullPath(filePath);
        if (_interactiveLoads.TryGetValue(dashboardId, out var cycle) && cycle.ClosedPaths.Add(path) &&
            cycle.SettledPaths.Remove(path, out var ready))
        {
            if (ready) cycle.ReadyCount--;
            else cycle.FailedCount--;
            PublishCycle(cycle, force: true);
        }
        _memberOpens.GetValueOrDefault(dashboardId)?.GetValueOrDefault(path)?.Cancellation.Cancel();
    }

    public bool TryGetInteractiveDashboardLoadTask(string dashboardId, out Task task)
    {
        task = _interactiveLoads.GetValueOrDefault(dashboardId)?.Task ?? Task.CompletedTask;
        return _interactiveLoads.ContainsKey(dashboardId);
    }

    public Task OpenDashboardMemberAsync(string dashboardId, string filePath, Func<CancellationToken, Func<bool>, Task> openAsync,
        bool hasPreparedPlaceholder = false)
    {
        var path = Path.GetFullPath(filePath);
        if (_dashboardTransitions.TryGetValue(dashboardId, out var transition) &&
            transition.SupersededPath?.Invoke(path) != false)
            return transition.Completion.Task;
        if (!_memberOpens.TryGetValue(dashboardId, out var requests))
            _memberOpens.Add(dashboardId, requests = new(StringComparer.OrdinalIgnoreCase));
        if (requests.TryGetValue(path, out var existing))
        {
            // A standalone open can use a placeholder that the dashboard already published.
            return !hasPreparedPlaceholder && existing.HasPreparedPlaceholder && _host.FindTabInScope(path, dashboardId) != null
                ? Task.CompletedTask
                : existing.Completion.Task;
        }

        var request = new DashboardMemberOpen(hasPreparedPlaceholder);
        requests.Add(path, request);
        _ = RunMemberOpenAsync();
        return request.Completion.Task;

        async Task RunMemberOpenAsync()
        {
            Exception? error = null;
            try
            {
                await openAsync(request.Cancellation.Token, () => request.SupersededByRollover);
                if (!hasPreparedPlaceholder && !request.Cancellation.IsCancellationRequested &&
                    _host.Groups.FirstOrDefault(group => group.Id == dashboardId) is { } group)
                    RefreshSettledLoadProgress(group);
            }
            catch (OperationCanceledException) when (request.Cancellation.IsCancellationRequested) { }
            catch (Exception ex) { error = ex; }
            finally
            {
                requests.Remove(path);
                if (requests.Count == 0)
                    _memberOpens.Remove(dashboardId);
                request.Cancellation.Dispose();
            }

            if (error != null)
            {
                request.Completion.TrySetException(error);
                // A canceled cycle can stop waiting before a preserved open settles.
                _ = request.Completion.Task.Exception;
            }
            else request.Completion.TrySetResult();
        }
    }

    internal bool TryGetMemberOpenTask(string dashboardId, string filePath, out Task task)
    {
        var request = _memberOpens.GetValueOrDefault(dashboardId)?.GetValueOrDefault(Path.GetFullPath(filePath));
        task = request?.Completion.Task ?? Task.CompletedTask;
        return request != null;
    }

    private IEnumerable<Task> GetMemberOpenTasks(string? dashboardId = null, Func<string, bool>? cancelMemberPath = null)
        => _memberOpens.Where(entry => dashboardId == null || entry.Key == dashboardId)
            .SelectMany(entry => entry.Value)
            .Where(entry => cancelMemberPath == null || cancelMemberPath(entry.Key))
            .Select(entry => entry.Value.Completion.Task);

    private void CancelMemberOpens(string dashboardId, Func<string, bool>? cancelMemberPath = null)
    {
        if (_memberOpens.TryGetValue(dashboardId, out var requests))
            foreach (var (path, request) in requests.ToArray())
                if (cancelMemberPath == null || cancelMemberPath(path))
                {
                    request.SupersededByRollover |= cancelMemberPath != null;
                    request.Cancellation.Cancel();
                }
    }

    private sealed class DashboardMemberOpen(bool hasPreparedPlaceholder)
    {
        public bool HasPreparedPlaceholder { get; } = hasPreparedPlaceholder;
        public volatile bool SupersededByRollover;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
