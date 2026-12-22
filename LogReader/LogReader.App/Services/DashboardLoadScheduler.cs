namespace LogReader.App.Services;

using System.IO;
using LogReader.Core;
using LogReader.Core.Models;

/// <summary>Shared admission for UI previews and index quanta across dashboard scopes.</summary>
internal sealed class DashboardLoadScheduler : IDisposable
{
    internal const string AdHocScope = "";
    private const int GlobalLimit = 24;
    // Keep local work moving between its probe, encoding, and index admissions even when UNC reads stall.
    private const int UncLimit = GlobalLimit - 1;
    private readonly object _gate = new();
    private readonly List<Work> _pending = new();
    private readonly Dictionary<string, int> _activeGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _scopeOrder = new(StringComparer.Ordinal);
    private long _nextOrder;
    private int _active;
    private int _activeUnc;
    private bool _backgroundLocalActive;
    private bool _backgroundUncActive;
    private bool _disposed;
    private string? _foreground;

    public void BeginCycle(string dashboardId)
    {
        lock (_gate)
            _scopeOrder[dashboardId] = ++_nextOrder;
    }

    public void SetForeground(string? dashboardId)
    {
        lock (_gate)
        {
            _foreground = dashboardId;
            Drain();
        }
    }

    internal static bool IsFixedLocalPath(string path, Func<string, DriveType>? getDriveType = null)
    {
        var (kind, root, _) = AdaptiveParallelismPolicy.GetTopology(path);
        if (kind != ParallelismGroupKind.LocalRoot)
            return false;

        try
        {
            return (getDriveType?.Invoke(root) ?? new DriveInfo(root).DriveType) == DriveType.Fixed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async Task<Lease> AcquireAsync(string path, Func<IReadOnlyList<string>> scopes, bool preview, CancellationToken ct,
        bool allowLargeLocalReads = false)
    {
        ct.ThrowIfCancellationRequested();
        // A single request still uses the full four-worker UNC policy, independently of batch size.
        var plan = AdaptiveParallelismPolicy.CreatePlan(AdaptiveParallelismOperation.DashboardLoad, [path, path, path, path]);
        var work = new Work(plan.Groups, scopes, preview, ct, allowLargeLocalReads);
        using var waiting = work.Diagnostics?.StartWork("dashboardAdmissionWait");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            work.Order = ++_nextOrder;
            foreach (var scope in scopes())
                _scopeOrder.TryAdd(scope, work.Order);
            _pending.Add(work);
            work.Registration = ct.Register(() => Cancel(work));
            Drain();
        }
        try
        {
            return await work.Completion.Task.ConfigureAwait(false);
        }
        catch
        {
            work.Registration.Dispose();
            throw;
        }
    }

    private bool IsForeground(Work work) => _foreground != null && work.Scopes().Contains(_foreground, StringComparer.Ordinal);
    private int Priority(Work work) => IsForeground(work) ? work.Preview ? 0 : 1 : 2;
    private long ScopeOrder(Work work) => work.Scopes().Select(scope => _scopeOrder.GetValueOrDefault(scope, work.Order))
        .DefaultIfEmpty(work.Order).Min();

    private void Drain()
    {
        if (_disposed)
            return;
        while (_active < GlobalLimit)
        {
            var work = _pending.Where(item => !item.Token.IsCancellationRequested)
                .OrderBy(Priority).ThenBy(ScopeOrder).ThenBy(item => item.Order)
                .FirstOrDefault(item => (Priority(item) < 2 || !IsBackgroundLaneActive(item)) &&
                    !IsAtUncLimit(item) && HasGroupCapacity(item));
            if (work == null)
                return;
            // Choose the highest-priority eligible request. Releasing a permit on a blocked
            // preview's host will reconsider it before any index can take that permit.
            _pending.Remove(work);
            _active++;
            if (work.UsesUnc) _activeUnc++;
            var background = !IsForeground(work);
            if (background) SetBackgroundLaneActive(work, true);
            foreach (var group in work.Groups)
                _activeGroups[group.Key] = _activeGroups.GetValueOrDefault(group.Key) + 1;
            work.Completion.TrySetResult(new Lease(this, work, background));
        }
    }

    private void Cancel(Work work)
    {
        lock (_gate)
        {
            if (_pending.Remove(work))
                work.Completion.TrySetCanceled(work.Token);
            Drain();
        }
    }

    private void Release(Work work, bool background)
    {
        lock (_gate)
        {
            _active--;
            if (work.UsesUnc) _activeUnc--;
            if (background) SetBackgroundLaneActive(work, false);
            foreach (var group in work.Groups)
                _activeGroups[group.Key]--;
            Drain();
        }
        work.Registration.Dispose();
    }

    private bool ShouldYield(Work work, bool admittedInBackground)
    {
        lock (_gate)
            return _disposed || work.Token.IsCancellationRequested ||
                !work.Preview && (IsForeground(work)
                    ? HasBlockedForegroundWork(work, previewsOnly: true)
                    : !admittedInBackground || HasBlockedForegroundWork(work, previewsOnly: false));
    }

    private bool IsAtUncLimit(Work work) => work.UsesUnc && _activeUnc >= UncLimit;

    private bool CanReadLargeBlocks(Work work)
    {
        if (work.LargeReadGroupKey is not { } group || work.Preview)
            return false;

        lock (_gate)
            return !_disposed && !work.Token.IsCancellationRequested && _activeGroups.GetValueOrDefault(group) == 1 &&
                _pending.All(waiter => waiter.Token.IsCancellationRequested);
    }

    private bool IsBackgroundLaneActive(Work work) => work.UsesUnc ? _backgroundUncActive : _backgroundLocalActive;

    private void SetBackgroundLaneActive(Work work, bool active)
    {
        if (work.UsesUnc)
            _backgroundUncActive = active;
        else
            _backgroundLocalActive = active;
    }

    private bool HasGroupCapacity(Work work)
        => work.Groups.All(group => _activeGroups.GetValueOrDefault(group.Key) < group.Limit);

    private bool HasBlockedForegroundWork(Work active, bool previewsOnly)
        => _pending.Any(waiter => !waiter.Token.IsCancellationRequested && IsForeground(waiter) &&
            (!previewsOnly || waiter.Preview) &&
            ((IsAtUncLimit(waiter) ? active.UsesUnc : _active >= GlobalLimit) && HasGroupCapacity(waiter) ||
                waiter.Groups.Any(group => _activeGroups.GetValueOrDefault(group.Key) >= group.Limit &&
                    active.Groups.Any(held => held.Key == group.Key))));

    public void Dispose()
    {
        Work[] pending;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            pending = _pending.ToArray();
            _pending.Clear();
            foreach (var work in pending) work.Completion.TrySetCanceled();
        }
        foreach (var work in pending) work.Registration.Dispose();
    }

