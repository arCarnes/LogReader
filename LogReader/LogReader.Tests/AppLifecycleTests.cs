namespace LogReader.Tests;

using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using LogReader.App;
using LogReader.App.Services;
using LogReader.Core;
using LogReader.App.ViewModels;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

[Collection(nameof(ExclusiveTestCollection))]
public class AppLifecycleTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        "WeezTailAppLifecycleTests_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly IDisposable _appPathsScope;

    public AppLifecycleTests()
    {
        _appPathsScope = AppPaths.BeginTestScope(rootPath: _testRoot);
    }

    public void Dispose()
    {
        _appPathsScope.Dispose();

        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, true);
        }
    }

    private sealed class TrackingTailService : IFileTailService
    {
        public int DisposeCount { get; private set; }
        public int StopAllCount { get; private set; }

#pragma warning disable CS0067 // Event is never used
        public event EventHandler<TailEventArgs>? LinesAppended;
        public event EventHandler<FileRotatedEventArgs>? FileRotated;
        public event EventHandler<FileAvailabilityChangedEventArgs>? FileAvailabilityChanged;
        public event EventHandler<TailErrorEventArgs>? TailError;
#pragma warning restore CS0067

        public void StartTailing(string filePath, FileEncoding encoding, int pollingIntervalMs = 250) { }
        public void StopTailing(string filePath) { }
        public void StopAll() => StopAllCount++;
        public void Dispose() => DisposeCount++;
    }

    private sealed class StubStartupStorageCoordinator : IStartupStorageCoordinator
    {
        public StartupStorageResult Result { get; set; } = StartupStorageResult.Ready;
        public Action? OnEnsureStorageReady { get; set; }

        public int CallCount { get; private set; }

        public StartupStorageResult EnsureStorageReady()
        {
            CallCount++;
            OnEnsureStorageReady?.Invoke();
            return Result;
        }
    }

    private sealed class StubBootstrapper : IAppBootstrapper
    {
        public Func<bool, Task<AppComposition>> OnCreateInitializedAsync { get; set; }
            = static _ => Task.FromException<AppComposition>(new InvalidOperationException("Bootstrapper not configured."));

        public int CallCount { get; private set; }

        public Task<AppComposition> CreateInitializedAsync(bool enableLifecycleTimer = true)
        {
            CallCount++;
            return OnCreateInitializedAsync(enableLifecycleTimer);
        }
    }

    private sealed class FixedCompositionBuilder(AppComposition composition) : IAppCompositionBuilder
    {
        public AppComposition Build(bool enableLifecycleTimer = true) => composition;
    }

    private sealed class StubPersistedStateRecoveryCoordinator : IPersistedStateRecoveryCoordinator
    {
        public PersistedStateRecoveryResult Result { get; set; } = new(
            "dashboard view",
            @"C:\logs\loggroups.json",
            @"C:\logs\loggroups.corrupt-20260324-120000000.json",
            @"C:\logs\loggroups.corrupt-20260324-120000000.json.note.txt",
            "The saved dashboard view contains invalid topology.");

        public int CallCount { get; private set; }

        public PersistedStateRecoveryException? LastException { get; private set; }

        public PersistedStateRecoveryResult Recover(PersistedStateRecoveryException exception)
        {
            CallCount++;
            LastException = exception;
            return Result;
        }
    }

    private sealed class StubAppInstanceCoordinator : IAppInstanceCoordinator
    {
        public bool TryAcquireResult { get; set; } = true;
        public bool ActivationAcknowledged { get; set; }

        public Task<bool> TryActivateExistingAsync() => Task.FromResult(ActivationAcknowledged);

        public int CallCount { get; private set; }

        public bool TryAcquire()
        {
            CallCount++;
            return TryAcquireResult;
        }
    }

    private sealed class StubStartupShutdownModeCoordinator : IStartupShutdownModeCoordinator
    {
        public ShutdownMode CurrentShutdownMode { get; private set; } = ShutdownMode.OnMainWindowClose;

        public int EnterCallCount { get; private set; }

        public int RestoreCallCount { get; private set; }

        public void EnterStartup()
        {
            EnterCallCount++;
            CurrentShutdownMode = ShutdownMode.OnExplicitShutdown;
        }

        public void RestoreNormalMode()
        {
            RestoreCallCount++;
            CurrentShutdownMode = ShutdownMode.OnMainWindowClose;
        }
    }

    private sealed class StubAppWindow : IAppWindow
    {
        public Window? Window => null;

        public int ShowCallCount { get; private set; }

        public int CloseCallCount { get; private set; }

        public Exception? ShowException { get; set; }

        public event CancelEventHandler? Closing;

        public event EventHandler? ContentRendered;

        public void Show()
        {
            ShowCallCount++;
            if (ShowException != null)
                throw ShowException;
        }

        public void Close() => CloseCallCount++;

        public void RaiseClosing() => Closing?.Invoke(this, new CancelEventArgs());

        public void RaiseContentRendered() => ContentRendered?.Invoke(this, EventArgs.Empty);
    }

    private sealed class StubAppWindowFactory : IAppWindowFactory
    {
        public StubAppWindow Window { get; set; } = new();

        public int CreateCallCount { get; private set; }

        public MainViewModel? LastViewModel { get; private set; }

        public IAppWindow Create(MainViewModel viewModel)
        {
            CreateCallCount++;
            LastViewModel = viewModel;
            return Window;
        }
    }

    private static MainViewModel CreateViewModel(IFileTailService? tailService = null, ILogGroupRepository? groupRepo = null)
    {
        return TestMainViewModelFactory.Create(
            new StubLogFileRepository(),
            groupRepo ?? new StubLogGroupRepository(),
            new StubSettingsRepository(),
            new StubLogReaderService(),
            new StubSearchService(),
            tailService ?? new StubFileTailService(),
            new FileEncodingDetectionService(),
            enableLifecycleTimer: false);
    }

    [Fact]
    public async Task CleanupFailedStartup_DisposesViewModelAndTailService()
    {
        var groupRepo = new StubLogGroupRepository();
        var tailService = new TrackingTailService();
        var vm = CreateViewModel(tailService: tailService, groupRepo: groupRepo);
        await vm.InitializeAsync();
        await vm.CreateGroupCommand.ExecuteAsync(null);
        var group = vm.Groups[0];

        Assert.Equal(1, TestHelpers.GetPropertyChangedSubscriberCount(group));

        App.CleanupFailedStartup((Window?)null, vm, tailService);

        Assert.Equal(0, TestHelpers.GetPropertyChangedSubscriberCount(group));
        Assert.Equal(1, tailService.DisposeCount);
    }

    [Fact]
    public async Task StartupRunner_WhenStartupSucceeds_ReturnsCompositionWithoutCreatingWindow()
    {
        var storageCoordinator = new StubStartupStorageCoordinator();
        var tailService = new TrackingTailService();
        var mainViewModel = CreateViewModel(tailService: tailService);
        await mainViewModel.InitializeAsync();
        var bootstrapper = new StubBootstrapper
        {
            OnCreateInitializedAsync = enableLifecycleTimer =>
            {
                Assert.True(enableLifecycleTimer);
                return Task.FromResult(new AppComposition(mainViewModel, tailService));
            }
        };
        var messageBoxService = new StubMessageBoxService();
        var appInstanceCoordinator = new StubAppInstanceCoordinator();
        var cleanupCallCount = 0;
        var result = await new AppStartupRunner(
            storageCoordinator,
            bootstrapper,
            messageBoxService,
            () => cleanupCallCount++,
            App.BuildStartupFailureMessage,
            appInstanceCoordinator: appInstanceCoordinator).RunAsync();

        Assert.Equal(AppStartupStatus.Started, result.Status);
        Assert.Same(mainViewModel, result.MainViewModel);
        Assert.Same(tailService, result.TailService);
        Assert.Equal(1, appInstanceCoordinator.CallCount);
        Assert.Equal(1, storageCoordinator.CallCount);
        Assert.Equal(1, bootstrapper.CallCount);
        Assert.Equal(0, cleanupCallCount);
        Assert.Null(messageBoxService.LastMessage);
    }

    [Fact]
    public async Task StartupRunner_WhenStorageSetupCanceled_SkipsBootstrapAndReturnsCanceled()
    {
        var storageCoordinator = new StubStartupStorageCoordinator
        {
            Result = StartupStorageResult.Canceled
        };
        var bootstrapper = new StubBootstrapper();
        var appInstanceCoordinator = new StubAppInstanceCoordinator();

        var result = await new AppStartupRunner(
            storageCoordinator,
            bootstrapper,
            new StubMessageBoxService(),
            () => throw new InvalidOperationException("Cleanup should not run."),
            App.BuildStartupFailureMessage,
            appInstanceCoordinator: appInstanceCoordinator).RunAsync();

        Assert.Equal(AppStartupStatus.Canceled, result.Status);
        Assert.Equal(1, appInstanceCoordinator.CallCount);
        Assert.Equal(1, storageCoordinator.CallCount);
        Assert.Equal(0, bootstrapper.CallCount);
        Assert.Null(result.MainViewModel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupRunner_WhenAnotherInstanceIsRunning_ShowsMessageOnlyWithoutAcknowledgement(
        bool activationAcknowledged)
    {
        var storageCoordinator = new StubStartupStorageCoordinator();
        var bootstrapper = new StubBootstrapper();
        var messageBoxService = new StubMessageBoxService();
        var appInstanceCoordinator = new StubAppInstanceCoordinator
        {
            TryAcquireResult = false,
            ActivationAcknowledged = activationAcknowledged
        };

        var result = await new AppStartupRunner(
            storageCoordinator,
            bootstrapper,
            messageBoxService,
            () => throw new InvalidOperationException("Cleanup should not run."),
            App.BuildStartupFailureMessage,
            appInstanceCoordinator: appInstanceCoordinator).RunAsync();

        Assert.Equal(AppStartupStatus.Canceled, result.Status);
        Assert.Equal(1, appInstanceCoordinator.CallCount);
        Assert.Equal(0, storageCoordinator.CallCount);
        Assert.Equal(0, bootstrapper.CallCount);
        Assert.Equal(activationAcknowledged ? null : "WeezTail Already Running", messageBoxService.LastCaption);
    }

    [Fact]
    public async Task StartupRunner_AcknowledgesRepeatLaunchDuringStorageSetup()
    {
        var mutexName = $@"Local\LogReader.SingleInstance.Tests.{Guid.NewGuid():N}";
        var requests = 0;
        using var primary = new SingleInstanceCoordinator(() =>
        {
            Interlocked.Increment(ref requests);
            return true;
        }, mutexName);
        using var duplicate = new SingleInstanceCoordinator(() => true, mutexName);
        var storage = new StubStartupStorageCoordinator
        {
            Result = StartupStorageResult.Canceled,
            OnEnsureStorageReady = () =>
            {
                Assert.False(duplicate.TryAcquire());
                Assert.True(duplicate.TryActivateExistingAsync().GetAwaiter().GetResult());
            }
        };

        var messages = new StubMessageBoxService();
        var result = await new AppStartupRunner(
            storage,
            new StubBootstrapper(),
            messages,
            () => throw new InvalidOperationException("Cleanup should not run."),
            App.BuildStartupFailureMessage,
            primary).RunAsync();

        Assert.Null(messages.LastMessage);
        Assert.Equal(AppStartupStatus.Canceled, result.Status);
        Assert.Equal(1, Volatile.Read(ref requests));
    }

    [Fact]
    public async Task StartupRunner_WhenBootstrapFails_ShowsMessageAndReturnsFailed()
    {
        var storageCoordinator = new StubStartupStorageCoordinator();
        var bootstrapper = new StubBootstrapper
        {
            OnCreateInitializedAsync = _ => Task.FromException<AppComposition>(new InvalidOperationException("Bootstrap failed."))
        };
        var messageBoxService = new StubMessageBoxService();
        var appInstanceCoordinator = new StubAppInstanceCoordinator();

        var result = await new AppStartupRunner(
            storageCoordinator,
            bootstrapper,
            messageBoxService,
            static () => { },
            App.BuildStartupFailureMessage,
            appInstanceCoordinator: appInstanceCoordinator).RunAsync();

        Assert.Equal(AppStartupStatus.Failed, result.Status);
        Assert.Equal("WeezTail Startup Error", messageBoxService.LastCaption);
        Assert.Contains("Bootstrap failed.", messageBoxService.LastMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupRunner_WhenPersistedStateRecoveryIsNeeded_RecoversAndShowsWarning()
    {
        var storageCoordinator = new StubStartupStorageCoordinator();
        var tailService = new TrackingTailService();
        var mainViewModel = CreateViewModel(tailService: tailService);
        await mainViewModel.InitializeAsync();
        var bootstrapAttempts = 0;
        var bootstrapper = new StubBootstrapper
        {
            OnCreateInitializedAsync = _ =>
            {
                bootstrapAttempts++;
                return bootstrapAttempts == 1
                    ? Task.FromException<AppComposition>(
                        new PersistedStateRecoveryException(
                            "dashboard view",
                            Path.Combine(_testRoot, "Data", "loggroups.json"),
                            "The saved dashboard view contains invalid topology.",
                            new InvalidDataException("Broken saved dashboard view.")))
                    : Task.FromResult(new AppComposition(mainViewModel, tailService));
            }
        };
        var recoveryCoordinator = new StubPersistedStateRecoveryCoordinator
        {
            Result = new PersistedStateRecoveryResult(
                "dashboard view",
                Path.Combine(_testRoot, "Data", "loggroups.json"),
                Path.Combine(_testRoot, "Data", "loggroups.corrupt-20260324-120000000.json"),
                Path.Combine(_testRoot, "Data", "loggroups.corrupt-20260324-120000000.json.note.txt"),
                "The saved dashboard view contains invalid topology.")
        };
        var messageBoxService = new StubMessageBoxService();
        var appInstanceCoordinator = new StubAppInstanceCoordinator();
        var cleanupCallCount = 0;

        var result = await new AppStartupRunner(
            storageCoordinator,
            bootstrapper,
            messageBoxService,
            () => cleanupCallCount++,
            App.BuildStartupFailureMessage,
            appInstanceCoordinator,
            recoveryCoordinator).RunAsync();

        Assert.Equal(AppStartupStatus.Started, result.Status);
        Assert.Equal(1, appInstanceCoordinator.CallCount);
        Assert.Equal(1, storageCoordinator.CallCount);
        Assert.Equal(2, bootstrapper.CallCount);
        Assert.Equal(1, recoveryCoordinator.CallCount);
        Assert.Equal(0, cleanupCallCount);
        Assert.Equal("WeezTail Recovered Saved Data", messageBoxService.LastCaption);
        Assert.Contains("clean defaults", messageBoxService.LastMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("loggroups.corrupt-20260324-120000000.json", messageBoxService.LastMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("invalid topology", messageBoxService.LastMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AppStartupFlow_PublishesSavedRowsBeforeProbingAndDrainsWhileAProbeIsBlocked(
        bool saturateRemoteCapacity, bool openDuringStartup)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var timeout = TimeSpan.FromSeconds(5);
            var blockedPaths = Enumerable.Range(0, saturateRemoteCapacity ? 24 : 4)
                .Select(i => $@"\\fixture-{i / 4}\offline\saved-{i}.log").ToArray();
            var otherHostPath = @"\\other-fixture\logs\saved.log";
            string[] otherHostPaths = saturateRemoteCapacity ? [] : [otherHostPath];
            var localPaths = Enumerable.Range(0, 128).Select(i => Path.Combine(_testRoot, $"local-{i}.log")).ToArray();
            var missingPaths = localPaths.Take(17).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var fileRepo = new StubLogFileRepository();
            var groupRepo = new StubLogGroupRepository();
            var blockedIds = blockedPaths.Select((_, i) => $"blocked-{i}").ToArray();
            foreach (var (id, path) in blockedIds.Zip(blockedPaths))
                await fileRepo.AddAsync(new LogFileEntry { Id = id, FilePath = path, DisplayName = "Saved name" });
            var localIds = localPaths.Select((_, i) => $"local-{i}").ToArray();
            foreach (var (id, path) in localIds.Zip(localPaths))
                await fileRepo.AddAsync(new LogFileEntry { Id = id, FilePath = path });
            if (openDuringStartup)
            {
                var dailyPath = Path.Combine(_testRoot, $"daily-{DateTime.Now:yyyyMMdd}.log");
                await fileRepo.AddAsync(new LogFileEntry { Id = "daily", FilePath = dailyPath, DailyFilename = new(6, 8, "yyyyMMdd") });
                localPaths = [.. localPaths, dailyPath];
                localIds = [.. localIds, "daily"];
            }
            if (!saturateRemoteCapacity)
                await fileRepo.AddAsync(new LogFileEntry { Id = "other-host", FilePath = otherHostPath });
            await groupRepo.AddAsync(new LogGroup
            {
                Name = "Saved dashboard",
                FileIds = saturateRemoteCapacity ? [.. blockedIds, .. localIds] : [.. blockedIds, .. localIds, "other-host"]
            });

            var blockedProbesStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockedProbeCount = 0;
            var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseLocal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var expectedBlockedCount = saturateRemoteCapacity ? 23 : blockedPaths.Length;
            var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<Dictionary<string, DashboardFileProbeResult>> ProbeAsync(IReadOnlyDictionary<string, string> paths)
            {
                if (paths.Values.Any(blockedPaths.Contains))
                {
                    if (Interlocked.Increment(ref blockedProbeCount) == expectedBlockedCount)
                        blockedProbesStarted.TrySetResult();
                    await releaseProbe.Task;
                }
                else if (openDuringStartup && paths.Values.Any(localPaths.Contains))
                    await releaseLocal.Task;
                return paths.ToDictionary(pair => pair.Key, pair => blockedPaths.Contains(pair.Value)
                    ? DashboardFileProbeResult.Unavailable
                    : missingPaths.Contains(pair.Value) ? DashboardFileProbeResult.Missing : DashboardFileProbeResult.Found);
            }

            using var tail = new StubFileTailService();
            var reader = new StubLogReaderService();
            var encoding = new StubEncodingDetectionService();
            DashboardActivationService? activation = null;
            var workspace = new WorkspaceServicesFactory(fileRepo, groupRepo, reader, tail, encoding, TestUiDispatcher.Current,
                activationFactory: host => activation = new DashboardActivationService(host, fileRepo, groupRepo, ProbeAsync));
            var vm = TestMainViewModelFactory.Create(fileRepo, groupRepo, new StubSettingsRepository(), reader,
                new StubSearchService(), tail, encoding, workspaceFactory: workspace);
            var windows = new StubAppWindowFactory();
            var messages = new StubMessageBoxService();
            var composition = new AppComposition(vm, tail);
            var startup = App.RunStartupAsync(
                () => new AppStartupRunner(new StubStartupStorageCoordinator(), new AppBootstrapper(new FixedCompositionBuilder(composition)),
                    messages, () => cleanupStarted.TrySetResult(), App.BuildStartupFailureMessage, new StubAppInstanceCoordinator()),
                new AppStartupUiCoordinator(windows, messages, App.BuildStartupFailureMessage), (_, _) => { }, _ => { },
                () => throw new InvalidOperationException("Startup unexpectedly requested shutdown."), (_, _) => { },
                new StubStartupShutdownModeCoordinator());
            var targetedRefresh = Task.CompletedTask;
            try
            {
                await startup.WaitAsync(timeout);
                Assert.Null(messages.LastMessage);
                Assert.Equal(1, windows.Window.ShowCallCount);
                var group = Assert.Single(vm.Groups);
                var rows = group.MemberFiles;
                Assert.Equal([.. blockedPaths, .. localPaths, .. otherHostPaths], rows.Select(row => row.FilePath));
                Assert.Equal("Saved name", rows[0].DisplayName);
                Assert.All(rows, row => Assert.True(row.IsChecking));
                Assert.Equal(0, Volatile.Read(ref blockedProbeCount));
                Assert.False(cleanupStarted.Task.IsCompleted);

                var memberSelectionNotifications = 0;
                group.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(group.BatchSelectedMemberFileCount))
                        memberSelectionNotifications++;
                };
                var published = rows.Skip(blockedPaths.Length).Select(row =>
                {
                    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    row.PropertyChanged += (_, e) =>
                    {
                        if (e.PropertyName == nameof(row.IsChecking) && !row.IsChecking)
                            ready.TrySetResult();
                    };
                    return ready.Task;
                }).ToArray();
                windows.Window.RaiseContentRendered();
                await blockedProbesStarted.Task.WaitAsync(timeout);
                if (openDuringStartup)
                {
                    const int openedIndex = 17;
                    await vm.OpenFilePathAsync(localPaths[openedIndex]).WaitAsync(timeout);
                    targetedRefresh = activation!.RefreshQueuedMembersAsync(
                        new TabMemberRefreshRequest(false, new Dictionary<string, string> { [localIds[openedIndex]] = localPaths[openedIndex] }),
                        CancellationToken.None);
                    await targetedRefresh.WaitAsync(timeout);
                    releaseLocal.TrySetResult();
                }
                await Task.WhenAll([.. published, blockedProbesStarted.Task, cleanupStarted.Task]).WaitAsync(timeout);
                Assert.All(rows.Skip(blockedPaths.Length), row =>
                {
                    Assert.False(row.IsChecking);
                    Assert.Equal(missingPaths.Contains(row.FilePath), row.HasError);
                });
                Assert.Equal(missingPaths.Count, group.ErroredMemberFileCount);
                if (!openDuringStartup)
                    Assert.Equal(0, memberSelectionNotifications);
                Assert.Equal(expectedBlockedCount, Volatile.Read(ref blockedProbeCount));
                Assert.All(rows.Take(blockedPaths.Length), row => Assert.True(row.IsChecking));

                // The status waiter drains even when the OS has yet to return from the probe.
                vm.Dispose();
                await vm.ShutdownTask.WaitAsync(timeout);
                Assert.False(releaseProbe.Task.IsCompleted);
                releaseProbe.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(activation!.DrainMemberProbesAsync());
                Assert.All(rows.Take(4), row =>
                {
                    Assert.True(row.IsChecking);
                    Assert.False(row.HasError);
                });
            }
            finally
            {
                releaseLocal.TrySetResult();
                releaseProbe.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(startup, targetedRefresh));
                vm.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(vm.ShutdownTask, activation!.DrainMemberProbesAsync()));
            }
        });
    }

    [Fact]
    public async Task StartupUiCoordinator_WhenShowSucceeds_CreatesAndShowsWindowThroughInjectedFactory()
    {
        var tailService = new TrackingTailService();
        var mainViewModel = CreateViewModel(tailService: tailService);
        await mainViewModel.InitializeAsync();
        var windowFactory = new StubAppWindowFactory();
        var messageBoxService = new StubMessageBoxService();
        var closingCallCount = 0;

        var result = new AppStartupUiCoordinator(
            windowFactory,
            messageBoxService,
            App.BuildStartupFailureMessage)
            .ShowMainWindow(mainViewModel, tailService, (_, _) => closingCallCount++);

        Assert.True(result.Started);
        Assert.Same(windowFactory.Window, result.MainWindow);
        Assert.Equal(1, windowFactory.CreateCallCount);
        Assert.Equal(1, windowFactory.Window.ShowCallCount);
        Assert.Null(messageBoxService.LastMessage);

        windowFactory.Window.RaiseClosing();

        Assert.Equal(1, closingCallCount);
    }

    [Fact]
    public async Task StartupUiCoordinator_WhenShowFails_ShowsMessageAndDisposesComposition()
    {
        var groupRepo = new StubLogGroupRepository();
        var tailService = new TrackingTailService();
        var mainViewModel = CreateViewModel(tailService: tailService, groupRepo: groupRepo);
        await mainViewModel.InitializeAsync();
        await mainViewModel.CreateGroupCommand.ExecuteAsync(null);
        var subscribedGroup = mainViewModel.Groups[0];
        var windowFactory = new StubAppWindowFactory
        {
            Window = new StubAppWindow
            {
                ShowException = new InvalidOperationException("Window show failed.")
            }
        };
        var messageBoxService = new StubMessageBoxService();

        var result = new AppStartupUiCoordinator(
            windowFactory,
            messageBoxService,
            App.BuildStartupFailureMessage)
            .ShowMainWindow(mainViewModel, tailService, (_, _) => { });

        Assert.False(result.Started);
        Assert.Equal(1, windowFactory.Window.ShowCallCount);
        Assert.Equal(1, windowFactory.Window.CloseCallCount);
        Assert.Equal(1, tailService.DisposeCount);
        Assert.Equal(0, TestHelpers.GetPropertyChangedSubscriberCount(subscribedGroup));
        Assert.Equal("WeezTail Startup Error", messageBoxService.LastCaption);
        Assert.Contains("Window show failed.", messageBoxService.LastMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppBootstrapper_WhenInjectedFactoryIsProvided_UsesInjectedComposition()
    {
        var tailService = new TrackingTailService();
        var mainViewModel = CreateViewModel(tailService: tailService);
        await mainViewModel.InitializeAsync();
        var bootstrapper = new AppBootstrapper(enableLifecycleTimer =>
        {
            Assert.False(enableLifecycleTimer);
            return Task.FromResult(new AppComposition(mainViewModel, tailService));
        });

        var composition = await bootstrapper.CreateInitializedAsync(enableLifecycleTimer: false);

        Assert.Same(mainViewModel, composition.MainViewModel);
        Assert.Same(tailService, composition.TailService);
    }

    [Fact]
    public async Task AppCompositionBuilder_Build_UsesSharedWorkspaceGraphForRealFileOpen()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var composition = new AppCompositionBuilder().Build(enableLifecycleTimer: false);

            try
            {
                Assert.NotNull(composition.MainViewModel);
                Assert.NotNull(composition.TailService);
                Assert.Same(composition.TailService, GetTailService(composition.MainViewModel));
                Assert.IsType<SettingsDialogService>(GetPrivateField<ISettingsDialogService>(composition.MainViewModel, "_settingsDialogService"));
                Assert.IsType<BulkOpenPathsDialogService>(GetPrivateField<IBulkOpenPathsDialogService>(composition.MainViewModel, "_bulkOpenPathsDialogService"));
                Assert.IsType<WpfLogAppearanceService>(GetPrivateField<ILogAppearanceService>(composition.MainViewModel, "_logAppearanceService"));
                Assert.IsType<WpfTabLifecycleScheduler>(GetPrivateField<ITabLifecycleScheduler>(composition.MainViewModel, "_tabLifecycleScheduler"));

                var tabWorkspace = GetPrivateField<TabWorkspaceService>(composition.MainViewModel, "_tabWorkspace");
                var dashboardWorkspace = GetPrivateField<DashboardWorkspaceService>(composition.MainViewModel, "_dashboardWorkspace");
                var tabHost = GetPrivateField<object>(tabWorkspace, "_host");
                var dashboardHost = GetPrivateField<object>(dashboardWorkspace, "_host");

                Assert.Same(composition.MainViewModel, tabHost);
                Assert.Same(composition.MainViewModel, dashboardHost);
                var graph = composition.MainViewModel.WorkspaceServices;
                Assert.Same(graph.Catalog, GetPrivateField<LogFileCatalogService>(tabWorkspace, "_fileCatalogService"));
                Assert.Same(graph.Catalog, GetPrivateField<LogFileCatalogService>(dashboardWorkspace, "_fileCatalogService"));
                Assert.Same(graph.Activation, GetPrivateField<DashboardActivationService>(dashboardWorkspace, "_dashboardActivationService"));

                Directory.CreateDirectory(_testRoot);
                var filePath = Path.Combine(_testRoot, "composition.log");
                await File.WriteAllTextAsync(filePath, "first line\nsecond line\n");
                await composition.MainViewModel.InitializeAsync();
                await composition.MainViewModel.OpenFilePathAsync(filePath);
                var opened = Assert.Single(composition.MainViewModel.Tabs);
                Assert.False(opened.HasLoadError);
                Assert.False(opened.HasNoLineIndex);
                Assert.Same(opened, composition.MainViewModel.SelectedTab);
                Assert.Same(opened, ((IDashboardWorkspaceHost)composition.MainViewModel).FindTabInScope(filePath, null));
            }
            finally
            {
                try
                {
                    composition.MainViewModel.Dispose();
                    await composition.MainViewModel.ShutdownTask.WaitAsync(TimeSpan.FromSeconds(5));
                }
                finally { composition.TailService.Dispose(); }
            }
        });
    }

    [Fact]
    public async Task AppStartupFlow_WhenInjectedStartupRunnerAndUiCoordinatorAreUsed_ExecutesWithoutRealApplication()
    {
        var tailService = new TrackingTailService();
        var mainViewModel = CreateViewModel(tailService: tailService);
        await mainViewModel.InitializeAsync();
        var appWindowFactory = new StubAppWindowFactory();
        var startupShutdownModeCoordinator = new StubStartupShutdownModeCoordinator();
        MainViewModel? capturedMainViewModel = null;
        IFileTailService? capturedTailService = null;
        Window? capturedMainWindow = null;
        var shutdownCallCount = 0;
        var events = new List<string>();

        await App.RunStartupAsync(
            startupRunnerFactory: () => new AppStartupRunner(
                new StubStartupStorageCoordinator(),
                new StubBootstrapper
                {
                    OnCreateInitializedAsync = _ => Task.FromResult(new AppComposition(mainViewModel, tailService))
                },
                new StubMessageBoxService(),
                static () => { },
                App.BuildStartupFailureMessage,
                appInstanceCoordinator: new StubAppInstanceCoordinator()),
            startupUiCoordinator: new AppStartupUiCoordinator(
                appWindowFactory,
                new StubMessageBoxService(),
                App.BuildStartupFailureMessage),
            setComposition: (vm, service) =>
            {
                capturedMainViewModel = vm;
                capturedTailService = service;
            },
            setMainWindow: window =>
            {
                events.Add("SetMainWindow");
                Assert.Equal(ShutdownMode.OnExplicitShutdown, startupShutdownModeCoordinator.CurrentShutdownMode);
                Assert.Equal(0, startupShutdownModeCoordinator.RestoreCallCount);
                capturedMainWindow = window;
            },
            shutdownAction: () => shutdownCallCount++,
            closingHandler: (_, _) => { },
            startupShutdownModeCoordinator: startupShutdownModeCoordinator);

        Assert.Equal(1, appWindowFactory.CreateCallCount);
        Assert.Equal(1, appWindowFactory.Window.ShowCallCount);
        Assert.Same(mainViewModel, appWindowFactory.LastViewModel);
        Assert.Same(mainViewModel, capturedMainViewModel);
        Assert.Same(tailService, capturedTailService);
        Assert.Null(capturedMainWindow);
        Assert.Equal(0, shutdownCallCount);
        Assert.Equal(1, startupShutdownModeCoordinator.EnterCallCount);
        Assert.Equal(1, startupShutdownModeCoordinator.RestoreCallCount);
        Assert.Equal(ShutdownMode.OnMainWindowClose, startupShutdownModeCoordinator.CurrentShutdownMode);
        Assert.Equal(["SetMainWindow"], events);
    }

    [Fact]
    public async Task AppStartupFlow_WhenStartupIsCanceled_ShutsDownWhileExplicitShutdownModeIsActive()
    {
        var startupShutdownModeCoordinator = new StubStartupShutdownModeCoordinator();
        MainViewModel? capturedMainViewModel = CreateViewModel();
        IFileTailService? capturedTailService = new TrackingTailService();
        Window? capturedMainWindow = null;
        var setMainWindowCallCount = 0;
        var shutdownCallCount = 0;
        ShutdownMode? shutdownModeDuringShutdown = null;

        await App.RunStartupAsync(
            startupRunnerFactory: () => new AppStartupRunner(
                new StubStartupStorageCoordinator
                {
                    Result = StartupStorageResult.Canceled
                },
                new StubBootstrapper(),
                new StubMessageBoxService(),
                () => throw new InvalidOperationException("Cleanup should not run."),
                App.BuildStartupFailureMessage,
                appInstanceCoordinator: new StubAppInstanceCoordinator()),
            startupUiCoordinator: new AppStartupUiCoordinator(
                new StubAppWindowFactory(),
                new StubMessageBoxService(),
                App.BuildStartupFailureMessage),
            setComposition: (vm, service) =>
            {
                capturedMainViewModel = vm;
                capturedTailService = service;
            },
            setMainWindow: window =>
            {
                setMainWindowCallCount++;
                capturedMainWindow = window;
            },
            shutdownAction: () =>
            {
                shutdownCallCount++;
                shutdownModeDuringShutdown = startupShutdownModeCoordinator.CurrentShutdownMode;
            },
            closingHandler: (_, _) => { },
            startupShutdownModeCoordinator: startupShutdownModeCoordinator);

        Assert.Null(capturedMainViewModel);
        Assert.Null(capturedTailService);
        Assert.Null(capturedMainWindow);
        Assert.Equal(1, setMainWindowCallCount);
        Assert.Equal(1, shutdownCallCount);
        Assert.Equal(ShutdownMode.OnExplicitShutdown, shutdownModeDuringShutdown);
        Assert.Equal(1, startupShutdownModeCoordinator.EnterCallCount);
        Assert.Equal(0, startupShutdownModeCoordinator.RestoreCallCount);
        Assert.Equal(ShutdownMode.OnExplicitShutdown, startupShutdownModeCoordinator.CurrentShutdownMode);
    }

    [Fact]
    public async Task ShutdownCoordinator_PreparesIdempotently_AndCompletesOnce()
    {
        var tailService = new TrackingTailService();
        var vm = CreateViewModel(tailService: tailService);
        await vm.InitializeAsync();
        await vm.OpenFilePathAsync(@"C:\test\a.log");

        MainViewModel? capturedVm = vm;
        IFileTailService? capturedTailService = tailService;
        var coordinator = new AppShutdownCoordinator(
            () => capturedVm,
            () => capturedTailService,
            () =>
            {
                capturedVm = null;
                capturedTailService = null;
            });

        coordinator.Prepare();
        coordinator.Prepare();
        coordinator.Complete();
        coordinator.Complete();

        Assert.True(vm.IsShuttingDown);
        Assert.Equal(1, tailService.StopAllCount);
        Assert.Equal(1, tailService.DisposeCount);
        Assert.Null(capturedVm);
        Assert.Null(capturedTailService);
    }

    [Fact]
    public async Task ShutdownCoordinator_Complete_DoesNotBlockOnPendingTabCleanup()
    {
        var tailService = new TrackingTailService();
        var vm = CreateViewModel(tailService: tailService);
        await vm.InitializeAsync();
        await vm.OpenFilePathAsync(@"C:\test\a.log");

        var tab = vm.Tabs[0];
        var session = tab.ActiveSession;
        var lineIndexLock = session.DebugLineIndexLock;
        await lineIndexLock.WaitAsync();

        MainViewModel? capturedVm = vm;
        IFileTailService? capturedTailService = tailService;
        var coordinator = new AppShutdownCoordinator(
            () => capturedVm,
            () => capturedTailService,
            () =>
            {
                capturedVm = null;
                capturedTailService = null;
            });

        Task? disposeTask = null;
        try
        {
            var stopwatch = Stopwatch.StartNew();
            coordinator.Complete();
            stopwatch.Stop();

            disposeTask = session.DebugLineIndexDisposeTask;
            Assert.NotNull(disposeTask);
            Assert.False(disposeTask!.IsCompleted);
            Assert.InRange(stopwatch.ElapsedMilliseconds, 0, 500);
        }
        finally
        {
            if (lineIndexLock.CurrentCount == 0)
                lineIndexLock.Release();
        }

        await disposeTask!.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, tailService.DisposeCount);
        Assert.Null(capturedVm);
        Assert.Null(capturedTailService);
    }

    [Fact]
    public void BuildStartupFailureMessage_ForStorageError_IncludesDataPathAndGuidance()
    {
        var ex = new IOException("The process cannot access the file because it is being used by another process.");

        var message = App.BuildStartupFailureMessage(ex);

        Assert.Contains(AppPaths.DataDirectory, message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("saved data", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not locked", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ex.Message, message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildStartupFailureMessage_ForInstallConfigurationError_IncludesConfigGuidance()
    {
        var ex = new InstallConfigurationException(
            "The install configuration file is missing.",
            @"C:\Program Files\WeezTail\WeezTail.install.json");

        var message = App.BuildStartupFailureMessage(ex);

        Assert.Contains("install configuration", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WeezTail.install.json", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Debug build", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildStartupFailureMessage_ForProtectedStorageError_IncludesProtectedGuidance()
    {
        var ex = new ProtectedStorageLocationException(@"C:\Program Files\WeezTail");

        var message = App.BuildStartupFailureMessage(ex);

        Assert.Contains("protected", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Program Files\WeezTail", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Program Files", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildStartupFailureMessage_ForNestedUnauthorizedAccess_IncludesStorageSpecificMessage()
    {
        var ex = new InvalidOperationException(
            "Startup failed.",
            new UnauthorizedAccessException("Access to the path was denied."));

        var message = App.BuildStartupFailureMessage(ex);

        Assert.Contains(AppPaths.DataDirectory, message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("permission", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Access to the path was denied.", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildStartupFailureMessage_ForNonStorageError_UsesGenericMessage()
    {
        var ex = new InvalidOperationException("Boom");

        var message = App.BuildStartupFailureMessage(ex);

        Assert.DoesNotContain(AppPaths.DataDirectory, message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Boom", message, StringComparison.OrdinalIgnoreCase);
    }

    private static IFileTailService GetTailService(MainViewModel viewModel)
    {
        return GetPrivateField<IFileTailService>(viewModel, "_tailService");
    }

    private static T GetPrivateField<T>(object instance, string fieldName)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<T>(field!.GetValue(instance));
    }
}
