namespace LogReader.App;

using System.ComponentModel;
using System.IO;
using System.Windows;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.App.Views;

public partial class App : Application
{
    private readonly AppShutdownCoordinator _shutdownCoordinator;
    private readonly Func<AppStartupRunner> _startupRunnerFactory;
    private readonly AppStartupUiCoordinator _startupUiCoordinator;
    private readonly IStartupShutdownModeCoordinator _startupShutdownModeCoordinator;
    private readonly Action _shutdownAction;
    private readonly WindowActivationQueue? _windowActivation;
    private readonly SingleInstanceCoordinator? _instanceCoordinator;
    private IFileTailService? _tailService;
    private MainViewModel? _mainViewModel;
    private bool _closeInProgress;
    private bool _closeApproved;
    private SeasonalWindowIconController? _seasonalIcons;
    private SeasonalShortcutIconCoordinator? _seasonalShortcutIcons;

    public App()
        : this(null, null, null, null)
    {
    }

    internal App(
        Func<AppStartupRunner>? startupRunnerFactory,
        AppStartupUiCoordinator? startupUiCoordinator,
        Action? shutdownAction,
        IStartupShutdownModeCoordinator? startupShutdownModeCoordinator)
    {
        if (startupRunnerFactory == null)
        {
            _windowActivation = new WindowActivationQueue(Dispatcher);
            var instanceCoordinator = new SingleInstanceCoordinator(_windowActivation.TryRequestActivation);
            _instanceCoordinator = instanceCoordinator;
            startupRunnerFactory = () => CreateStartupRunner(instanceCoordinator);
        }

        _startupRunnerFactory = startupRunnerFactory;
        _startupUiCoordinator = startupUiCoordinator ?? CreateStartupUiCoordinator();
        _startupShutdownModeCoordinator = startupShutdownModeCoordinator ?? new StartupShutdownModeCoordinator();
        _shutdownAction = shutdownAction ?? Shutdown;
        _shutdownCoordinator = new AppShutdownCoordinator(
            () => _mainViewModel,
            () => _tailService,
            () =>
            {
                _mainViewModel = null;
                _tailService = null;
            });
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _ = RunStartupAsync();
    }

    private async Task RunStartupAsync()
    {
        _seasonalIcons = new SeasonalWindowIconController(this,
            refreshShortcut: _seasonalShortcutIcons == null ? null : _seasonalShortcutIcons.Refresh);
        await RunWithSeasonalIconsAsync(_seasonalIcons, async () =>
        {
            await RunStartupAsync(
                _startupRunnerFactory,
                _startupUiCoordinator,
                (mainViewModel, tailService) =>
                {
                    _mainViewModel = mainViewModel;
                    _tailService = tailService;
                },
                mainWindow =>
                {
                    MainWindow = mainWindow;
                    if (mainWindow != null)
                        _windowActivation?.SetWindow(mainWindow);
                },
                _shutdownAction,
                MainWindow_Closing,
                _startupShutdownModeCoordinator);
            return MainWindow != null && _mainViewModel != null;
        });
    }

    internal static async Task RunWithSeasonalIconsAsync(SeasonalWindowIconController icons, Func<Task<bool>> runStartup)
    {
        var started = false;
        try
        {
            icons.Start();
            started = await runStartup();
        }
        finally
        {
            if (!started)
                icons.Dispose();
        }
    }

