namespace LogReader.Tests;

using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using LogReader.App.Services;

public sealed class SingleInstanceCoordinatorTests
{
    [Fact]
    public void TryAcquire_KeepsTheMutexUntilThePrimaryDisposes()
    {
        var mutexName = NewMutexName();
        using var duplicate = new SingleInstanceCoordinator(() => true, mutexName);
        using (var primary = new SingleInstanceCoordinator(() => true, mutexName))
        {
            Assert.True(primary.TryAcquire());
            Assert.False(duplicate.TryAcquire());
        }

        Assert.True(duplicate.TryAcquire());
    }

    [Fact]
    public void TryAcquire_UsesAUserOwnedMutexInTheLocalSession()
    {
        var prefix = NewMutexName();
        using var identity = WindowsIdentity.GetCurrent();
        using var primary = new SingleInstanceCoordinator(() => true, prefix);

        Assert.True(primary.TryAcquire());
        using var scoped = MutexAcl.OpenExisting($"{prefix}.{identity.User}", MutexRights.ReadPermissions);
        Assert.Equal(identity.User, scoped.GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
    }

    [Fact]
    public void TryAcquire_RecognizesTheSameUsersLegacyMutex()
    {
        var prefix = NewMutexName();
        using var identity = WindowsIdentity.GetCurrent();
        var user = Assert.IsType<SecurityIdentifier>(identity.User);
        var security = new MutexSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new MutexAccessRule(user, MutexRights.FullControl, AccessControlType.Allow));
        using var coordinator = new SingleInstanceCoordinator(() => true, prefix);
        using (MutexAcl.Create(initiallyOwned: false, prefix, out var createdNew, security))
        {
            Assert.True(createdNew);
            Assert.False(coordinator.TryAcquire());
        }

        Assert.True(coordinator.TryAcquire());
    }

    [Fact]
    public Task DuplicateRequestsBeforeWindowIsReady_AcknowledgeAndActivateOnceOnDispatcher()
        => WpfTestHost.RunAsync(async () =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var activations = new List<Window>();
            var queue = new WindowActivationQueue(dispatcher, window =>
            {
                dispatcher.VerifyAccess();
                activations.Add(window);
            });
            var mutexName = NewMutexName();
            using var primary = new SingleInstanceCoordinator(queue.TryRequestActivation, mutexName);
            using var duplicate = new SingleInstanceCoordinator(() => true, mutexName);
            Assert.True(primary.TryAcquire());
            Assert.False(duplicate.TryAcquire());

            Assert.True(await duplicate.TryActivateExistingAsync());
            Assert.True(await duplicate.TryActivateExistingAsync());
            Assert.Empty(activations);

            var mainWindow = new Window { ShowActivated = false };
            WpfTestHost.ShowHidden(mainWindow);
            queue.SetWindow(mainWindow);
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Same(mainWindow, Assert.Single(activations));

            Assert.True(await duplicate.TryActivateExistingAsync());
            await Dispatcher.Yield(DispatcherPriority.Background);
            Assert.Equal(new[] { mainWindow, mainWindow }, activations);
        });

    [Fact]
    public Task ClosingWindow_DropsQueuedWorkAndClosesNewRequestsWithoutAcknowledging()
        => WpfTestHost.RunAsync(async cancellationToken =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var queue = new WindowActivationQueue(dispatcher, _ => Assert.Fail("Window activation ran during close."));
            var window = new Window { ShowActivated = false };
            WpfTestHost.ShowHidden(window);
            queue.SetWindow(window);

            Assert.True(queue.TryRequestActivation());
            queue.StopAccepting();

            using var activation = new InstanceActivationPipe($"WeezTail.Tests.{Guid.NewGuid():N}");
            activation.StartListening(queue.TryRequestActivation);
            using var client = new NamedPipeClientStream(".", activation.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var bounds = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounds.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(bounds.Token);
            var message = new byte[] { 1 }; // Activate
            await client.WriteAsync(message, bounds.Token);
            Assert.Equal(0, await client.ReadAsync(message, bounds.Token));
            await WpfTestHost.FlushAsync();
        });

    [Fact]
    public async Task Listener_AcknowledgesNextClientAfterAClientClosesBeforeAccept()
    {
        using var activation = new InstanceActivationPipe($"WeezTail.Tests.{Guid.NewGuid():N}");
        using var server = activation.CreateServer();
        using (var earlyClient = new NamedPipeClientStream(".", activation.PipeName, PipeDirection.InOut))
            await earlyClient.ConnectAsync(10_000);

        var requests = 0;
        using var stop = new CancellationTokenSource();
        var listener = activation.ListenAsync(server, () =>
        {
            Interlocked.Increment(ref requests);
            return true;
        }, stop.Token);
        try
        {
            Assert.True(await activation.RequestActivationAsync());
            Assert.Equal(1, Volatile.Read(ref requests));
        }
        finally
        {
            stop.Cancel();
            await listener.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task RequestWithoutAcknowledgement_ExpiresAtTheTwoSecondDeadline()
    {
        var clock = new DeadlineClock();
        using var activation = new InstanceActivationPipe($"WeezTail.Tests.{Guid.NewGuid():N}", clock);
        using var server = activation.CreateServer();
        using var bounds = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var request = activation.RequestActivationAsync();
        try
        {
            await server.WaitForConnectionAsync(bounds.Token);
            Assert.Equal(1, await server.ReadAsync(new byte[1], bounds.Token));
            Assert.Equal(TimeSpan.FromSeconds(2), clock.DueTime);
            Assert.False(request.IsCompleted);

            clock.Expire();
            Assert.False(await request.WaitAsync(bounds.Token));
        }
        finally
        {
            clock.Expire();
            await request.WaitAsync(bounds.Token);
        }
    }

    private static string NewMutexName() => $@"Local\LogReader.SingleInstance.Tests.{Guid.NewGuid():N}";

    private sealed class DeadlineClock : TimeProvider
    {
        private Action? _expire;
        public TimeSpan DueTime { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            DueTime = dueTime;
            _expire = () => callback(state);
            return new OneShotTimer();
        }

        public void Expire() => Interlocked.Exchange(ref _expire, null)?.Invoke();

        private sealed class OneShotTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
