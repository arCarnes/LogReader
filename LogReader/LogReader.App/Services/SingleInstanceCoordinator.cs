namespace LogReader.App.Services;

internal interface IAppInstanceCoordinator
{
    bool TryAcquire();
    Task<bool> TryActivateExistingAsync();
}

internal sealed class SingleInstanceCoordinator(Func<bool> tryRequestActivation, string mutexName = SingleInstanceCoordinator.MutexName)
    : IAppInstanceCoordinator, IDisposable
{
    internal const string MutexName = @"Local\LogReader.SingleInstance";
    private Mutex? _mutex;
    private InstanceActivationPipe? _pipe;

    public bool TryAcquire()
    {
        if (_mutex != null)
            return true;

        // The named object's lifetime marks the primary instance. Nobody waits on it.
        var mutex = new Mutex(initiallyOwned: false, mutexName, out var createdNew);
        if (!createdNew)
        {
            mutex.Dispose();
            return false;
        }

        _mutex = mutex;
        GetPipe().StartListening(tryRequestActivation);
        return true;
    }

    public Task<bool> TryActivateExistingAsync() => GetPipe().RequestActivationAsync();

    private InstanceActivationPipe GetPipe() =>
        _pipe ??= new InstanceActivationPipe(mutexName.Replace('\\', '.'));

    public void Dispose()
    {
        try
        {
            _pipe?.Dispose();
        }
        finally
        {
            _mutex?.Dispose();
        }
    }
}