    internal static async Task RunStartupAsync(
        Func<AppStartupRunner> startupRunnerFactory,
        AppStartupUiCoordinator startupUiCoordinator,
        Action<MainViewModel?, IFileTailService?> setComposition,
        Action<Window?> setMainWindow,
        Action shutdownAction,
        CancelEventHandler closingHandler,
        IStartupShutdownModeCoordinator startupShutdownModeCoordinator)
    {
        startupShutdownModeCoordinator.EnterStartup();

        var startupRunner = startupRunnerFactory();
        var result = await startupRunner.RunAsync();
        if (result.Status != AppStartupStatus.Started || result.MainViewModel == null)
        {
            setComposition(null, null);
            setMainWindow(null);
            shutdownAction();
            return;
        }

        setComposition(result.MainViewModel, result.TailService);
        var uiResult = startupUiCoordinator.ShowMainWindow(result.MainViewModel, result.TailService, closingHandler, () =>
        {
            result.MainViewModel.StartStartupMemberStatusChecks();
            _ = startupRunner.CleanupIndexCacheAsync();
        });
        if (!uiResult.Started)
        {
            setComposition(null, null);
            setMainWindow(null);
            shutdownAction();
            return;
        }

        setMainWindow(uiResult.MainWindow?.Window);
        startupShutdownModeCoordinator.RestoreNormalMode();
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        _windowActivation?.StopAccepting();
        if (_closeApproved || _mainViewModel == null || sender is not Window window)
        {
            _shutdownCoordinator.Prepare();
            return;
        }
        e.Cancel = true;
        if (_closeInProgress)
            return;
        _closeInProgress = true;
        _shutdownCoordinator.Prepare();
        await _mainViewModel.FlushUiStateAsync();
        await _shutdownCoordinator.DrainAsync();
        // Even an already-completed flush must let the original Closing event unwind.
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        _closeApproved = true;
        window.Close();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _windowActivation?.StopAccepting();
        try
        {
            _seasonalIcons?.Dispose();
            _shutdownCoordinator.Complete();
        }
        finally
        {
            _instanceCoordinator?.Dispose();
        }
        base.OnExit(e);
    }

    private static AppStartupRunner CreateStartupRunner(IAppInstanceCoordinator instanceCoordinator)
    {
        return new AppStartupRunner(
            new StartupStorageCoordinator(),
            new AppBootstrapper(),
            new MessageBoxService(),
            CleanupIndexCacheDirectory,
            BuildStartupFailureMessage,
            instanceCoordinator);
    }

    private AppStartupUiCoordinator CreateStartupUiCoordinator()
    {
        var relaunchInfo = TaskbarRelaunchInfo.ConsumeEnvironment();
        _seasonalShortcutIcons = relaunchInfo == null ? null : new SeasonalShortcutIconCoordinator(relaunchInfo);
        var messageBoxService = new MessageBoxService();
        return new AppStartupUiCoordinator(
            new AppWindowFactory(relaunchInfo, _ => _seasonalShortcutIcons!.IsRegistered),
            messageBoxService,
            BuildStartupFailureMessage);
    }

    internal static string BuildStartupFailureMessage(Exception ex)
    {
        if (FindException<StorageSetupRequiredException>(ex) is { } storageSetupRequiredException)
        {
            return
                $"WeezTail could not finish starting.{Environment.NewLine}{Environment.NewLine}" +
                $"This MSI install still needs a storage folder for the current Windows user:{Environment.NewLine}{storageSetupRequiredException.SelectionFilePath}{Environment.NewLine}{Environment.NewLine}" +
                "Restart WeezTail to complete the storage setup.";
        }

        if (FindException<InstallConfigurationException>(ex) is { } installConfigException)
        {
            var configPath = installConfigException.ConfigurationPath ?? AppPaths.InstallConfigFileName;
            return
                $"WeezTail could not finish starting.{Environment.NewLine}{Environment.NewLine}" +
                $"The install configuration is missing or invalid:{Environment.NewLine}{configPath}{Environment.NewLine}{Environment.NewLine}" +
                $"{installConfigException.Message}{Environment.NewLine}{Environment.NewLine}" +
                "Rebuild the portable or MSI package, or run a Debug build from source.";
        }

        if (FindException<ProtectedStorageLocationException>(ex) is { } protectedStorageException)
        {
            return
                $"WeezTail could not finish starting.{Environment.NewLine}{Environment.NewLine}" +
                $"The configured storage location is protected:{Environment.NewLine}{protectedStorageException.StoragePath}{Environment.NewLine}{Environment.NewLine}" +
                "Choose a writable folder outside Program Files and Windows directories.";
        }

        if (FindException<StorageValidationException>(ex) is { } storageValidationException)
        {
            return
                $"WeezTail could not finish starting.{Environment.NewLine}{Environment.NewLine}" +
                $"The app couldn't use its configured storage location:{Environment.NewLine}{storageValidationException.StoragePath}{Environment.NewLine}{Environment.NewLine}" +
                $"{storageValidationException.Message}{Environment.NewLine}{Environment.NewLine}" +
                "Choose a folder that is available and writable, then try again.";
        }

        var storageException = FindStartupStorageException(ex);
        if (storageException == null)
            return $"WeezTail could not finish starting.{Environment.NewLine}{Environment.NewLine}{ex.Message}";

        var dataPath = AppPaths.TryGetDataDirectoryForMessage();
        var locationMessage = dataPath == null
            ? "The app couldn't access its saved data."
            : $"The app couldn't access its saved data in:{Environment.NewLine}{dataPath}";

        return
            $"WeezTail could not finish starting.{Environment.NewLine}{Environment.NewLine}" +
            $"{locationMessage}{Environment.NewLine}{Environment.NewLine}" +
            $"{storageException.Message}{Environment.NewLine}{Environment.NewLine}" +
            "Check that the folder is available, the files are not locked, and that you have permission to read and write there.";
    }

