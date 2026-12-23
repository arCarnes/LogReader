namespace LogReader.App.Services;

using LogReader.App.ViewModels;

internal sealed partial class LogViewportService
{
    private readonly LogTabViewModel _owner;
    private readonly LogFilterSession _filterSession;
    private readonly LogViewportCapacity _capacity;
    private readonly object _navigationGate = new();

    private int _viewportStartLine;
    private int _appliedViewportLineCount;
    private int _requestedViewportLineCount;
    private CancellationTokenSource? _navigationCts;
    private TaskCompletionSource? _navigationCompletion;
    private long _viewportRequestVersion;

    public LogViewportService(LogTabViewModel owner, LogFilterSession filterSession, LogViewportCapacity capacity)
    {
        _owner = owner;
        _filterSession = filterSession;
        _capacity = capacity;
        _appliedViewportLineCount = capacity.LineCount;
        _capacity.Changed += Capacity_Changed;
    }

    public int ViewportLineCount => _capacity.LineCount;

    public int ViewportStartLine => _viewportStartLine;

    public void UpdateViewportLineCount(int count)
    {
        if (_owner.IsShutdownOrDisposed || count <= 0)
            return;

        _capacity.UpdateLineCount(count);
        _ = SynchronizeViewportCapacityAsync();
    }

    public Task<bool> SynchronizeViewportCapacityAsync()
        => _owner.InvokeOnUiAsync<Task<bool>>(SynchronizeViewportCapacityOnUi).Unwrap();

    private Task<bool> SynchronizeViewportCapacityOnUi()
    {
        if (_owner.IsShutdownOrDisposed || !_owner.IsVisible)
            return Task.FromResult(false);

        // Layout during a tab switch must not supersede an explicit navigation
        // read. Reconcile the latest capacity after that navigation settles.
        Task? navigationCompletion;
        lock (_navigationGate)
            navigationCompletion = _navigationCompletion?.Task;
        if (navigationCompletion != null)
            return SynchronizeViewportCapacityAfterNavigationAsync(navigationCompletion);

        if (_owner.UsesByteNavigation)
            return _byteWindow == null || Volatile.Read(ref _appliedViewportLineCount) != ViewportLineCount
                ? _owner.RefreshVisibleByteViewportAsync()
                : Task.FromResult(false);

        return SynchronizeIndexedViewportCapacity();
    }

    private async Task<bool> SynchronizeViewportCapacityAfterNavigationAsync(Task navigationCompletion)
    {
        await navigationCompletion.ConfigureAwait(false);
        return await SynchronizeViewportCapacityAsync().ConfigureAwait(false);
    }

    public Task<bool> RefreshViewportAsync()
        => _owner.IsShutdownOrDisposed
            ? Task.FromResult(false)
            : _owner.UsesByteNavigation
                ? _owner.InvokeOnUiAsync<Task<bool>>(() => _owner.RefreshVisibleByteViewportAsync()).Unwrap()
                : LoadViewportAsync(_viewportStartLine, ViewportLineCount);

    public void Dispose()
    {
        _capacity.Changed -= Capacity_Changed;
        CancelPendingNavigation();
    }

    public void CancelPendingNavigation()
    {
        lock (_navigationGate)
        {
            var navigationCts = _navigationCts;
            _navigationCts = null;
            _navigationCompletion?.TrySetResult();
            _navigationCompletion = null;
            navigationCts?.Cancel();
        }
    }

    internal void DeferViewportUpdates()
    {
        BeginViewportRequest();
        CancelPendingNavigation();
    }

    internal async Task WaitForPendingNavigationAsync()
    {
        while (true)
        {
            Task? completion;
            lock (_navigationGate)
                completion = _navigationCompletion?.Task;
            if (completion == null)
                return;
            await completion.ConfigureAwait(false);
        }
    }

    private void SetScrollPosition(int value)
        => _owner.ScrollPosition = value;

    private long BeginViewportRequest()
        => Interlocked.Increment(ref _viewportRequestVersion);

    private CancellationTokenSource BeginNavigation()
    {
        var navigationCts = new CancellationTokenSource();
        lock (_navigationGate)
        {
            var previousNavigationCts = _navigationCts;
            _navigationCts = navigationCts;
            _navigationCompletion?.TrySetResult();
            _navigationCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previousNavigationCts?.Cancel();
        }

        return navigationCts;
    }

    private void CompleteNavigation(CancellationTokenSource navigationCts)
    {
        lock (_navigationGate)
        {
            if (ReferenceEquals(_navigationCts, navigationCts))
            {
                _navigationCts = null;
                _navigationCompletion?.TrySetResult();
                _navigationCompletion = null;
            }
        }

        navigationCts.Dispose();
    }

    private void Capacity_Changed(object? sender, EventArgs e)
        => _owner.RaiseViewportPropertiesChanged();

    private bool IsCurrentViewportRequest(long requestVersion)
        => Volatile.Read(ref _viewportRequestVersion) == requestVersion;
}
