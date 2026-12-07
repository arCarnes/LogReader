namespace LogReader.Tests;

using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.App.Views;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Testing;

public sealed class MainWindowTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(),
        "WeezTailMainWindowTests_" + Guid.NewGuid().ToString("N")[..8]);
    private readonly IDisposable _appPathsScope;

    public MainWindowTests()
    {
        _appPathsScope = AppPaths.BeginTestScope(rootPath: _testRoot);
    }

    public void Dispose()
    {
        _appPathsScope.Dispose();

        if (Directory.Exists(_testRoot))
            Directory.Delete(_testRoot, true);
    }

    [Fact]
    public async Task PanelLayout_ReflectsInitialAndUpdatedViewModelState()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);

            Assert.Equal(220, window.GroupsPanelColumn.Width.Value, 3);
            Assert.Equal(260, window.SearchPanelRow.Height.Value, 3);

            viewModel.IsGroupsPanelOpen = false;
            viewModel.IsSearchPanelOpen = false;
            viewModel.SearchPanelHeight = 180;
            viewModel.GroupsPanelWidth = 312;

            Assert.Equal(MainViewModel.CollapsedGroupsPanelWidth, window.GroupsPanelColumn.Width.Value, 3);
            Assert.Equal(MainViewModel.CollapsedSearchPanelHeight, window.SearchPanelRow.Height.Value, 3);

            viewModel.IsGroupsPanelOpen = true;
            viewModel.IsSearchPanelOpen = true;

            Assert.Equal(312, window.GroupsPanelColumn.Width.Value, 3);
            Assert.Equal(180, window.SearchPanelRow.Height.Value, 3);
        });
    }

    [Fact]
    public async Task PersistPanelSizes_RemembersResizedDimensions()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);

            window.PersistGroupsPanelWidth(336);
            window.PersistSearchPanelHeight(192);

            Assert.InRange(viewModel.GroupsPanelWidth, 335, 337);
            Assert.InRange(viewModel.SearchPanelHeight, 191, 193);
        });
    }

    [Fact]
    public async Task HandleGroupsPanelDragCompleted_SnapsClosedAtThreshold()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);

            window.HandleGroupsPanelDragCompleted(MainViewModel.GroupsPanelSnapThreshold);

            Assert.False(viewModel.IsGroupsPanelOpen);
            Assert.Equal(220, viewModel.GroupsPanelWidth);
        });
    }

    [Fact]
    public async Task HandleGroupsPanelDragCompleted_AboveThreshold_RemembersOpenWidth()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);

            window.HandleGroupsPanelDragCompleted(MainViewModel.GroupsPanelSnapThreshold + 1);

            Assert.True(viewModel.IsGroupsPanelOpen);
            Assert.Equal(MainViewModel.GroupsPanelSnapThreshold + 1, viewModel.GroupsPanelWidth);
        });
    }

    [Fact]
    public async Task HandleSearchPanelDragCompleted_SnapsClosedAtThreshold()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);

            window.HandleSearchPanelDragCompleted(MainViewModel.SearchPanelSnapThreshold);

            Assert.False(viewModel.IsSearchPanelOpen);
            Assert.Equal(260, viewModel.SearchPanelHeight);
        });
    }

    [Fact]
    public async Task HandleSearchPanelDragCompleted_AboveThreshold_RemembersOpenHeight()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);

            window.HandleSearchPanelDragCompleted(MainViewModel.SearchPanelSnapThreshold + 1);

            Assert.True(viewModel.IsSearchPanelOpen);
            Assert.Equal(MainViewModel.SearchPanelSnapThreshold + 1, viewModel.SearchPanelHeight);
        });
    }

    [Fact]
    public async Task HandlePreviewShortcut_CtrlArrowNavigatesTabsOutsideEditableInputs()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            await viewModel.OpenFilePathAsync(@"C:\test\a.log");
            await viewModel.OpenFilePathAsync(@"C:\test\b.log");
            var window = CreateWindow(viewModel);

            viewModel.SelectedTab = viewModel.Tabs[0];

            var handledRight = window.HandlePreviewShortcut(Key.Right, ModifierKeys.Control, new TextBlock());
            Assert.True(handledRight);
            Assert.Equal(@"C:\test\b.log", viewModel.SelectedTab?.FilePath);

            var handledLeft = window.HandlePreviewShortcut(Key.Left, ModifierKeys.Control, new TextBlock());
            Assert.True(handledLeft);
            Assert.Equal(@"C:\test\a.log", viewModel.SelectedTab?.FilePath);
        });
    }

    [Fact]
    public async Task HandlePreviewShortcut_CtrlArrowIgnoresEditableTextInputs()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            await viewModel.OpenFilePathAsync(@"C:\test\a.log");
            await viewModel.OpenFilePathAsync(@"C:\test\b.log");
            var window = CreateWindow(viewModel);

            viewModel.SelectedTab = viewModel.Tabs[0];

            var handled = window.HandlePreviewShortcut(Key.Right, ModifierKeys.Control, new TextBox());

            Assert.False(handled);
            Assert.Equal(@"C:\test\a.log", viewModel.SelectedTab?.FilePath);
        });
    }

    [Fact]
    public async Task HandlePreviewShortcut_CtrlFQueuesSearchFocusAction()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);
            var focusCallCount = 0;
            viewModel.IsSearchPanelOpen = false;

            var handled = window.HandlePreviewShortcut(
                Key.F,
                ModifierKeys.Control,
                new TextBlock(),
                () => focusCallCount++);

            Assert.True(handled);
            Assert.True(viewModel.IsSearchPanelOpen);
            Assert.Equal(0, focusCallCount);

            await WpfTestHost.FlushAsync();

            Assert.Equal(1, focusCallCount);
        });
    }

    [Fact]
    public async Task GetDragOverEffects_ReturnsCopyOnlyForFileDropData()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);

            var fileDropData = new DataObject(DataFormats.FileDrop, new[] { @"C:\test\a.log" });
            var textData = new DataObject(DataFormats.Text, "hello");

            Assert.Equal(DragDropEffects.Copy, window.GetDragOverEffects(fileDropData));
            Assert.Equal(DragDropEffects.None, window.GetDragOverEffects(textData));
        });
    }

    [Fact]
    public async Task HandleFileDropAsync_OpensDroppedFiles()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var messageBoxService = new StubMessageBoxService();
            using var viewModel = CreateViewModel(messageBoxService: messageBoxService);
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);
            var data = new DataObject(DataFormats.FileDrop, new[] { @"C:\test\a.log", @"C:\test\b.log" });

            var handled = await window.HandleFileDropAsync(data);

            Assert.True(handled);
            Assert.Equal(new[] { @"C:\test\a.log", @"C:\test\b.log" }, viewModel.Tabs.Select(tab => tab.FilePath).ToArray());
            Assert.Null(messageBoxService.LastMessage);
        });
    }

    [Fact]
    public async Task HandleFileDropAsync_DuringAnUnrelatedDashboardLoad_OpensInAdHoc()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = CreateViewModel();
            await viewModel.InitializeAsync();
            viewModel.IsDashboardLoading = true;
            var window = CreateWindow(viewModel);
            var data = new DataObject(DataFormats.FileDrop, new[] { @"C:\test\a.log" });

            Assert.Equal(DragDropEffects.Copy, window.GetDragOverEffects(data));

            var handled = await window.HandleFileDropAsync(data);

            Assert.True(handled);
            Assert.True(Assert.Single(viewModel.Tabs).IsAdHocScope);
        });
    }

    [Fact]
    public async Task HandleOpenSettingsAsync_DelegatesIntoSettingsFlow()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var messageBoxService = new StubMessageBoxService();
            var settingsDialogService = new StubSettingsDialogService
            {
                OnShowDialog = static _ => false
            };
            using var viewModel = CreateViewModel(
                messageBoxService: messageBoxService,
                settingsDialogService: settingsDialogService);
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);

            var handled = await window.HandleOpenSettingsAsync();

            Assert.True(handled);
            Assert.NotNull(settingsDialogService.LastViewModel);
            Assert.Null(messageBoxService.LastMessage);
        });
    }

    [Fact]
    public async Task HandleOpenMcpHelp_DelegatesIntoMcpHelpFlow()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var mcpHelpDialogService = new StubMcpHelpDialogService();
            using var viewModel = CreateViewModel(mcpHelpDialogService: mcpHelpDialogService);
            await viewModel.InitializeAsync();
            var window = CreateWindow(viewModel);

            var handled = window.HandleOpenMcpHelp();

            Assert.True(handled);
            Assert.Equal(1, mcpHelpDialogService.ShowDialogCallCount);
            Assert.Equal(0, mcpHelpDialogService.LastRequest?.SavedDashboardCount);
        });
    }

    [Fact]
    public async Task ApplicationDeactivation_KeepsSelectedTabLiveAndThrottlesVisibleTabs()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var tailService = new StubFileTailService();
            using var viewModel = CreateViewModel(tailService: tailService);
            await viewModel.InitializeAsync();
            await viewModel.OpenFilePathAsync(@"C:\test\a.log");
            await viewModel.OpenFilePathAsync(@"C:\test\b.log");
            var window = CreateWindow(viewModel);

            window.HandleApplicationDeactivated();

            await WaitForPollingAsync(tailService, @"C:\test\b.log", 250, @"C:\test\a.log", 15000);
        });
    }

    [Fact]
    public async Task ApplicationActivation_RestoresForegroundRatesUnlessMinimized()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var tailService = new StubFileTailService();
            using var viewModel = CreateViewModel(tailService: tailService);
            await viewModel.InitializeAsync();
            await viewModel.OpenFilePathAsync(@"C:\test\a.log");
            await viewModel.OpenFilePathAsync(@"C:\test\b.log");
            var window = CreateWindow(viewModel);

            window.HandleApplicationDeactivated();
            await WaitForPollingAsync(tailService, @"C:\test\b.log", 250, @"C:\test\a.log", 15000);

            window.HandleApplicationActivated();
            await WaitForPollingAsync(tailService, @"C:\test\b.log", 250, @"C:\test\a.log", 2000);

            window.WindowState = WindowState.Minimized;
            window.HandleWindowStateChanged();
            await WaitForPollingAsync(tailService, @"C:\test\b.log", 5000, @"C:\test\a.log", 15000);

            window.HandleApplicationActivated();
            await WaitForPollingAsync(tailService, @"C:\test\b.log", 5000, @"C:\test\a.log", 15000);
        });
    }

    [Fact]
    public async Task WindowMinimizeAndRestore_UpdatesBackgroundTailingThrottle()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var tailService = new StubFileTailService();
            using var viewModel = CreateViewModel(tailService: tailService);
            await viewModel.InitializeAsync();
            await viewModel.OpenFilePathAsync(@"C:\test\a.log");
            await viewModel.OpenFilePathAsync(@"C:\test\b.log");
            var window = CreateWindow(viewModel);

            window.WindowState = WindowState.Minimized;
            window.HandleWindowStateChanged();
            await WaitForPollingAsync(tailService, @"C:\test\b.log", 5000, @"C:\test\a.log", 15000);

            window.WindowState = WindowState.Normal;
            window.HandleWindowStateChanged();
            await WaitForPollingAsync(tailService, @"C:\test\b.log", 250, @"C:\test\a.log", 2000);
        });
    }

    private static MainViewModel CreateViewModel(
        IMessageBoxService? messageBoxService = null,
        ISettingsDialogService? settingsDialogService = null,
        IFileDialogService? fileDialogService = null,
        ILogReaderService? logReaderService = null,
        IFileTailService? tailService = null,
        ISettingsRepository? settingsRepo = null,
        IMcpHelpDialogService? mcpHelpDialogService = null)
    {
        return TestMainViewModelFactory.Create(
            new StubLogFileRepository(),
            new StubLogGroupRepository(),
            settingsRepo ?? new StubSettingsRepository(),
            logReaderService ?? new StubLogReaderService(),
            new StubSearchService(),
            tailService ?? new StubFileTailService(),
            new StubEncodingDetectionService(),
            enableLifecycleTimer: false,
            fileDialogService: fileDialogService ?? new StubFileDialogService(),
            messageBoxService: messageBoxService ?? new StubMessageBoxService(),
            settingsDialogService: settingsDialogService ?? new StubSettingsDialogService(),
            mcpHelpDialogService: mcpHelpDialogService ?? new StubMcpHelpDialogService());
    }

    private static MainWindow CreateWindow(MainViewModel viewModel)
    {
        return new MainWindow
        {
            DataContext = viewModel
        };
    }

    private static Task WaitForPollingAsync(
        StubFileTailService tailService,
        string selectedPath,
        int selectedPollingMs,
        string visiblePath,
        int visiblePollingMs)
        => WaitForConditionAsync(() =>
            tailService.PollingByFile.TryGetValue(selectedPath, out var actualSelectedPollingMs) && actualSelectedPollingMs == selectedPollingMs &&
            tailService.PollingByFile.TryGetValue(visiblePath, out var actualVisiblePollingMs) && actualVisiblePollingMs == visiblePollingMs);

    private static async Task WaitForConditionAsync(Func<bool> condition, int timeoutMs = 4000, int pollIntervalMs = 25)
    {
        var startedAt = DateTime.UtcNow;
        while (!TryEvaluateCondition(condition) && (DateTime.UtcNow - startedAt).TotalMilliseconds < timeoutMs)
            await Task.Delay(pollIntervalMs);

        Assert.True(TryEvaluateCondition(condition), "Timed out waiting for condition.");
    }

    private static bool TryEvaluateCondition(Func<bool> condition)
    {
        try
        {
            return condition();
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