    private static Exception? FindStartupStorageException(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is IOException or UnauthorizedAccessException)
                return current;
        }

        return null;
    }

    private static T? FindException<T>(Exception ex) where T : Exception
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is T typedException)
                return typedException;
        }

        return null;
    }

    internal static void CleanupFailedStartup(Window? mainWindow, MainViewModel? mainVm, IFileTailService? tailService)
    {
        mainWindow?.Close();
        mainVm?.BeginShutdown();
        mainVm?.Dispose();
        tailService?.Dispose();
    }

    internal static void CleanupFailedStartup(IAppWindow? mainWindow, MainViewModel? mainVm, IFileTailService? tailService)
    {
        mainWindow?.Close();
        mainVm?.BeginShutdown();
        mainVm?.Dispose();
        tailService?.Dispose();
    }

    internal static void CleanupIndexCacheDirectory()
    {
        LineIndexCacheMaintenance.CleanupOrphanedOwners();
    }
}

internal interface IStartupShutdownModeCoordinator
{
    void EnterStartup();

    void RestoreNormalMode();
}

internal sealed class StartupShutdownModeCoordinator : IStartupShutdownModeCoordinator
{
    private readonly Func<Application?> _applicationProvider;

    public StartupShutdownModeCoordinator(Func<Application?>? applicationProvider = null)
    {
        _applicationProvider = applicationProvider ?? (() => Application.Current);
    }

    public void EnterStartup()
    {
        var application = _applicationProvider();
        if (application != null)
            application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    public void RestoreNormalMode()
    {
        var application = _applicationProvider();
        if (application != null)
            application.ShutdownMode = ShutdownMode.OnMainWindowClose;
    }
}

internal sealed class AppShutdownCoordinator
{
    private readonly Func<MainViewModel?> _viewModelProvider;
    private readonly Func<IFileTailService?> _tailServiceProvider;
    private readonly Action _clearReferences;
    private int _isPrepared;
    private int _isCompleted;

    public AppShutdownCoordinator(
        Func<MainViewModel?> viewModelProvider,
        Func<IFileTailService?> tailServiceProvider,
        Action clearReferences)
    {
        _viewModelProvider = viewModelProvider;
        _tailServiceProvider = tailServiceProvider;
        _clearReferences = clearReferences;
    }

    public void Prepare()
    {
        if (Interlocked.Exchange(ref _isPrepared, 1) != 0)
            return;

        var viewModel = _viewModelProvider();
        if (viewModel != null)
        {
            viewModel.BeginShutdown();
            return;
        }

        _tailServiceProvider()?.StopAll();
    }

    public async Task DrainAsync()
    {
        Prepare();
        var viewModel = _viewModelProvider();
        if (viewModel != null)
        {
            viewModel.Dispose();
            await viewModel.ShutdownTask;
        }
    }

    public void Complete()
    {
        if (Interlocked.Exchange(ref _isCompleted, 1) != 0)
            return;

        Prepare();

        var viewModel = _viewModelProvider();
        try
        {
            if (viewModel != null)
                viewModel.Dispose();
        }
        finally
        {
            try
            {
                _tailServiceProvider()?.Dispose();
            }
            finally
            {
                _clearReferences();
            }
        }
    }
}