    internal sealed class Work
    {
        public Work(IReadOnlyList<ParallelismGroupPlan> groups, Func<IReadOnlyList<string>> scopes, bool preview,
            CancellationToken token, bool allowLargeLocalReads)
        {
            (Groups, Scopes, Preview, Token) = (groups, scopes, preview, token);
            UncHostKey = groups.FirstOrDefault(group => group.Kind == ParallelismGroupKind.UncHost)?.Key;
            LargeReadGroupKey = UncHostKey;
            if (allowLargeLocalReads && LargeReadGroupKey == null)
                LargeReadGroupKey = groups.FirstOrDefault(group => group.Kind == ParallelismGroupKind.LocalRoot)?.Key;
        }
        public IReadOnlyList<ParallelismGroupPlan> Groups { get; }
        public Func<IReadOnlyList<string>> Scopes { get; }
        public bool Preview { get; }
        public string? UncHostKey { get; }
        public string? LargeReadGroupKey { get; }
        public bool UsesUnc => UncHostKey != null;
        public CancellationToken Token { get; }
        public long Order { get; set; }
        public CancellationTokenRegistration Registration { get; set; }
        public TaskCompletionSource<Lease> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal BaselineIoDiagnostics? Diagnostics { get; } = BaselineIoDiagnostics.Current;
    }

    internal sealed class Lease : IDisposable
    {
        private DashboardLoadScheduler? _owner;
        private readonly Work _work;
        private readonly bool _background;
        private readonly IDisposable? _admitted;
        internal Lease(DashboardLoadScheduler owner, Work work, bool background)
        {
            (_owner, _work, _background) = (owner, work, background);
            _admitted = work.Diagnostics?.StartWork("dashboardAdmitted");
        }
        public bool ShouldYield() => _owner?.ShouldYield(_work, _background) ?? true;
        internal bool CanReadLargeBlocks() => _owner?.CanReadLargeBlocks(_work) == true;
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner == null)
                return;
            _admitted?.Dispose();
            owner.Release(_work, _background);
        }
    }
}
