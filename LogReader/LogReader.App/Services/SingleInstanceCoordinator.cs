namespace LogReader.App.Services;

using System.Security.AccessControl;
using System.Security.Principal;

internal interface IAppInstanceCoordinator
{
    bool TryAcquire();
    Task<bool> TryActivateExistingAsync();
}

internal sealed class SingleInstanceCoordinator(Func<bool> tryRequestActivation, string namePrefix = SingleInstanceCoordinator.MutexNamePrefix)
    : IAppInstanceCoordinator, IDisposable
{
    internal const string MutexNamePrefix = @"Local\LogReader.SingleInstance";
    internal static string MutexName => $"{MutexNamePrefix}.{GetCurrentUser()}";
    private Mutex? _mutex;
    private Mutex? _legacyMutex;
    private InstanceActivationPipe? _pipe;

    public bool TryAcquire()
    {
        if (_mutex != null)
            return true;

        var user = GetCurrentUser();
        var security = new MutexSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));

        // Local scopes the mutex to the session. Its name and ACL also scope it to the user.
        var mutexName = $"{namePrefix}.{user}";
        Mutex mutex;
        bool createdNew;
        try
        {
            mutex = MutexAcl.Create(initiallyOwned: false, mutexName, out createdNew, security);
        }
        catch (UnauthorizedAccessException) when (IsOwnedByUser(mutexName, user))
        {
            // A same-user primary at a higher integrity level may only allow reading its owner.
            return false;
        }

        if (!createdNew)
        {
            mutex.Dispose();
            return false;
        }

        try
        {
            if (!TryClaimLegacyName(user, security))
                return false;

            GetPipe().StartListening(tryRequestActivation);
            _mutex = mutex;
            return true;
        }
        finally
        {
            if (_mutex == null)
                mutex.Dispose();
        }
    }

    public Task<bool> TryActivateExistingAsync() => GetPipe().RequestActivationAsync();

    private InstanceActivationPipe GetPipe() =>
        _pipe ??= new InstanceActivationPipe(namePrefix.Replace('\\', '.'));

    private bool TryClaimLegacyName(SecurityIdentifier user, MutexSecurity security)
    {
        // Keep older releases out of the same user's storage if this session's legacy name is available.
        try
        {
            var legacy = MutexAcl.Create(initiallyOwned: false, namePrefix, out var createdNew, security);
            if (createdNew)
            {
                _legacyMutex = legacy;
                return true;
            }

            using (legacy)
                return legacy.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) != user;
        }
        catch (UnauthorizedAccessException)
        {
            // This name predates user scoping, so an inaccessible handle may belong to another user.
            return !IsOwnedByUser(namePrefix, user);
        }
    }

    private static bool IsOwnedByUser(string name, SecurityIdentifier user)
    {
        try
        {
            if (!MutexAcl.TryOpenExisting(name, MutexRights.ReadPermissions, out var mutex))
                return false;

            using (mutex)
                return mutex.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) == user;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static SecurityIdentifier GetCurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("The current Windows user has no SID.");
    }

    public void Dispose()
    {
        try
        {
            _pipe?.Dispose();
        }
        finally
        {
            _legacyMutex?.Dispose();
            _mutex?.Dispose();
        }
    }
}
