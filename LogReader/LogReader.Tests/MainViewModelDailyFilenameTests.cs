namespace LogReader.Tests;

using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LogReader.App.Models;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.App.Views;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Repositories;
using LogReader.Infrastructure.Services;
using LogReader.Testing;

public sealed class MainViewModelDailyFilenameTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DirectOpen_FollowsTheSameMemberWhenReloadChangesItsDate(bool useByteNavigation)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var firstPath = workspace.WriteLog("file.20261202.log");
            var nextPath = workspace.WriteLog("file.20261203.log");
            File.WriteAllText(nextPath, "new daily entry\n");
            var files = new StubLogFileRepository();
            var groups = new GatedGroupRead();
            var daily = Follow(firstPath);
            await files.AddAsync(daily);
            await groups.AddAsync(Dashboard("Followed", daily));
            var reader = new StubLogReaderService();
            if (useByteNavigation)
                reader.BuildFailures.UnionWith(Enum.GetValues<FileEncoding>());
            var vm = workspace.Create(files, groups, reader: reader, useByteNavigation: useByteNavigation);
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            await vm.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);
            groups.Hold = true;
            var reload = vm.ReloadDashboardAsync(dashboard);
            var open = Task.CompletedTask;
            try
            {
                await groups.Started.Task.WaitAsync(WaitLimit);
                open = vm.OpenFilePathAsync(firstPath);
                await WpfTestHost.FlushAsync();
                Assert.False(open.IsCompleted);
                vm.DailyFilenameDateProvider = () => new DateOnly(2026, 12, 3);
                groups.Release.TrySetResult();
                await Task.WhenAll(open, reload).WaitAsync(WaitLimit);
                var tab = Assert.Single(vm.Tabs);
                Assert.Equal(daily.Id, tab.FileId);
                Assert.Equal(nextPath, tab.FilePath);
                Assert.Equal(dashboard.Id, tab.ScopeDashboardId);
                Assert.Same(tab, vm.SelectedTab);
                if (useByteNavigation)
                {
                    Assert.True(tab.ShowViewportContent);
                    Assert.Equal("new daily entry", Assert.Single(tab.VisibleLines).Text);
                    Assert.Equal(0, reader.BuildIndexCallCount);
                }
            }
            finally
            {
                groups.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(open, reload));
            }
        });

    [Fact]
    public Task ReloadInactiveDashboard_IndexesLocalMemberWhileItsUncProbeIsBlocked()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var active = new LogFileEntry { FilePath = workspace.WriteLog("active.log") };
            var local = new LogFileEntry { FilePath = workspace.WriteLog("local.log") };
            var remote = new LogFileEntry { FilePath = @"\\fixture\offline\remote.log" };
            var files = new StubLogFileRepository();
            foreach (var entry in new[] { active, local, remote })
                await files.AddAsync(entry);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Active", active));
            await groups.AddAsync(Dashboard("Target", remote, local));
            var probeStarted = NewSignal();
            var releaseProbe = NewSignal();
            var vm = workspace.Create(files, groups,
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Found)),
                probeFile: async (path, ct) =>
                {
                    if (path != remote.FilePath)
                        return DashboardFileProbeResult.Found;
                    probeStarted.TrySetResult();
                    await releaseProbe.Task.WaitAsync(ct);
                    return DashboardFileProbeResult.Missing;
                });
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var target = vm.Groups.Single(group => group.Id == "Target");
            var activeDashboard = vm.Groups.Single(group => group.Id == "Active");
            await vm.HandleDashboardGroupInvokedAsync(activeDashboard).WaitAsync(WaitLimit);
            var activeTab = vm.SelectedTab;
            var localReady = NewSignal();
            void ObserveLocalTab(object? sender, NotifyCollectionChangedEventArgs args)
            {
                if (args.NewItems?.OfType<LogTabViewModel>().FirstOrDefault(tab => tab.FileId == local.Id) is not { } tab)
                    return;
                tab.PropertyChanged += (_, change) =>
                {
                    if (change.PropertyName == nameof(tab.IsIndexReady) && tab.IsIndexReady)
                        localReady.TrySetResult();
                };
                if (tab.IsIndexReady)
                    localReady.TrySetResult();
            }
            vm.Tabs.CollectionChanged += ObserveLocalTab;
            var reload = vm.ReloadDashboardAsync(target);
            try
            {
                await Task.WhenAll(probeStarted.Task, localReady.Task).WaitAsync(WaitLimit);
                Assert.False(reload.IsCompleted);
                Assert.Equal(activeDashboard.Id, vm.ActiveDashboardId);
                Assert.Same(activeTab, vm.SelectedTab);
            }
            finally
            {
                releaseProbe.TrySetResult();
                vm.Tabs.CollectionChanged -= ObserveLocalTab;
                await WpfTestHost.DrainOwnedWorkAsync(reload);
            }
        });

    [Fact]
    public Task ImportView_CaseEquivalentFollowedPathReusesSavedFileId()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var seedPath = workspace.WriteLog("app.2026-dec-02.log");
            var nextPath = workspace.WriteLog("app.2026-Dec-03.log");
            var exportPath = Path.Combine(workspace.Root, "export.json");
            var exported = new LogFileEntry
            {
                FilePath = Path.Combine(workspace.Root, "app.2026-Dec-02.log"),
                DailyFilename = new(4, 11, "yyyy-MMM-dd")
            };
            using (AppPaths.BeginTestScope(rootPath: Path.Combine(workspace.Root, "Source")))
            {
                var sourceFiles = new JsonLogFileRepository();
                var sourceGroups = new JsonLogGroupRepository(sourceFiles);
                await sourceFiles.AddAsync(exported);
                await sourceGroups.AddAsync(Dashboard("Imported", exported));
                await sourceGroups.ExportViewAsync(exportPath);
            }

            var files = new JsonLogFileRepository();
            var groups = new JsonLogGroupRepository(files);
            var saved = new LogFileEntry { FilePath = seedPath };
            await files.AddAsync(saved);
            var dialog = new StubFileDialogService { OnShowOpenFileDialog = _ => new OpenFileDialogResult(true, [exportPath]) };
            var vm = workspace.Create(files, groups, dialog: dialog);
            await vm.InitializeAsync().WaitAsync(WaitLimit);

            await vm.ImportViewCommand.ExecuteAsync(null).WaitAsync(WaitLimit);

            Assert.Equal(saved.Id, Assert.Single(Assert.Single(await groups.GetAllAsync()).FileIds));
            var entry = Assert.Single(await files.GetAllAsync());
            Assert.Equal(saved.Id, entry.Id);
            Assert.Equal(seedPath, entry.FilePath);
            Assert.Equal(exported.DailyFilename, entry.DailyFilename);
            var dashboard = Assert.Single(vm.Groups);
            Assert.True(Member(dashboard, saved).FollowsDailyFilename);

            workspace.AdvanceDate();
            await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
            await vm.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);
            Assert.Equal(nextPath, Member(dashboard, saved).FilePath);
            var tab = Assert.Single(vm.FilteredTabs);
            Assert.Equal(saved.Id, tab.FileId);
            Assert.Equal(nextPath, tab.FilePath);
            Assert.True(tab.IsIndexReady);
        });

    [Fact]
    public Task RestoredCatalog_KeepsFollowedIdAndBothDashboardMemberships()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var firstPath = workspace.WriteLog("file.20261202.log");
            var secondPath = workspace.WriteLog("file.20261203.log");
            var thirdPath = workspace.WriteLog("file.20261204.log");
            var otherPath = workspace.WriteLog("other.log");
            ILogFileRepository files = new JsonLogFileRepository();
            var groups = new JsonLogGroupRepository(files);
            var daily = Follow(firstPath);
            await files.AddAsync(daily);
            await groups.AddAsync(Dashboard("First", daily));
            await groups.AddAsync(Dashboard("Second", daily));
            var catalogPath = Path.Combine(AppPaths.DataDirectory, "logfiles.json");
            var backupPath = catalogPath + ".backup";
            File.Copy(catalogPath, backupPath);
            var messages = new StubMessageBoxService();
            var vm = workspace.Create(files, groups, messages: messages, recovery: new BackupRecovery(backupPath));

            await vm.InitializeAsync();
            foreach (var group in vm.Groups)
                await vm.HandleDashboardGroupInvokedAsync(group).WaitAsync(WaitLimit);
            workspace.AdvanceDate();
            await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
            Assert.Equal(2, vm.Tabs.Count);
            Assert.All(vm.Tabs, tab =>
            {
                Assert.Equal(daily.Id, tab.FileId);
                Assert.Equal(secondPath, tab.FilePath);
            });
            await vm.DrainDashboardMemberRefreshAsync().WaitAsync(WaitLimit);

            await File.WriteAllTextAsync(catalogPath, "{");
            await vm.OpenFilePathAsync(otherPath).WaitAsync(WaitLimit);

            Assert.Equal("WeezTail Recovered Saved Data", messages.LastCaption);
            var recovered = Assert.IsType<LogFileEntry>(await files.GetByIdAsync(daily.Id));
            Assert.Equal(firstPath, recovered.FilePath);
            Assert.Equal(daily.DailyFilename, recovered.DailyFilename);
            var memberships = await groups.GetAllAsync();
            Assert.Equal(2, memberships.Count);
            Assert.All(memberships, group => Assert.Equal(daily.Id, Assert.Single(group.FileIds)));
            Assert.Null(await files.GetByPathAsync(secondPath));

            workspace.AdvanceDate();
            await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
            Assert.All(vm.Groups, group =>
            {
                var member = Assert.Single(group.MemberFiles);
                Assert.True(member.FollowsDailyFilename);
                Assert.Equal(thirdPath, member.FilePath);
                var tab = Assert.Single(vm.Tabs, tab => tab.ScopeDashboardId == group.Id);
                Assert.Equal(thirdPath, tab.FilePath);
                Assert.Equal(daily.Id, tab.FileId);
            });
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DefaultCatalogRecovery_RebuildsRolledOverMembershipAndReloadsIt(bool renameBeforeRecovery)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var firstPath = workspace.WriteLog("file.20261202.log");
            var secondPath = workspace.WriteLog("file.20261203.log");
            var thirdPath = workspace.WriteLog("file.20261204.log");
            var otherPath = workspace.WriteLog("other.log");
            ILogFileRepository files = new JsonLogFileRepository();
            var groups = new JsonLogGroupRepository(files);
            var daily = Follow(firstPath);
            daily.DisplayName = "Daily log";
            var originalDashboard = Dashboard("Daily", daily);
            await files.AddAsync(daily);
            await groups.AddAsync(originalDashboard);
            var messages = new StubMessageBoxService();
            var vm = workspace.Create(files, groups, messages: messages);
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            await vm.HandleDashboardGroupInvokedAsync(Assert.Single(vm.Groups)).WaitAsync(WaitLimit);
            workspace.AdvanceDate();
            await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
            await vm.DrainDashboardMemberRefreshAsync().WaitAsync(WaitLimit);
            var rolledTab = Assert.Single(vm.Tabs);
            Assert.Equal(daily.Id, rolledTab.FileId);
            Assert.Equal(secondPath, rolledTab.FilePath);

            var expectedName = daily.DisplayName;
            if (renameBeforeRecovery)
            {
                expectedName = "Renamed daily log";
                var member = Member(Assert.Single(vm.Groups), daily);
                await vm.RunViewActionAsync(() => vm.SetDashboardMemberDisplayNameAsync(member, expectedName)).WaitAsync(WaitLimit);
                Assert.Equal(expectedName, member.CustomDisplayName);
                Assert.Equal(expectedName, (await files.GetByIdAsync(daily.Id))?.DisplayName);
            }

            var catalogPath = Path.Combine(AppPaths.DataDirectory, "logfiles.json");
            await File.WriteAllTextAsync(catalogPath, "{");
            await vm.OpenFilePathAsync(otherPath).WaitAsync(WaitLimit);

            Assert.Equal("WeezTail Recovered Saved Data", messages.LastCaption);
            var quarantine = Assert.Single(Directory.GetFiles(AppPaths.DataDirectory, "logfiles.corrupt-*.json"));
            Assert.Equal("{", await File.ReadAllTextAsync(quarantine));
            Assert.True(File.Exists(quarantine + ".note.txt"));
            Assert.Equal(daily.Id, rolledTab.FileId);

            vm.Dispose();
            await WpfTestHost.DrainOwnedWorkAsync(vm.ShutdownTask);
            ILogFileRepository reloadedFiles = new JsonLogFileRepository();
            var reloadedGroups = new JsonLogGroupRepository(reloadedFiles);
            var entry = Assert.IsType<LogFileEntry>(await reloadedFiles.GetByIdAsync(daily.Id));
            Assert.Equal(firstPath, entry.FilePath);
            Assert.Equal(daily.DailyFilename, entry.DailyFilename);
            Assert.Equal(expectedName, entry.DisplayName);
            Assert.Null(await reloadedFiles.GetByPathAsync(secondPath));
            var savedDashboard = Assert.Single(await reloadedGroups.GetAllAsync());
            Assert.Equal(originalDashboard.Id, savedDashboard.Id);
            Assert.Equal(daily.Id, Assert.Single(savedDashboard.FileIds));

            var reloaded = workspace.Create(reloadedFiles, reloadedGroups);
            await reloaded.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(reloaded.Groups);
            await reloaded.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);
            Assert.Equal(expectedName, Member(dashboard, daily).CustomDisplayName);
            Assert.Equal(secondPath, Assert.Single(reloaded.Tabs).FilePath);
            workspace.AdvanceDate();
            await reloaded.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
            Assert.Equal(thirdPath, Member(dashboard, daily).FilePath);
            var nextTab = Assert.Single(reloaded.Tabs);
            Assert.Equal(daily.Id, nextTab.FileId);
            Assert.Equal(thirdPath, nextTab.FilePath);
            Assert.True(nextTab.IsIndexReady);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Rollover_KeepsTheOrdinaryMemberOnTheSharedTab(bool nextAlreadyOpen)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var daily = Follow(workspace.WriteLog("file.20261201.log"));
            var ordinary = new LogFileEntry { FilePath = workspace.WriteLog("file.20261202.log") };
            var nextPath = workspace.WriteLog("file.20261203.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(daily);
            await files.AddAsync(ordinary);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", daily, ordinary));
            var vm = workspace.Create(files, groups);
            await vm.InitializeAsync();
            var dashboard = Assert.Single(vm.Groups);
            await vm.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);
            var shared = Assert.Single(vm.FilteredTabs);
            Assert.Equal(daily.Id, shared.FileId);
            Assert.Equal(ordinary.FilePath, shared.FilePath);
            LogTabViewModel? next = null;
            if (nextAlreadyOpen)
            {
                await vm.OpenFilePathInScopeAsync(nextPath, dashboard.Id, activateTab: false).WaitAsync(WaitLimit);
                next = Assert.IsType<LogTabViewModel>(vm.FindTabInScope(nextPath, dashboard.Id));
            }

            workspace.AdvanceDate();
            await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);

            Assert.Equal(2, vm.FilteredTabs.Count());
            Assert.Same(shared, vm.FindTabInScope(ordinary.FilePath, dashboard.Id));
            Assert.Equal(ordinary.Id, shared.FileId);
            var advanced = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == nextPath);
            Assert.True(advanced.IsIndexReady);
            if (nextAlreadyOpen)
                Assert.Same(next, advanced);
            Assert.Equal(nextPath, Member(dashboard, daily).FilePath);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task BackgroundRetry_DoesNotBlockLocalNavigation(bool openMember, bool followLocalFile)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var daily = Follow(@"\\example.invalid\logs\file.20261202.log");
            var localPath = workspace.WriteLog("file.20261202.log");
            var local = followLocalFile ? Follow(localPath) : new LogFileEntry { FilePath = localPath };
            var files = new StubLogFileRepository();
            await files.AddAsync(daily);
            await files.AddAsync(local);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Remote", daily));
            await groups.AddAsync(Dashboard("Local", local));
            var probeStarted = NewSignal();
            var releaseProbe = NewSignal();
            var gateEnabled = 0;
            DashboardFileProbeResult FileStatus(string path) => path == daily.FilePath
                ? DashboardFileProbeResult.Missing : DashboardFileProbe.Probe(path);
            var vm = workspace.Create(files, groups,
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, pair => FileStatus(pair.Value))),
                probeFile: async (path, ct) =>
                {
                    if (path == daily.FilePath && Volatile.Read(ref gateEnabled) == 1)
                    {
                        probeStarted.TrySetResult();
                        await releaseProbe.Task.WaitAsync(ct);
                    }
                    return FileStatus(path);
                });
            await vm.InitializeAsync();
            var remoteDashboard = vm.Groups.Single(group => group.Id == "Remote");
            var localDashboard = vm.Groups.Single(group => group.Id == "Local");
            await vm.HandleDashboardGroupInvokedAsync(remoteDashboard).WaitAsync(WaitLimit);
            Assert.True(Assert.Single(vm.Tabs).HasLoadError);
            Volatile.Write(ref gateEnabled, 1);
            Task navigation = Task.CompletedTask;
            try
            {
                vm.RunTabLifecycleMaintenance();
                await probeStarted.Task.WaitAsync(WaitLimit);
                if (openMember)
                {
                    vm.ToggleGroupSelection(localDashboard);
                    navigation = vm.OpenDashboardMemberFileAsync(localDashboard, Member(localDashboard, local));
                }
                else
                {
                    navigation = vm.HandleDashboardGroupInvokedAsync(localDashboard);
                }

                await navigation.WaitAsync(WaitLimit);
                Assert.False(releaseProbe.Task.IsCompleted);
                Assert.False(vm.DrainDailyFilenameRefreshAsync().IsCompleted);
                Assert.Equal(localDashboard.Id, vm.ActiveDashboardId);
                Assert.Equal(local.FilePath, vm.SelectedTab?.FilePath);
                Assert.True(Assert.Single(vm.FilteredTabs).IsIndexReady);
            }
            finally
            {
                releaseProbe.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(navigation, vm.DrainDailyFilenameRefreshAsync()));
            }
        });

    [Fact]
    public Task BackgroundRetry_SharesUncProbeAcrossDashboardsWhileLocalRetryFinishes()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var remote = Follow(@"\\example.invalid\logs\file.20261202.log");
            var remoteAlias = Follow(@"\\EXAMPLE.invalid\Logs\FILE.20261201.LOG");
            var local = Follow(Path.Combine(workspace.Root, "file.20261202.log"));
            var files = new StubLogFileRepository();
            foreach (var file in new[] { remote, remoteAlias, local })
                await files.AddAsync(file);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Remote", remote));
            await groups.AddAsync(Dashboard("Remote alias", remoteAlias));
            await groups.AddAsync(Dashboard("Local", local));
            var probeStarted = NewSignal();
            var releaseProbe = new TaskCompletionSource<DashboardFileProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var remoteRetryCount = 0;
            var holdRemoteRetry = 0;
            DashboardFileProbeResult FileStatus(string path) => SameRemotePath(path)
                ? DashboardFileProbeResult.Missing : DashboardFileProbe.Probe(path);
            bool SameRemotePath(string path) => string.Equals(remote.FilePath, path, StringComparison.OrdinalIgnoreCase);
            var vm = workspace.Create(files, groups, encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, pair => FileStatus(pair.Value))),
                probeFile: (path, _) =>
                {
                    if (!SameRemotePath(path) || Volatile.Read(ref holdRemoteRetry) == 0)
                        return Task.FromResult(FileStatus(path));

                    Interlocked.Increment(ref remoteRetryCount);
                    probeStarted.TrySetResult();
                    return releaseProbe.Task;
                });
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var remoteDashboard = vm.Groups.Single(group => group.Id == "Remote");
            var aliasDashboard = vm.Groups.Single(group => group.Id == "Remote alias");
            var localDashboard = vm.Groups.Single(group => group.Id == "Local");
            foreach (var dashboard in new[] { remoteDashboard, aliasDashboard, localDashboard })
            {
                await vm.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);
                Assert.True(Assert.Single(vm.FilteredTabs).HasLoadError);
                Assert.Equal(DashboardLoadPhase.Failed, dashboard.LoadProgress.Phase);
            }
            Assert.True(SameRemotePath(Member(aliasDashboard, remoteAlias).FilePath));
            var localTab = Assert.Single(vm.FilteredTabs);

            // A completed missing result must leave both tabs eligible for a later retry.
            vm.RunTabLifecycleMaintenance();
            await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
            Assert.All(vm.Tabs, tab => Assert.True(tab.HasLoadError));

            var localReady = NewSignal();
            void OnLocalProgress(object? sender, PropertyChangedEventArgs args)
            {
                if (localDashboard.LoadProgress.Phase == DashboardLoadPhase.Ready)
                    localReady.TrySetResult();
            }
            localDashboard.PropertyChanged += OnLocalProgress;
            try
            {
                Volatile.Write(ref holdRemoteRetry, 1);
                vm.RunTabLifecycleMaintenance();
                await probeStarted.Task.WaitAsync(WaitLimit);
                Assert.True(localTab.HasLoadError);

                Assert.Equal(local.FilePath, workspace.WriteLog("file.20261202.log"));
                for (var tick = 0; tick < 3; tick++)
                {
                    vm.RunTabLifecycleMaintenance();
                    await WpfTestHost.FlushAsync().WaitAsync(WaitLimit);
                }
                await localReady.Task.WaitAsync(WaitLimit);

                Assert.False(releaseProbe.Task.IsCompleted);
                Assert.False(vm.DrainDailyFilenameRefreshAsync().IsCompleted);
                Assert.Equal(1, Volatile.Read(ref remoteRetryCount));
                Assert.Equal(DashboardLoadPhase.Failed, remoteDashboard.LoadProgress.Phase);
                Assert.Equal(DashboardLoadPhase.Failed, aliasDashboard.LoadProgress.Phase);
                Assert.Same(localTab, Assert.Single(vm.FilteredTabs));
                Assert.True(localTab.IsIndexReady);

                releaseProbe.SetResult(DashboardFileProbeResult.Found);
                await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
                foreach (var dashboard in new[] { remoteDashboard, aliasDashboard, localDashboard })
                {
                    Assert.Equal(DashboardLoadPhase.Ready, dashboard.LoadProgress.Phase);
                    Assert.Equal(1, dashboard.LoadProgress.Ready);
                    Assert.Equal(0, dashboard.LoadProgress.Failed);
                    Assert.True(Assert.Single(vm.Tabs, tab => tab.ScopeDashboardId == dashboard.Id).IsIndexReady);
                }
                Assert.Equal(1, Volatile.Read(ref remoteRetryCount));
            }
            finally
            {
                localDashboard.PropertyChanged -= OnLocalProgress;
                releaseProbe.TrySetResult(DashboardFileProbeResult.Missing);
                await WpfTestHost.DrainOwnedWorkAsync(vm.DrainDailyFilenameRefreshAsync());
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Rollover_DoesNotBlockLocalNavigationWhileRemoteFileOpens(bool openMember)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var remote = Follow(@"\\example.invalid\logs\file.20261202.log");
            var remoteNext = @"\\example.invalid\logs\file.20261203.log";
            var local = Follow(workspace.WriteLog("file.20261202.log"));
            var localNext = workspace.WriteLog("file.20261203.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(remote);
            await files.AddAsync(local);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Remote", remote));
            await groups.AddAsync(Dashboard("Local", local));
            var reader = new GatedReader();
            var remoteGate = reader.AddGate(remoteNext, new FileNotFoundException());
            var vm = workspace.Create(files, groups, reader: reader, encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, pair => FileStatus(pair.Value))),
                probeFile: (path, _) => Task.FromResult(FileStatus(path)));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var remoteDashboard = vm.Groups.Single(group => group.Id == "Remote");
            var localDashboard = vm.Groups.Single(group => group.Id == "Local");
            await vm.HandleDashboardGroupInvokedAsync(remoteDashboard).WaitAsync(WaitLimit);
            Assert.True(Assert.Single(vm.Tabs).HasLoadError);

            Task navigation = Task.CompletedTask;
            try
            {
                workspace.AdvanceDate();
                await remoteGate.Started.Task.WaitAsync(WaitLimit);
                if (openMember)
                {
                    vm.ToggleGroupSelection(localDashboard);
                    navigation = vm.OpenDashboardMemberFileAsync(localDashboard, Member(localDashboard, local));
                }
                else
                {
                    navigation = vm.HandleDashboardGroupInvokedAsync(localDashboard);
                }

                await navigation.WaitAsync(WaitLimit);
                Assert.False(vm.DrainDailyFilenameRefreshAsync().IsCompleted);
                Assert.False(remoteGate.Release.Task.IsCompleted);
                Assert.Equal(localNext, Member(localDashboard, local).FilePath);
                Assert.Equal(localDashboard.Id, vm.ActiveDashboardId);
                var tab = Assert.Single(vm.FilteredTabs);
                Assert.Equal(localNext, tab.FilePath);
                Assert.True(tab.IsIndexReady);
                Assert.Same(tab, vm.SelectedTab);
            }
            finally
            {
                remoteGate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(navigation, vm.DrainDailyFilenameRefreshAsync()));
            }

            DashboardFileProbeResult FileStatus(string path) => path == remote.FilePath || path == remoteNext
                ? DashboardFileProbeResult.Missing : DashboardFileProbe.Probe(path);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Rollover_TreeMemberNavigationWorksWhileUncReadIsPending(bool navigateAway)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var remote = Follow(@"\\example.invalid\logs\file.20261202.log");
            var remoteNext = @"\\example.invalid\logs\file.20261203.log";
            var local = new LogFileEntry { FilePath = workspace.WriteLog("local.log") };
            var other = new LogFileEntry { FilePath = workspace.WriteLog("other.log") };
            var files = new StubLogFileRepository();
            foreach (var file in new[] { remote, local, other })
                await files.AddAsync(file);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", remote, local));
            await groups.AddAsync(Dashboard("Other", other));
            var reader = new GatedReader();
            var gate = reader.AddGate(remoteNext);
            var localGate = navigateAway ? reader.AddGate(local.FilePath) : null;
            var vm = workspace.Create(files, groups, reader: reader, encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Found)),
                probeFile: (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var mixed = vm.Groups.Single(group => group.Id == "Mixed");
            var otherDashboard = vm.Groups.Single(group => group.Id == "Other");
            vm.ToggleGroupSelection(mixed);
            await vm.OpenDashboardMemberFileAsync(mixed, Member(mixed, remote)).WaitAsync(WaitLimit);
            var localSelected = NewSignal();
            void OnSelectionChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(MainViewModel.SelectedTab) && vm.SelectedTab?.FilePath == local.FilePath)
                    localSelected.TrySetResult();
            }
            vm.PropertyChanged += OnSelectionChanged;
            Task earlierNavigation = Task.CompletedTask;
            Task laterNavigation = Task.CompletedTask;
            try
            {
                workspace.AdvanceDate();
                await gate.Started.Task.WaitAsync(WaitLimit);
                if (localGate != null)
                {
                    earlierNavigation = vm.OpenDashboardMemberFileAsync(mixed, Member(mixed, local));
                    await localGate.Started.Task.WaitAsync(WaitLimit);
                    Assert.False(earlierNavigation.IsCompleted);
                    laterNavigation = vm.HandleDashboardGroupInvokedAsync(otherDashboard);
                    await laterNavigation.WaitAsync(WaitLimit);

                    localGate.Release.TrySetResult();
                    await earlierNavigation.WaitAsync(WaitLimit);
                    Assert.Equal(otherDashboard.Id, vm.ActiveDashboardId);
                    Assert.Equal(other.FilePath, vm.SelectedTab?.FilePath);
                    Assert.False(gate.Release.Task.IsCompleted);
                    return;
                }

                var view = new DashboardTreeView { DataContext = vm };
                var row = new Border { DataContext = Member(mixed, local), Tag = mixed };
                var handler = typeof(DashboardTreeView).GetMethod("OpenMemberFile_Click", BindingFlags.Instance | BindingFlags.NonPublic)!;
                row.MouseLeftButtonUp += handler.CreateDelegate<MouseButtonEventHandler>(view);
                var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.MouseLeftButtonUpEvent };
                row.RaiseEvent(click);
                Assert.True(click.Handled);
                await localSelected.Task.WaitAsync(WaitLimit);
                Assert.Equal(mixed.Id, vm.ActiveDashboardId);
                Assert.True(vm.SelectedTab!.IsIndexReady);
                Assert.False(vm.FindTabInScope(remoteNext, mixed.Id)!.IsIndexReady);
                Assert.False(gate.Release.Task.IsCompleted);

            }
            finally
            {
                vm.PropertyChanged -= OnSelectionChanged;
                localGate?.Release.TrySetResult();
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(earlierNavigation, laterNavigation, vm.DrainDailyFilenameRefreshAsync()));
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReopenDashboard_ReadsSameLengthEditWithoutReplacingOtherDashboardSession(bool unload)
        => WpfTestHost.RunAsync(async ct =>
        {
            await using var workspace = new DailyWorkspace();
            var file = Follow(workspace.WriteLog("file.20261202.log"));
            var prefix = new string('a', 80) + "\n";
            var suffix = "\n" + new string('z', 80) + "\n";
            await File.WriteAllTextAsync(file.FilePath, prefix + "old" + suffix, ct);
            var files = new StubLogFileRepository();
            await files.AddAsync(file);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("First", file));
            await groups.AddAsync(Dashboard("Other", file));
            var vm = workspace.Create(files, groups, useByteNavigation: true);
            await vm.InitializeAsync().WaitAsync(WaitLimit, ct);
            var first = vm.Groups.Single(group => group.Name == "First");
            var other = vm.Groups.Single(group => group.Name == "Other");
            await vm.HandleDashboardGroupInvokedAsync(other).WaitAsync(WaitLimit, ct);
            var otherTab = Assert.IsType<LogTabViewModel>(vm.SelectedTab);
            var otherSession = otherTab.ActiveSession;
            await vm.HandleDashboardGroupInvokedAsync(first).WaitAsync(WaitLimit, ct);
            var original = Assert.IsType<LogTabViewModel>(vm.SelectedTab);
            await ByteFileSessionTests.WaitForStateAsync(original, () => original.ShowViewportContent, ct);
            Assert.Equal("old", original.VisibleLines[1].Text);
            var originalSession = original.ActiveSession;

            await using (var stream = new FileStream(file.FilePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.Position = prefix.Length;
                await stream.WriteAsync("new"u8.ToArray(), ct);
            }

            if (unload)
            {
                await vm.UnloadDashboardAsync(first).WaitAsync(WaitLimit, ct);
                Assert.True(originalSession.ShutdownTask.IsCompletedSuccessfully);
                Assert.Null(originalSession.ReadableSnapshot);
                await vm.HandleDashboardGroupInvokedAsync(first).WaitAsync(WaitLimit, ct);
            }
            else
                await vm.ReloadDashboardAsync(first).WaitAsync(WaitLimit, ct);

            var replacement = Assert.IsType<LogTabViewModel>(vm.SelectedTab);
            await ByteFileSessionTests.WaitForStateAsync(replacement, () => replacement.ShowViewportContent, ct);
            Assert.NotSame(originalSession, replacement.ActiveSession);
            Assert.True(originalSession.IsShutdownOrDisposed);
            Assert.Equal("new", replacement.VisibleLines[1].Text);
            Assert.Same(otherTab, vm.FindTabInScope(file.FilePath, other.Id));
            Assert.Same(otherSession, otherTab.ActiveSession);
            Assert.False(otherSession.IsShutdownOrDisposed);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task ReopenDashboard_RecoversPausedDailyFileAndContinuesTailing(bool unload, bool shared)
        => WpfTestHost.RunAsync(async () =>
        {
            using var tail = new StubFileTailService();
            await using var workspace = new DailyWorkspace();
            var file = Follow(workspace.WriteLog("file.20261202.log"));
            var next = Path.Combine(workspace.Root, "file.20261203.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(file);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Daily", file));
            if (shared)
                await groups.AddAsync(Dashboard("Other", file));

            var fail = 0;
            var vm = workspace.Create(files, groups, useByteNavigation: true, tailService: tail,
                metadata: path => Interlocked.Exchange(ref fail, 0) == 1
                    ? throw new InvalidOperationException("Simulated refresh failure")
                    : File.GetLastWriteTime(path));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var group = vm.Groups.Single(item => item.Name == "Daily");
            await vm.HandleDashboardGroupInvokedAsync(group).WaitAsync(WaitLimit);
            File.WriteAllText(next, "first\npart");
            workspace.AdvanceDate();
            await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
            var old = vm.FindTabInScope(next, group.Id)!;
            var session = old.ActiveSession;
            var paused = NewSignal();
            old.PropertyChanged += (_, _) => { if (old.IsAutomaticReloadPaused) paused.TrySetResult(); };
            File.AppendAllText(next, "ial\nthird\n");
            Interlocked.Exchange(ref fail, 1);
            tail.RaiseFileRotated(next);
            await paused.Task.WaitAsync(WaitLimit);
            Assert.Equal(DashboardLoadPhase.Failed, group.LoadProgress.Phase);
            Assert.Equal(10, old.FileSizeBytes);
            Assert.Equal("10 bytes", Assert.Single(group.MemberFiles).FileSizeText);
            Assert.Equal("part", old.VisibleLines.Last().Text);

            LogTabViewModel? other = null;
            if (shared)
            {
                var otherId = vm.Groups.Single(item => item != group).Id;
                await vm.OpenFilePathInScopeAsync(next, otherId, activateTab: false).WaitAsync(WaitLimit);
                other = Assert.IsType<LogTabViewModel>(vm.FindTabInScope(next, otherId));
                Assert.NotSame(session, other.ActiveSession);
                Assert.False(other.IsAutomaticReloadPaused);
                Assert.Equal(20, other.FileSizeBytes);
            }

            if (unload)
            {
                await vm.UnloadDashboardAsync(group).WaitAsync(WaitLimit);
                await vm.HandleDashboardGroupInvokedAsync(group).WaitAsync(WaitLimit);
            }
            else
                await vm.ReloadDashboardAsync(group).WaitAsync(WaitLimit);

            await vm.DrainDashboardMemberRefreshAsync().WaitAsync(WaitLimit);
            var tab = vm.FindTabInScope(next, group.Id)!;
            Assert.NotSame(old, tab);
            Assert.NotSame(session, tab.ActiveSession);
            if (other != null)
                Assert.NotSame(other.ActiveSession, tab.ActiveSession);
            Assert.False(tab.IsAutomaticReloadPaused);
            Assert.Equal(DashboardLoadPhase.Ready, group.LoadProgress.Phase);
            Assert.Equal(20, tab.FileSizeBytes);
            Assert.Equal("20 bytes", Assert.Single(group.MemberFiles).FileSizeText);
            Assert.Equal(new[] { "first", "partial", "third" }, tab.VisibleLines.Select(line => line.Text));

            var advanced = NewSignal();
            tab.PropertyChanged += (_, _) =>
            {
                if (tab.FileSizeBytes == 27 && tab.ShowViewportContent)
                    advanced.TrySetResult();
            };
            var otherAdvanced = NewSignal();
            if (other != null)
                other.PropertyChanged += (_, _) => { if (other.FileSizeBytes == 27) otherAdvanced.TrySetResult(); };
            File.AppendAllText(next, "fourth\n");
            tail.RaiseLinesAppended(next);
            await advanced.Task.WaitAsync(WaitLimit);
            if (other != null)
                await otherAdvanced.Task.WaitAsync(WaitLimit);
            Assert.Equal("fourth", tab.VisibleLines.Last().Text);
            Assert.All(vm.Tabs, item => Assert.Equal(27, item.FileSizeBytes));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Rollover_ReplacesLocalTabInSameDashboardWhileFirstUncTabIsPending(bool missingAtRollover)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var remote = Follow(@"\\example.invalid\logs\file.20261202.log");
            var remoteNext = @"\\example.invalid\logs\file.20261203.log";
            var local = Follow(workspace.WriteLog("file.20261202.log"));
            var localNext = Path.Combine(workspace.Root, "file.20261203.log");
            if (!missingAtRollover)
                workspace.WriteLog("file.20261203.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(remote);
            await files.AddAsync(local);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", remote, local));
            var reader = new GatedReader();
            var gate = reader.AddGate(remoteNext);
            if (missingAtRollover)
                reader.AddGate(localNext, new FileNotFoundException()).Release.SetResult();
            var vm = workspace.Create(files, groups, reader: reader, encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Found)),
                probeFile: (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            await vm.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);
            Assert.Equal(new[] { remote.FilePath, local.FilePath }, vm.FilteredTabs.Select(tab => tab.FilePath));
            Assert.All(vm.FilteredTabs, tab => Assert.True(tab.IsIndexReady));
            var oldLocal = Assert.IsType<LogTabViewModel>(vm.FindTabInScope(local.FilePath, dashboard.Id));
            vm.SelectedTab = oldLocal;

            var localReplaced = NewSignal();
            void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs args)
            {
                if (args.OldItems?.Contains(oldLocal) == true)
                    localReplaced.TrySetResult();
            }
            vm.Tabs.CollectionChanged += OnTabsChanged;
            try
            {
                workspace.AdvanceDate();
                await gate.Started.Task.WaitAsync(WaitLimit);
                await localReplaced.Task.WaitAsync(WaitLimit);
                Assert.False(gate.Release.Task.IsCompleted);
                Assert.False(vm.DrainDailyFilenameRefreshAsync().IsCompleted);
                Assert.False(Assert.Single(vm.FilteredTabs, tab => tab.FilePath == remoteNext).IsIndexReady);
                var localTab = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == localNext);
                if (missingAtRollover)
                {
                    Assert.True(localTab.HasLoadError);
                    var recovered = NewSignal();
                    localTab.PropertyChanged += (_, _) => { if (localTab.IsIndexReady) recovered.TrySetResult(); };
                    workspace.WriteLog("file.20261203.log");
                    vm.RunTabLifecycleMaintenance();
                    await recovered.Task.WaitAsync(WaitLimit);
                    Assert.False(gate.Release.Task.IsCompleted);
                }
                Assert.True(localTab.IsIndexReady);
                Assert.Same(localTab, vm.SelectedTab);

                gate.Release.SetResult();
                await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
                Assert.Equal(new[] { remoteNext, localNext }, vm.FilteredTabs.Select(tab => tab.FilePath));
                Assert.All(vm.FilteredTabs, tab => Assert.True(tab.IsIndexReady));
                Assert.Equal(2, vm.Tabs.Count);
                Assert.Same(localTab, vm.SelectedTab);
                Assert.Equal(DashboardLoadPhase.Ready, dashboard.LoadProgress.Phase);
                Assert.Equal(2, dashboard.LoadProgress.Ready);
                Assert.Equal(2, dashboard.LoadProgress.Settled);
                Assert.Equal(0, dashboard.LoadProgress.Failed);
            }
            finally
            {
                vm.Tabs.CollectionChanged -= OnTabsChanged;
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(vm.DrainDailyFilenameRefreshAsync());
            }
        });

    [Fact]
    public Task Rollover_LocalFollowingCanBeClearedWhileUnchangedUncReadIsPending()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var remote = Follow(@"\\example.invalid\logs\file.20261202.log");
            var remoteNext = @"\\example.invalid\logs\file.20261203.log";
            var local = Follow(workspace.WriteLog("file.20261202.log"));
            var localNext = workspace.WriteLog("file.20261203.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(remote);
            await files.AddAsync(local);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", remote, local));
            var reader = new GatedReader();
            var gate = reader.AddGate(remoteNext);
            var vm = workspace.Create(files, groups, reader: reader, encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Found)),
                probeFile: (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            await vm.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);

            var rolledOver = NewSignal();
            var reverted = NewSignal();
            void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs args)
            {
                if (args.OldItems?.OfType<LogTabViewModel>().Any(tab => tab.FilePath == local.FilePath) == true)
                    rolledOver.TrySetResult();
                if (args.OldItems?.OfType<LogTabViewModel>().Any(tab => tab.FilePath == localNext) == true)
                    reverted.TrySetResult();
            }
            vm.Tabs.CollectionChanged += OnTabsChanged;
            Task toggle = Task.CompletedTask;
            try
            {
                workspace.AdvanceDate();
                await Task.WhenAll(gate.Started.Task, rolledOver.Task).WaitAsync(WaitLimit);
                toggle = vm.ToggleDailyFilenameAsync(local.Id);
                await reverted.Task.WaitAsync(WaitLimit);

                Assert.False(gate.Release.Task.IsCompleted);
                Assert.False(gate.Canceled.Task.IsCompleted);
                Assert.False(Member(dashboard, local).FollowsDailyFilename);
                Assert.Equal(local.FilePath, Member(dashboard, local).FilePath);
                Assert.True(Assert.Single(vm.FilteredTabs, tab => tab.FilePath == local.FilePath).IsIndexReady);

                gate.Release.TrySetResult();
                await toggle.WaitAsync(WaitLimit);
                Assert.Equal(new[] { remoteNext, local.FilePath }, vm.FilteredTabs.Select(tab => tab.FilePath));
                Assert.All(vm.FilteredTabs, tab => Assert.True(tab.IsIndexReady));
            }
            finally
            {
                vm.Tabs.CollectionChanged -= OnTabsChanged;
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(toggle, vm.DrainDailyFilenameRefreshAsync()));
            }
        });

    [Fact]
    public Task Rollover_SecondDateSupersedesAnUncReadThatHasNotReturned()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var remote = Follow(@"\\example.invalid\logs\file.20261201.log");
            var remoteMiddle = @"\\example.invalid\logs\file.20261202.log";
            var remoteLast = @"\\example.invalid\logs\file.20261203.log";
            var local = new LogFileEntry { FilePath = workspace.WriteLog("archive.log") };
            workspace.WriteLog("archive.20261201.log");
            workspace.WriteLog("archive.20261202.log");
            var localLast = workspace.WriteLog("archive.20261203.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(remote);
            await files.AddAsync(local);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", remote, local));
            var reader = new GatedReader();
            var gate = reader.AddGate(remoteMiddle);
            var vm = workspace.Create(files, groups, reader: reader, encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Found)),
                probeFile: (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            await vm.ApplyDashboardModifierAsync(dashboard, 1,
                new ReplacementPattern { FindPattern = ".log", ReplacePattern = ".{yyyyMMdd}.log" }).WaitAsync(WaitLimit);
            var originalRemote = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == remote.FilePath);
            vm.TogglePinTab(originalRemote);
            var staleWorker = Task.CompletedTask;
            try
            {
                workspace.AdvanceDate();
                await gate.Started.Task.WaitAsync(WaitLimit);
                staleWorker = Assert.Single(vm.Tabs, tab => tab.FilePath == remoteMiddle).ActiveSession.ShutdownTask;

                workspace.AdvanceDate();
                await gate.Canceled.Task.WaitAsync(WaitLimit);
                await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);

                Assert.False(gate.Release.Task.IsCompleted);
                Assert.False(staleWorker.IsCompleted);
                Assert.Equal(remoteLast, Member(dashboard, remote).FilePath);
                Assert.Equal(localLast, Member(dashboard, local).FilePath);
                var newestTabs = vm.FilteredTabs.ToArray();
                Assert.Equal(new[] { remoteLast, localLast }, newestTabs.Select(tab => tab.FilePath));
                Assert.All(newestTabs, tab => Assert.True(tab.IsIndexReady));
                Assert.True(newestTabs[0].IsPinned);
                Assert.Equal(newestTabs.Length, vm.Tabs.Count);
                var selected = vm.SelectedTab;

                gate.Release.TrySetResult();
                await staleWorker.WaitAsync(WaitLimit);
                Assert.Equal(newestTabs, vm.FilteredTabs.ToArray());
                Assert.Same(selected, vm.SelectedTab);
            }
            finally
            {
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(staleWorker, vm.DrainDailyFilenameRefreshAsync()));
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Rollover_RespectsDashboardReloadAndUnloadWhileAnUncReadDrains(bool reload)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var remote = Follow(@"\\example.invalid\logs\file.20261202.log");
            var nextRemote = @"\\example.invalid\logs\file.20261203.log";
            var files = new StubLogFileRepository();
            await files.AddAsync(remote);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Remote", remote));
            var reader = new GatedReader();
            var gate = reader.AddGate(remote.FilePath);
            var reloadedRead = reload ? reader.AddGate(nextRemote) : null;
            var vm = workspace.Create(files, groups, reader: reader, encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Found)),
                probeFile: (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            var nextRowPublished = NewSignal();
            void OnMembersChanged(object? sender, NotifyCollectionChangedEventArgs args)
            {
                if (dashboard.MemberFiles.Any(member => member.FilePath == nextRemote))
                    nextRowPublished.TrySetResult();
            }
            dashboard.MemberFiles.CollectionChanged += OnMembersChanged;
            var open = vm.HandleDashboardGroupInvokedAsync(dashboard);
            Task transition = Task.CompletedTask;
            try
            {
                await gate.Started.Task.WaitAsync(WaitLimit);
                transition = reload ? vm.ReloadDashboardAsync(dashboard) : vm.UnloadDashboardAsync(dashboard);
                await gate.Canceled.Task.WaitAsync(WaitLimit);
                workspace.AdvanceDate();
                await nextRowPublished.Task.WaitAsync(WaitLimit);
                Assert.False(transition.IsCompleted);
                gate.Release.TrySetResult();
                if (reloadedRead != null)
                {
                    await reloadedRead.Started.Task.WaitAsync(WaitLimit);
                    Assert.False(transition.IsCompleted);
                    reloadedRead.Release.TrySetResult();
                }
                await Task.WhenAll(open, transition, vm.DrainDailyFilenameRefreshAsync()).WaitAsync(WaitLimit);

                if (reload)
                {
                    var tab = Assert.Single(vm.Tabs);
                    Assert.Equal(nextRemote, tab.FilePath);
                    Assert.True(tab.IsIndexReady);
                    Assert.Same(tab, vm.SelectedTab);
                }
                else
                {
                    Assert.False(vm.IsDashboardLoading);
                    Assert.Empty(vm.Tabs);
                    Assert.Null(vm.ActiveDashboardId);
                }
            }
            finally
            {
                dashboard.MemberFiles.CollectionChanged -= OnMembersChanged;
                gate.Release.TrySetResult();
                reloadedRead?.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(open, transition, vm.DrainDailyFilenameRefreshAsync()));
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Rollover_ReplaysAnOpenAlreadySubmittedFromPickerOrDrop(bool dropFile)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var member = Follow(workspace.WriteLog("file.20261202.log"));
            var nextPath = workspace.WriteLog("file.20261203.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(member);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Daily", member));
            var reader = new GatedReader();
            var gate = reader.AddGate(member.FilePath);
            var dialog = new StubFileDialogService
            {
                OnShowOpenFileDialog = _ => new OpenFileDialogResult(true, [member.FilePath])
            };
            var vm = workspace.Create(files, groups, reader: reader, dialog: dialog);
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            vm.ToggleGroupSelection(dashboard);
            var window = dropFile ? new MainWindow { DataContext = vm } : null;
            var opening = OpenFromPickerOrDropAsync(vm, window, member.FilePath);
            Task oldSessionWork = Task.CompletedTask;
            try
            {
                await gate.Started.Task.WaitAsync(WaitLimit);
                var oldTab = Assert.Single(vm.Tabs);
                Assert.Equal(member.FilePath, oldTab.FilePath);
                Assert.False(oldTab.IsIndexReady);
                oldSessionWork = oldTab.ActiveSession.ShutdownTask;

                workspace.AdvanceDate();
                await gate.Canceled.Task.WaitAsync(WaitLimit);
                await Task.WhenAll(opening, vm.DrainDailyFilenameRefreshAsync()).WaitAsync(WaitLimit);

                Assert.False(gate.Release.Task.IsCompleted);
                Assert.False(oldSessionWork.IsCompleted);
                Assert.True(oldTab.IsShutdownOrDisposed);
                Assert.Equal(nextPath, Member(dashboard, member).FilePath);
                var replacement = Assert.Single(vm.Tabs);
                Assert.Equal(nextPath, replacement.FilePath);
                Assert.Equal(dashboard.Id, replacement.ScopeDashboardId);
                Assert.Equal(member.Id, replacement.FileId);
                Assert.True(replacement.IsIndexReady);
                Assert.Same(replacement, vm.SelectedTab);

                gate.Release.SetResult();
                await oldSessionWork.WaitAsync(WaitLimit);
                Assert.Same(replacement, Assert.Single(vm.Tabs));
                Assert.Same(replacement, vm.SelectedTab);
            }
            finally
            {
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(opening, oldSessionWork, vm.DrainDailyFilenameRefreshAsync()));
                window?.Close();
            }
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public Task Rollover_OpensClosedLocalMemberFromPickerOrDropWhileUncIsBlocked(bool dropFile, bool usePreviousPath)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var active = Follow(@"\\example.invalid\logs\open.20261202.log");
            var closed = Follow(workspace.WriteLog("shut.20261202.log"));
            var activeNext = @"\\example.invalid\logs\open.20261203.log";
            var closedNext = workspace.WriteLog("shut.20261203.log");
            var requestedPath = usePreviousPath ? closed.FilePath : closedNext;
            var dialog = new StubFileDialogService
            {
                OnShowOpenFileDialog = _ => new OpenFileDialogResult(true, [requestedPath])
            };
            var files = new StubLogFileRepository();
            await files.AddAsync(active);
            await files.AddAsync(closed);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Daily", active, closed));
            var reader = new GatedReader();
            var gate = reader.AddGate(activeNext);
            var vm = workspace.Create(files, groups, reader: reader, dialog: dialog,
                encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Found)),
                probeFile: (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            vm.ToggleGroupSelection(dashboard);
            await vm.OpenDashboardMemberFileAsync(dashboard, Member(dashboard, active)).WaitAsync(WaitLimit);
            Assert.Equal(active.FilePath, Assert.Single(vm.Tabs).FilePath);

            var window = dropFile ? new MainWindow { DataContext = vm } : null;
            Task opening = Task.CompletedTask;
            try
            {
                workspace.AdvanceDate();
                await gate.Started.Task.WaitAsync(WaitLimit);
                Assert.Equal(closedNext, Member(dashboard, closed).FilePath);
                Assert.Null(vm.FindTabInScope(closedNext, dashboard.Id));
                opening = OpenFromPickerOrDropAsync(vm, window, requestedPath);
                await opening.WaitAsync(WaitLimit);

                Assert.False(gate.Release.Task.IsCompleted);
                Assert.False(vm.DrainDailyFilenameRefreshAsync().IsCompleted);
                Assert.False(Assert.Single(vm.FilteredTabs, tab => tab.FilePath == activeNext).IsIndexReady);
                Assert.True(vm.AreLoadAffectingActionsEnabled);
                Assert.True(vm.AreDashboardNavigationActionsEnabled);

                var opened = Assert.Single(vm.Tabs, tab => tab.FilePath == closedNext);
                Assert.Equal(closed.Id, opened.FileId);
                Assert.Equal(dashboard.Id, opened.ScopeDashboardId);
                Assert.True(opened.IsIndexReady);
                Assert.Same(opened, vm.SelectedTab);
                Assert.Null(vm.FindTabInScope(closed.FilePath, dashboard.Id));

                gate.Release.SetResult();
                await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
                Assert.Equal(new[] { activeNext, closedNext }, vm.FilteredTabs.Select(tab => tab.FilePath));
                Assert.Same(opened, vm.SelectedTab);
                Assert.Equal(2, vm.Tabs.Count);
            }
            finally
            {
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(opening, vm.DrainDailyFilenameRefreshAsync()));
                window?.Close();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Rollover_AdHocPickerOrDropKeepsTheRequestedArchive(bool dropFile)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var member = Follow(workspace.WriteLog("file.20261202.log"));
            var nextPath = workspace.WriteLog("file.20261203.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(member);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Daily", member));
            var reader = new GatedReader();
            var gate = reader.AddGate(nextPath);
            var dialog = new StubFileDialogService
            {
                OnShowOpenFileDialog = _ => new OpenFileDialogResult(true, [member.FilePath])
            };
            var vm = workspace.Create(files, groups, reader: reader, dialog: dialog);
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            await vm.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);
            Assert.Equal(member.FilePath, Assert.Single(vm.FilteredTabs).FilePath);
            vm.ShowAdHocTabsCommand.Execute(null);
            Assert.Null(vm.ActiveDashboardId);

            var window = dropFile ? new MainWindow { DataContext = vm } : null;
            Task opening = Task.CompletedTask;
            try
            {
                workspace.AdvanceDate();
                await gate.Started.Task.WaitAsync(WaitLimit);
                opening = OpenFromPickerOrDropAsync(vm, window, member.FilePath);
                await opening.WaitAsync(WaitLimit);

                Assert.False(gate.Release.Task.IsCompleted);
                Assert.False(vm.DrainDailyFilenameRefreshAsync().IsCompleted);
                var archive = Assert.Single(vm.FilteredTabs);
                Assert.Equal(member.FilePath, archive.FilePath);
                Assert.Null(archive.ScopeDashboardId);
                Assert.True(archive.IsIndexReady);
                Assert.Same(archive, vm.SelectedTab);
                Assert.Null(vm.ActiveDashboardId);

                gate.Release.SetResult();
                await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
                Assert.True(Assert.Single(vm.Tabs, tab => tab.ScopeDashboardId == dashboard.Id).IsIndexReady);
                Assert.NotNull(vm.FindTabInScope(nextPath, dashboard.Id));
                Assert.Same(archive, Assert.Single(vm.FilteredTabs));
                Assert.Same(archive, vm.SelectedTab);
                Assert.Null(vm.ActiveDashboardId);
            }
            finally
            {
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(opening, vm.DrainDailyFilenameRefreshAsync()));
                window?.Close();
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DateShift_LocalFileLoadsWhileUncReplacementIsPending(bool clear)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var remote = Follow(@"\\example.invalid\logs\file.20261202.log");
            var remoteArchive = @"\\example.invalid\logs\file.20261201.log";
            var local = Follow(workspace.WriteLog("file.20261202.log"));
            var localArchive = workspace.WriteLog("file.20261201.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(remote);
            await files.AddAsync(local);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", remote, local));
            var reader = new GatedReader();
            var vm = workspace.Create(files, groups, reader: reader, encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Found)),
                probeFile: (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            if (clear)
                await vm.ApplyDashboardTreeModifierAsync(dashboard, 1, [], isAdHoc: false).WaitAsync(WaitLimit);
            else
                await vm.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);

            var oldRemote = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == (clear ? remoteArchive : remote.FilePath));
            Assert.Equal(DailyWorkspace.RemoteLastModified, oldRemote.ActiveSession.LastModifiedLocal);
            var oldLocal = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == (clear ? localArchive : local.FilePath));
            vm.SelectedTab = oldLocal;
            var localReplaced = NewSignal();
            void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs args)
            {
                if (args.OldItems?.Contains(oldLocal) == true)
                    localReplaced.TrySetResult();
            }
            vm.Tabs.CollectionChanged += OnTabsChanged;
            var remoteTarget = clear ? remote.FilePath : remoteArchive;
            var gate = reader.AddGate(remoteTarget);
            Task change = Task.CompletedTask;
            Task supersedingChange = Task.CompletedTask;
            Task staleWorker = Task.CompletedTask;
            try
            {
                change = clear
                    ? vm.ClearDashboardTreeModifierAsync(dashboard, isAdHoc: false)
                    : vm.ApplyDashboardTreeModifierAsync(dashboard, 1, [], isAdHoc: false);
                await Task.WhenAll(gate.Started.Task, localReplaced.Task).WaitAsync(WaitLimit);
                Assert.False(gate.Release.Task.IsCompleted);
                Assert.False(change.IsCompleted);
                Assert.Equal(!clear, vm.HasDashboardModifier(dashboard));
                var localTab = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == (clear ? local.FilePath : localArchive));
                Assert.True(localTab.IsIndexReady);
                Assert.Same(localTab, vm.SelectedTab);
                var remoteTab = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == remoteTarget);
                Assert.False(remoteTab.IsIndexReady);

                if (!clear)
                {
                    staleWorker = remoteTab.ActiveSession.ShutdownTask;
                    supersedingChange = vm.ClearDashboardTreeModifierAsync(dashboard, isAdHoc: false);
                    await gate.Canceled.Task.WaitAsync(WaitLimit);
                    await Task.WhenAll(change, supersedingChange).WaitAsync(WaitLimit);
                    Assert.False(staleWorker.IsCompleted);
                    Assert.False(vm.HasDashboardModifier(dashboard));
                }

                gate.Release.TrySetResult();
                await Task.WhenAll(change, supersedingChange, staleWorker).WaitAsync(WaitLimit);
                Assert.Equal(new[] { remote.FilePath, local.FilePath }, vm.FilteredTabs.Select(tab => tab.FilePath));
                Assert.All(vm.FilteredTabs, tab => Assert.True(tab.IsIndexReady));
                Assert.Equal(local.FilePath, vm.SelectedTab?.FilePath);
            }
            finally
            {
                vm.Tabs.CollectionChanged -= OnTabsChanged;
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(change, supersedingChange, staleWorker, vm.DrainDailyFilenameRefreshAsync()));
            }
        });

    [Fact]
    public Task Rollover_DateShiftPreservesPinOrderWhenLocalReplacementFinishesFirst()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var remote = Follow(@"\\example.invalid\logs\file.20261201.log");
            var remoteNext = @"\\example.invalid\logs\file.20261202.log";
            var local = Follow(workspace.WriteLog("file.20261201.log"));
            var localNext = workspace.WriteLog("file.20261202.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(remote);
            await files.AddAsync(local);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Shifted", remote, local));
            var reader = new GatedReader();
            var vm = workspace.Create(files, groups, reader: reader, encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Found)),
                probeFile: (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            await vm.ApplyDashboardModifierAsync(dashboard, 1,
                new ReplacementPattern { FindPattern = ".log", ReplacePattern = ".{yyyyMMdd}.log" }).WaitAsync(WaitLimit);
            var oldRemote = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == remote.FilePath);
            var oldLocal = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == local.FilePath);
            vm.TogglePinTab(oldRemote);
            vm.TogglePinTab(oldLocal);
            Assert.Equal(new[] { oldRemote, oldLocal }, vm.FilteredTabs);
            Assert.All(vm.FilteredTabs, tab => Assert.True(tab.IsPinned && tab.IsIndexReady));

            var gate = reader.AddGate(remoteNext);
            var localReplaced = NewSignal();
            void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs args)
            {
                if (args.OldItems?.Contains(oldLocal) == true)
                    localReplaced.TrySetResult();
            }
            vm.Tabs.CollectionChanged += OnTabsChanged;
            try
            {
                workspace.AdvanceDate();
                await Task.WhenAll(gate.Started.Task, localReplaced.Task).WaitAsync(WaitLimit);
                Assert.False(gate.Release.Task.IsCompleted);
                Assert.False(vm.DrainDailyFilenameRefreshAsync().IsCompleted);
                var localTab = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == localNext);
                Assert.True(localTab.IsIndexReady);
                Assert.True(localTab.IsPinned);
                var remoteTab = Assert.Single(vm.FilteredTabs, tab => tab.FilePath == remoteNext);
                Assert.False(remoteTab.IsIndexReady);

                gate.Release.SetResult();
                await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
                Assert.Equal(new[] { remoteNext, localNext }, vm.FilteredTabs.Select(tab => tab.FilePath));
                Assert.All(vm.FilteredTabs, tab => Assert.True(tab.IsPinned && tab.IsIndexReady));
                Assert.DoesNotContain(oldRemote, vm.Tabs);
                Assert.DoesNotContain(oldLocal, vm.Tabs);
            }
            finally
            {
                vm.Tabs.CollectionChanged -= OnTabsChanged;
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(vm.DrainDailyFilenameRefreshAsync());
            }
        });

    [Fact]
    public Task Rollover_DateShiftAdvancesOnlyPreviouslyOpenArchives()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var daily = Follow(workspace.WriteLog("file.20261201.log"));
            var archive = new LogFileEntry { FilePath = workspace.WriteLog("archive.log") };
            var closedArchive = new LogFileEntry { FilePath = workspace.WriteLog("closed.log") };
            var nextDaily = workspace.WriteLog("file.20261202.log");
            var oldArchive = workspace.WriteLog("archive.20261201.log");
            var nextArchive = workspace.WriteLog("archive.20261202.log");
            var oldClosed = workspace.WriteLog("closed.20261201.log");
            var nextClosed = workspace.WriteLog("closed.20261202.log");
            var files = new StubLogFileRepository();
            foreach (var file in new[] { daily, archive, closedArchive })
                await files.AddAsync(file);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Shifted", daily, archive, closedArchive));
            var vm = workspace.Create(files, groups);
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            vm.ToggleGroupSelection(dashboard);
            await vm.OpenDashboardMemberFileAsync(dashboard, Member(dashboard, closedArchive)).WaitAsync(WaitLimit);
            var hiddenBaseTab = Assert.Single(vm.FilteredTabs);
            Assert.Equal(closedArchive.FilePath, hiddenBaseTab.FilePath);

            await vm.ApplyDashboardModifierAsync(dashboard, 1,
                new ReplacementPattern { FindPattern = ".log", ReplacePattern = ".{yyyyMMdd}.log" }).WaitAsync(WaitLimit);
            Assert.Equal(new[] { oldArchive, oldClosed, daily.FilePath }, vm.FilteredTabs.Select(tab => tab.FilePath).Order());
            Assert.Contains(hiddenBaseTab, vm.Tabs);
            Assert.False(hiddenBaseTab.IsVisible);
            var oldClosedTab = Assert.IsType<LogTabViewModel>(vm.FindTabInScope(oldClosed, dashboard.Id));
            await vm.CloseTabCommand.ExecuteAsync(oldClosedTab).WaitAsync(WaitLimit);
            vm.SelectedTab = Assert.IsType<LogTabViewModel>(vm.FindTabInScope(oldArchive, dashboard.Id));

            workspace.AdvanceDate();
            await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);

            Assert.Equal(nextDaily, Member(dashboard, daily).FilePath);
            Assert.Equal(nextArchive, Member(dashboard, archive).FilePath);
            Assert.Equal(nextClosed, Member(dashboard, closedArchive).FilePath);
            Assert.Equal(new[] { nextArchive, nextDaily }, vm.FilteredTabs.Select(tab => tab.FilePath).Order());
            Assert.All(vm.FilteredTabs, tab => Assert.True(tab.IsIndexReady));
            Assert.Equal(nextArchive, vm.SelectedTab?.FilePath);
            Assert.Same(hiddenBaseTab, vm.FindTabInScope(closedArchive.FilePath, dashboard.Id));
            Assert.False(hiddenBaseTab.IsVisible);
            Assert.False(hiddenBaseTab.IsShutdownOrDisposed);
            Assert.Null(vm.FindTabInScope(nextClosed, dashboard.Id));
            Assert.Equal(3, vm.Tabs.Count);
        });

    [Fact]
    public Task Shutdown_AfterReportedDailyRefreshFailure_CompletesWindowCloseDrain()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var daily = Follow(workspace.WriteLog("file.20261202.log"));
            var files = new FailingMemberCatalog();
            await files.AddAsync(daily);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Daily", daily));
            var error = new InvalidOperationException("Synthetic daily member refresh failure");
            var reported = NewSignal();
            var reportCount = 0;
            var messages = new StubMessageBoxService
            {
                OnShow = (_, _, _, _) =>
                {
                    reportCount++;
                    reported.TrySetResult();
                    return MessageBoxResult.OK;
                }
            };
            var vm = workspace.Create(files, groups, messages: messages);
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            await vm.DrainDashboardMemberRefreshAsync().WaitAsync(WaitLimit);

            files.FailNextMemberRead(error);
            workspace.AdvanceDate();
            await reported.Task.WaitAsync(WaitLimit);
            Assert.Equal("WeezTail Error", messages.LastCaption);
            Assert.Contains(error.Message, messages.LastMessage);
            Assert.Equal(MessageBoxImage.Error, messages.LastImage);

            var completed = false;
            var coordinator = new LogReader.App.AppShutdownCoordinator(() => vm, () => null, () => completed = true);
            coordinator.Prepare();
            await vm.FlushUiStateAsync().WaitAsync(WaitLimit);
            await coordinator.DrainAsync().WaitAsync(WaitLimit);
            coordinator.Complete();

            Assert.True(completed);
            Assert.True(vm.ShutdownTask.IsCompletedSuccessfully);
            Assert.Equal(1, reportCount);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Shutdown_DrainsWhileMissingFileProbeRemainsBlocked(bool lateFault)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var daily = Follow(@"\\example.invalid\logs\file.20261202.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(daily);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Remote", daily));
            TaskCompletionSource<DashboardFileProbeResult>? blockedProbe = new();
            var started = NewSignal();
            var canceled = NewSignal();
            var gateEnabled = false;
            CancellationTokenRegistration registration = default;
            var messages = new StubMessageBoxService();
            var reader = new StubLogReaderService();
            var vm = workspace.Create(files, groups, reader: reader, messages: messages,
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => DashboardFileProbeResult.Missing)),
                probeFile: (_, ct) =>
                {
                    if (!gateEnabled)
                        return Task.FromResult(DashboardFileProbeResult.Missing);
                    registration = ct.Register(() => canceled.TrySetResult());
                    started.TrySetResult();
                    // The task represents a filesystem call that keeps running after cancellation.
                    return blockedProbe!.Task;
                });
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            await vm.HandleDashboardGroupInvokedAsync(Assert.Single(vm.Groups)).WaitAsync(WaitLimit);
            var tab = Assert.Single(vm.Tabs);
            Assert.True(tab.HasLoadError);
            var coordinator = new LogReader.App.AppShutdownCoordinator(() => vm, () => null, () => { });
            var error = new IOException("Synthetic late UNC probe failure");
            var unobserved = NewSignal();
            void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
            {
                if (e.Exception.InnerExceptions.Contains(error))
                {
                    unobserved.TrySetResult();
                    e.SetObserved();
                }
            }
            TaskScheduler.UnobservedTaskException += OnUnobserved;
            Task drain = Task.CompletedTask;
            try
            {
                gateEnabled = true;
                vm.RunTabLifecycleMaintenance();
                await started.Task.WaitAsync(WaitLimit);
                coordinator.Prepare();
                await canceled.Task.WaitAsync(WaitLimit);
                await vm.FlushUiStateAsync().WaitAsync(WaitLimit);
                drain = coordinator.DrainAsync();
                await drain.WaitAsync(WaitLimit);
                Assert.True(vm.ShutdownTask.IsCompletedSuccessfully);
                Assert.True(tab.IsShutdownOrDisposed);
                Assert.False(blockedProbe!.Task.IsCompleted);
                coordinator.Complete();

                if (lateFault)
                {
                    var completedProbe = FailProbe(ref blockedProbe, error);
                    // Leave the dispatcher callback that last held the probe before checking its lifetime.
                    await WpfTestHost.FlushAsync();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Assert.False(completedProbe.IsAlive);
                    Assert.False(unobserved.Task.IsCompleted);
                }
                else
                {
                    blockedProbe.SetResult(DashboardFileProbeResult.Found);
                }

                Assert.Same(tab, Assert.Single(vm.Tabs));
                Assert.True(tab.HasLoadError);
                Assert.Equal(0, reader.BuildIndexCallCount);
                Assert.Null(messages.LastCaption);
            }
            finally
            {
                blockedProbe?.TrySetResult(DashboardFileProbeResult.Missing);
                registration.Dispose();
                TaskScheduler.UnobservedTaskException -= OnUnobserved;
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(drain, vm.DrainDailyFilenameRefreshAsync()));
            }
        });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FailProbe(ref TaskCompletionSource<DashboardFileProbeResult>? source, Exception error)
    {
        var task = new WeakReference(source!.Task);
        source.SetException(error);
        source = null;
        return task;
    }

    [Fact]
    public Task Rollover_PreservesAnOrdinaryMemberOpenAlreadyInFlight()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var daily = Follow(workspace.WriteLog("file.20261202.log"));
            var ordinary = new LogFileEntry { FilePath = workspace.WriteLog("ordinary.log") };
            var nextPath = workspace.WriteLog("file.20261203.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(daily);
            await files.AddAsync(ordinary);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", daily, ordinary));
            var reader = new GatedReader();
            var gate = reader.AddGate(ordinary.FilePath);
            var vm = workspace.Create(files, groups, reader: reader);
            await vm.InitializeAsync();
            var dashboard = Assert.Single(vm.Groups);
            vm.ToggleGroupSelection(dashboard);
            await vm.OpenDashboardMemberFileAsync(dashboard, Member(dashboard, daily)).WaitAsync(WaitLimit);

            var opening = vm.OpenDashboardMemberFileAsync(dashboard, Member(dashboard, ordinary));
            try
            {
                await gate.Started.Task.WaitAsync(WaitLimit);
                var original = Assert.IsType<LogTabViewModel>(vm.FindTabInScope(ordinary.FilePath, dashboard.Id));
                workspace.AdvanceDate();
                await vm.DrainDailyFilenameRefreshAsync().WaitAsync(WaitLimit);
                Assert.False(opening.IsCompleted);
                Assert.False(gate.Canceled.Task.IsCompleted);
                Assert.Equal(nextPath, Member(dashboard, daily).FilePath);

                gate.Release.TrySetResult();
                await opening.WaitAsync(WaitLimit);
                Assert.Same(original, vm.FindTabInScope(ordinary.FilePath, dashboard.Id));
                Assert.Same(original, vm.SelectedTab);
                Assert.True(original.IsIndexReady);
            }
            finally
            {
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(opening, vm.DrainDailyFilenameRefreshAsync()));
            }
        });

    [Fact]
    public Task Rollover_RetriesPendingOrdinaryArchiveClickWhileOldReadIsBlocked()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var daily = Follow(workspace.WriteLog("file.20261201.log"));
            var ordinary = new LogFileEntry { FilePath = workspace.WriteLog("archive.log") };
            workspace.WriteLog("file.20261202.log");
            var nextPath = workspace.WriteLog("archive.20261202.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(daily);
            await files.AddAsync(ordinary);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", daily, ordinary));
            var reader = new GatedReader();
            var vm = workspace.Create(files, groups, reader: reader);
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            await vm.ApplyDashboardModifierAsync(dashboard, 1,
                new ReplacementPattern { FindPattern = ".log", ReplacePattern = ".{yyyyMMdd}.log" }).WaitAsync(WaitLimit);
            var missingArchive = Assert.IsType<LogTabViewModel>(vm.FindTabInScope(Member(dashboard, ordinary).FilePath, dashboard.Id));
            Assert.True(missingArchive.HasLoadError);
            await vm.CloseTabCommand.ExecuteAsync(missingArchive).WaitAsync(WaitLimit);
            Assert.Single(vm.FilteredTabs);

            var oldPath = workspace.WriteLog("archive.20261201.log");
            var gate = reader.AddGate(oldPath);
            var opening = vm.OpenDashboardMemberFileAsync(dashboard, Member(dashboard, ordinary));
            Task oldSessionWork = Task.CompletedTask;
            try
            {
                await gate.Started.Task.WaitAsync(WaitLimit);
                var oldTab = Assert.IsType<LogTabViewModel>(vm.FindTabInScope(oldPath, dashboard.Id));
                oldSessionWork = oldTab.ActiveSession.ShutdownTask;

                workspace.AdvanceDate();
                await gate.Canceled.Task.WaitAsync(WaitLimit);
                await Task.WhenAll(opening, vm.DrainDailyFilenameRefreshAsync()).WaitAsync(WaitLimit);

                Assert.False(oldSessionWork.IsCompleted);
                Assert.Equal(nextPath, Member(dashboard, ordinary).FilePath);
                var nextTab = Assert.IsType<LogTabViewModel>(vm.FindTabInScope(nextPath, dashboard.Id));
                Assert.True(nextTab.IsIndexReady);
                Assert.Same(nextTab, vm.SelectedTab);
                Assert.Null(vm.FindTabInScope(oldPath, dashboard.Id));

                gate.Release.TrySetResult();
                await oldSessionWork.WaitAsync(WaitLimit);
                Assert.Same(nextTab, vm.FindTabInScope(nextPath, dashboard.Id));
                Assert.Same(nextTab, vm.SelectedTab);
                Assert.Null(vm.FindTabInScope(oldPath, dashboard.Id));
            }
            finally
            {
                gate.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(opening, oldSessionWork, vm.DrainDailyFilenameRefreshAsync()));
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Rollover_DiscardsStaleFollowedWorkAndRestartsWholeDashboardLoads(bool wholeDashboard)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var daily = Follow(workspace.WriteLog("file.20261202.log"));
            var ordinary = new LogFileEntry { FilePath = @"\\example.invalid\logs\ordinary.log" };
            var nextPath = workspace.WriteLog("file.20261203.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(daily);
            await files.AddAsync(ordinary);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", daily, ordinary));
            var reader = new GatedReader();
            var gate = reader.AddGate(daily.FilePath);
            var ordinaryGate = wholeDashboard ? reader.AddGate(ordinary.FilePath) : null;
            DashboardFileProbeResult FileStatus(string path) => path == ordinary.FilePath
                ? DashboardFileProbeResult.Found : DashboardFileProbe.Probe(path);
            var vm = workspace.Create(files, groups, reader: reader, encodingService: new StubEncodingDetectionService(),
                probeMembers: paths => Task.FromResult(paths.ToDictionary(pair => pair.Key, pair => FileStatus(pair.Value))),
                probeFile: (path, _) => Task.FromResult(FileStatus(path)));
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            vm.ToggleGroupSelection(dashboard);
            var oldMember = Member(dashboard, daily);
            var opening = wholeDashboard
                ? vm.HandleDashboardGroupInvokedAsync(dashboard)
                : vm.OpenDashboardMemberFileAsync(dashboard, oldMember);
            var replacementOpened = NewSignal();
            var replacementCounted = NewSignal();
            var dashboardReady = NewSignal();
            void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs args)
            {
                if (vm.FindTabInScope(daily.FilePath, dashboard.Id) == null &&
                    vm.FindTabInScope(nextPath, dashboard.Id)?.IsIndexReady == true)
                    replacementOpened.TrySetResult();
            }
            void OnDashboardProgress(object? sender, PropertyChangedEventArgs args)
            {
                if (dashboard.LoadProgress is { IsLoading: true, Total: 2, Ready: 1, Settled: 1 })
                    replacementCounted.TrySetResult();
                if (dashboard.LoadProgress.Phase == DashboardLoadPhase.Ready)
                    dashboardReady.TrySetResult();
            }
            vm.Tabs.CollectionChanged += OnTabsChanged;
            dashboard.PropertyChanged += OnDashboardProgress;
            Task oldSessionWork = Task.CompletedTask;
            try
            {
                await gate.Started.Task.WaitAsync(WaitLimit);
                var oldTab = Assert.IsType<LogTabViewModel>(vm.FindTabInScope(daily.FilePath, dashboard.Id));
                oldSessionWork = oldTab.ActiveSession.ShutdownTask;
                if (ordinaryGate != null)
                    await ordinaryGate.Started.Task.WaitAsync(WaitLimit);
                var ordinaryTab = vm.FindTabInScope(ordinary.FilePath, dashboard.Id);
                workspace.AdvanceDate();
                await gate.Canceled.Task.WaitAsync(WaitLimit);
                if (ordinaryGate != null)
                {
                    await Task.WhenAll(replacementOpened.Task, replacementCounted.Task).WaitAsync(WaitLimit);
                    Assert.False(oldSessionWork.IsCompleted);
                    Assert.False(ordinaryGate.Release.Task.IsCompleted);
                    Assert.False(ordinaryGate.Canceled.Task.IsCompleted);
                    Assert.False(Assert.IsType<LogTabViewModel>(ordinaryTab).IsIndexReady);
                    Assert.Same(ordinaryTab, vm.FindTabInScope(ordinary.FilePath, dashboard.Id));

                    ordinaryGate.Release.TrySetResult();
                    await Task.WhenAll(opening, dashboardReady.Task, vm.DrainDailyFilenameRefreshAsync()).WaitAsync(WaitLimit);
                    var progress = dashboard.LoadProgress;
                    Assert.Equal(DashboardLoadPhase.Ready, progress.Phase);
                    Assert.Equal(2, progress.Total);
                    Assert.Equal(2, progress.Ready);
                    Assert.Equal(2, progress.Settled);
                    Assert.Equal(0, progress.Failed);
                    Assert.False(vm.IsDashboardLoading);
                    var replacementTabs = vm.FilteredTabs.ToArray();
                    Assert.Equal(new[] { nextPath, ordinary.FilePath }, replacementTabs.Select(tab => tab.FilePath));
                    Assert.All(replacementTabs, tab => Assert.True(tab.IsIndexReady));
                    Assert.Same(ordinaryTab, replacementTabs[1]);
                    var selected = vm.SelectedTab;

                    gate.Release.TrySetResult();
                    await oldSessionWork.WaitAsync(WaitLimit);
                    Assert.Equal(replacementTabs, vm.FilteredTabs.ToArray());
                    Assert.Same(selected, vm.SelectedTab);
                    Assert.Equal(progress, dashboard.LoadProgress);
                    Assert.False(vm.IsDashboardLoading);
                }
                else
                {
                    await Task.WhenAll(opening, vm.DrainDailyFilenameRefreshAsync()).WaitAsync(WaitLimit);
                    Assert.False(oldSessionWork.IsCompleted);
                    var nextTab = Assert.Single(vm.FilteredTabs);
                    Assert.Equal(nextPath, nextTab.FilePath);
                    Assert.True(nextTab.IsIndexReady);
                    Assert.Same(nextTab, vm.SelectedTab);

                    gate.Release.TrySetResult();
                    await oldSessionWork.WaitAsync(WaitLimit);
                    Assert.Same(nextTab, Assert.Single(vm.FilteredTabs));
                    Assert.Same(nextTab, vm.SelectedTab);
                }

                Assert.Null(vm.FindTabInScope(daily.FilePath, dashboard.Id));
                Assert.Equal(nextPath, Member(dashboard, daily).FilePath);
            }
            finally
            {
                vm.Tabs.CollectionChanged -= OnTabsChanged;
                dashboard.PropertyChanged -= OnDashboardProgress;
                gate.Release.TrySetResult();
                ordinaryGate?.Release.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(opening, oldSessionWork, vm.DrainDailyFilenameRefreshAsync()));
            }
        });

    [Fact]
    public Task UnshiftedDashboard_UsesMemberOrderOnActivationAndAfterReordering()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var daily = Follow(workspace.WriteLog("file.20261202.log"));
            var first = new LogFileEntry { FilePath = workspace.WriteLog("first.20261202.log") };
            var last = new LogFileEntry { FilePath = workspace.WriteLog("last.20261202.log") };
            var files = new StubLogFileRepository();
            foreach (var file in new[] { daily, first, last })
                await files.AddAsync(file);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", first, daily, last));
            var vm = workspace.Create(files, groups);
            await vm.InitializeAsync();
            var dashboard = Assert.Single(vm.Groups);
            vm.ToggleGroupSelection(dashboard);
            foreach (var file in new[] { last, daily, first })
                await vm.OpenDashboardMemberFileAsync(dashboard, Member(dashboard, file)).WaitAsync(WaitLimit);
            vm.ToggleGroupSelection(dashboard);

            await vm.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);
            Assert.Equal(new[] { first.FilePath, daily.FilePath, last.FilePath }, vm.FilteredTabs.Select(tab => tab.FilePath));
            await vm.ReorderDashboardFileAsync(dashboard, daily.Id, first.Id, DropPlacement.Before).WaitAsync(WaitLimit);
            Assert.Equal(new[] { daily.FilePath, first.FilePath, last.FilePath }, vm.FilteredTabs.Select(tab => tab.FilePath));

            await vm.ApplyDashboardModifierAsync(dashboard, 0,
                new ReplacementPattern { FindPattern = ".20261202.log", ReplacePattern = ".{yyyyMMdd}.log" }).WaitAsync(WaitLimit);
            Assert.True(vm.HasDashboardModifier(dashboard));
            Assert.Equal(new[] { last.FilePath, daily.FilePath, first.FilePath }, vm.FilteredTabs.Select(tab => tab.FilePath));
        });

    [Fact]
    public Task FullRefresh_ReusesTheOrdinaryProbeAndChecksTheResolvedDailyPath()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var daily = Follow(workspace.WriteLog("file.20261201.log"));
            var ordinary = new LogFileEntry { FilePath = workspace.WriteLog("ordinary.log") };
            var resolved = Path.Combine(workspace.Root, "file.20261202.log");
            var files = new StubLogFileRepository();
            await files.AddAsync(daily);
            await files.AddAsync(ordinary);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Mixed", daily, ordinary));
            var calls = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var vm = workspace.Create(files, groups, probeMembers: paths => Task.FromResult(paths.ToDictionary(
                pair => pair.Key,
                pair =>
                {
                    calls.AddOrUpdate(pair.Value, 1, (_, count) => count + 1);
                    return DashboardFileProbe.Probe(pair.Value);
                })));

            await vm.InitializeAsync().WaitAsync(WaitLimit);

            Assert.Equal(1, calls[ordinary.FilePath]);
            Assert.Equal(1, calls[resolved]);
            var dashboard = Assert.Single(vm.Groups);
            Assert.False(Member(dashboard, ordinary).HasError);
            var followed = Member(dashboard, daily);
            Assert.Equal(resolved, followed.FilePath);
            Assert.Equal("File not found", followed.ErrorMessage);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AddSingleFile_WithLegacyDateSettings_PersistsMembershipWithoutOfferingFollow(bool hasRule)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var path = workspace.WriteLog("file.20261202.log");
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var settings = hasRule
                ? """
                    { "dateRollingPatterns": [ {
                      "id": "legacy", "name": "Legacy", "isRegex": true, "findPattern": "(?<date>[0-9]{8})",
                      "replacePattern": "{yyyyMMdd}", "dailyFilenameDateFormat": "yyyyMMdd"
                    } ] }
                    """
                : """{"dateRollingPatterns":null}""";
            await File.WriteAllTextAsync(Path.Combine(AppPaths.DataDirectory, "settings.json"), settings);
            ILogFileRepository files = new JsonLogFileRepository();
            var groups = new JsonLogGroupRepository(files);
            await groups.AddAsync(Dashboard("Empty"));
            var messages = new DailyOfferRecorder();
            var dialog = new StubFileDialogService { OnShowOpenFileDialog = _ => new OpenFileDialogResult(true, [path]) };
            var vm = workspace.Create(files, groups, settings: new JsonSettingsRepository(), messages: messages, dialog: dialog);
            await vm.InitializeAsync();

            await vm.AddDashboardFilesCommand.ExecuteAsync(Assert.Single(vm.Groups)).WaitAsync(WaitLimit);

            var entry = Assert.IsType<LogFileEntry>(await files.GetByPathAsync(path));
            Assert.Null(entry.DailyFilename);
            var saved = Assert.Single(await groups.GetAllAsync());
            Assert.Equal(entry.Id, Assert.Single(saved.FileIds));
            Assert.Equal(0, messages.OfferCount);
            Assert.Empty(messages.Messages);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public Task FollowCommand_UsesConfirmedDefinitionForTodayAndDateShift(bool manual, bool confirm)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var seed = workspace.WriteLog(manual ? "file.27-Nov-2026.log" : "file.20261127.log");
            var todayPath = workspace.WriteLog(manual ? "file.02-Dec-2026.log" : "file.20261202.log");
            var previousPath = workspace.WriteLog(manual ? "file.01-Dec-2026.log" : "file.20261201.log");
            var definition = manual ? new DailyFilename(5, 11, "dd-MMM-yyyy") : new(5, 8, "yyyyMMdd");
            ILogFileRepository files = new JsonLogFileRepository();
            var entry = new LogFileEntry { FilePath = seed };
            await files.AddAsync(entry);
            var groups = new JsonLogGroupRepository(files);
            await groups.AddAsync(Dashboard("Followed", entry));
            var messages = new DailyOfferRecorder
            {
                Configure = (filePath, today, detectedDates) =>
                {
                    Assert.Equal(seed, filePath);
                    Assert.Equal(new DateOnly(2026, 12, 2), today);
                    if (manual)
                        Assert.Empty(detectedDates);
                    else
                        Assert.Equal(definition, Assert.Single(detectedDates));
                    return confirm ? definition : null;
                }
            };
            var vm = workspace.Create(files, groups, messages: messages);
            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);

            await vm.ToggleDailyFilenameAsync(entry.Id).WaitAsync(WaitLimit);

            var saved = Assert.IsType<LogFileEntry>(await files.GetByPathAsync(seed));
            Assert.Equal(confirm ? definition : null, saved.DailyFilename);
            Assert.Equal(confirm ? todayPath : seed, Member(dashboard, entry).FilePath);
            Assert.Equal(1, messages.OfferCount);
            Assert.Empty(messages.Messages);
            if (confirm)
            {
                await vm.ApplyDashboardModifierAsync(dashboard, 1, Array.Empty<ReplacementPattern>()).WaitAsync(WaitLimit);
                Assert.Equal(previousPath, Member(dashboard, entry).FilePath);
                await vm.ToggleDailyFilenameAsync(entry.Id).WaitAsync(WaitLimit);
                Assert.Null((await files.GetByPathAsync(seed))!.DailyFilename);
                Assert.Equal(1, messages.OfferCount);
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TailMetadataUpdates_ShowNewSizeWithoutCheckingTheFileAgain(bool followDailyFilename)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var workspace = new DailyWorkspace();
            var path = workspace.WriteLog("file.20261202.log");
            var entry = followDailyFilename ? Follow(path) : new LogFileEntry { FilePath = path };
            var files = new StubLogFileRepository();
            await files.AddAsync(entry);
            var groups = new StubLogGroupRepository();
            await groups.AddAsync(Dashboard("Active", entry));
            var probeCount = 0;
            var probeMissing = 0;
            var vm = workspace.Create(files, groups, probeMembers: paths =>
            {
                Interlocked.Increment(ref probeCount);
                var status = Volatile.Read(ref probeMissing) == 0
                    ? DashboardFileProbeResult.Found
                    : DashboardFileProbeResult.Missing;
                return Task.FromResult(paths.ToDictionary(pair => pair.Key, _ => status));
            });

            await vm.InitializeAsync().WaitAsync(WaitLimit);
            var dashboard = Assert.Single(vm.Groups);
            await vm.HandleDashboardGroupInvokedAsync(dashboard).WaitAsync(WaitLimit);
            await vm.DrainDashboardMemberRefreshAsync().WaitAsync(WaitLimit);
            var tab = Assert.IsType<LogTabViewModel>(vm.SelectedTab);
            Assert.True(tab.IsIndexReady);
            var row = Assert.Single(dashboard.MemberFiles);
            Assert.False(row.IsChecking);
            var baselineProbes = Volatile.Read(ref probeCount);
            var checkingAppeared = false;
            void ObserveChecking(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(row.IsChecking) && row.IsChecking)
                    checkingAppeared = true;
            }

            row.PropertyChanged += ObserveChecking;
            try
            {
                for (var append = 1; append <= 2; append++)
                {
                    tab.ActiveSession.FileSizeBytes = (2L + append) * 1024 * 1024 * 1024;
                    tab.ActiveSession.LastModifiedLocal = new DateTime(2026, 12, 2, 12, 0, append);
                    tab.ActiveSession.SetTotalLinesForTesting(tab.TotalLines + 1);
                    await vm.DrainDashboardMemberRefreshAsync().WaitAsync(WaitLimit);
                    Assert.Same(row, Assert.Single(dashboard.MemberFiles));
                    Assert.Equal(GroupFileMemberViewModel.CreateFileSizeText(tab), row.FileSizeText);
                }

                Assert.False(checkingAppeared);
                Assert.Equal(baselineProbes, Volatile.Read(ref probeCount));

                Volatile.Write(ref probeMissing, 1);
                await tab.ActiveSession.SetDashboardLoadFailureAsync("File unavailable");
                await vm.DrainDashboardMemberRefreshAsync().WaitAsync(WaitLimit);
                Assert.True(Volatile.Read(ref probeCount) > baselineProbes);
                if (followDailyFilename)
                    Assert.Equal(DashboardFileProbeResult.Missing.ErrorMessage, row.ErrorMessage);
            }
            finally { row.PropertyChanged -= ObserveChecking; }
        });

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class GatedGroupRead : StubLogGroupRepository, ILogGroupRepository
    {
        public bool Hold { get; set; }
        public TaskCompletionSource Started { get; } = NewSignal();
        public TaskCompletionSource Release { get; } = NewSignal();

        async Task<List<LogGroup>> ILogGroupRepository.GetAllAsync()
        {
            if (Hold)
            {
                Started.TrySetResult();
                await Release.Task;
            }
            return await GetAllAsync();
        }
    }

    private static async Task OpenFromPickerOrDropAsync(MainViewModel vm, MainWindow? window, string path)
    {
        if (window == null)
            await vm.OpenFileCommand.ExecuteAsync(null);
        else
            Assert.True(await window.HandleFileDropAsync(new DataObject(DataFormats.FileDrop, new[] { path })));
    }

    private static LogFileEntry Follow(string path) => new() { FilePath = path, DailyFilename = new(5, 8, "yyyyMMdd") };

    private static LogGroup Dashboard(string name, params LogFileEntry[] files)
        => new() { Id = name, Name = name, FileIds = files.Select(file => file.Id).ToList() };

    private static GroupFileMemberViewModel Member(LogGroupViewModel dashboard, LogFileEntry file)
        => Assert.Single(dashboard.MemberFiles, member => member.FileId == file.Id);

    private sealed class BackupRecovery(string backupPath) : IPersistedStateRecoveryCoordinator
    {
        public PersistedStateRecoveryResult Recover(PersistedStateRecoveryException exception)
        {
            var recovered = new PersistedStateRecoveryCoordinator().Recover(exception);
            File.Copy(backupPath, exception.StorePath);
            return recovered;
        }
    }

    private sealed class FailingMemberCatalog : StubLogFileRepository, ILogFileRepository
    {
        private Exception? _nextError;

        public void FailNextMemberRead(Exception error) => Interlocked.Exchange(ref _nextError, error);

        Task<IReadOnlyDictionary<string, LogFileEntry>> ILogFileRepository.GetByIdsAsync(IEnumerable<string> ids)
            => Interlocked.Exchange(ref _nextError, null) is { } error
                ? Task.FromException<IReadOnlyDictionary<string, LogFileEntry>>(error)
                : base.GetByIdsAsync(ids);
    }

    private sealed class GatedReader : StubLogReaderService, ILogReaderService
    {
        private readonly ConcurrentDictionary<string, IndexGate> _gates = new(StringComparer.OrdinalIgnoreCase);

        public IndexGate AddGate(string path, Exception? failure = null)
        {
            var gate = new IndexGate(failure);
            Assert.True(_gates.TryAdd(path, gate));
            return gate;
        }

        async Task<LineIndex> ILogReaderService.BuildIndexAsync(string filePath, FileEncoding encoding, CancellationToken ct)
        {
            if (_gates.TryRemove(filePath, out var gate))
            {
                using var registration = ct.Register(() => gate.Canceled.TrySetResult());
                gate.Started.TrySetResult();
                // Hold the worker even after cancellation to exercise stale completion.
                await gate.Release.Task;
                if (gate.Failure != null)
                    throw gate.Failure;
            }
            return await base.BuildIndexAsync(filePath, encoding, ct);
        }

        public sealed class IndexGate(Exception? failure)
        {
            public Exception? Failure { get; } = failure;
            public TaskCompletionSource Started { get; } = NewSignal();
            public TaskCompletionSource Canceled { get; } = NewSignal();
            public TaskCompletionSource Release { get; } = NewSignal();
        }
    }

    private sealed class DailyOfferRecorder : IMessageBoxService
    {
        public int OfferCount { get; private set; }
        public List<string> Messages { get; } = [];
        public Func<string, DateOnly, IReadOnlyList<DailyFilename>, DailyFilename?>? Configure { get; init; }

        DailyFilename? IMessageBoxService.ConfigureDailyFilename(string filePath, DateOnly today, IReadOnlyList<DailyFilename> detectedDates)
        {
            OfferCount++;
            return Configure?.Invoke(filePath, today, detectedDates);
        }

        public MessageBoxResult Show(string message, string caption, MessageBoxButton buttons, MessageBoxImage image)
        {
            Messages.Add(message);
            return MessageBoxResult.None;
        }

        public MessageBoxResult Show(Window owner, string message, string caption, MessageBoxButton buttons, MessageBoxImage image)
            => Show(message, caption, buttons, image);
    }

    private sealed class DailyWorkspace : IAsyncDisposable
    {
        private readonly IDisposable _paths;
        private DateOnly _today = new(2026, 12, 2);
        private MainViewModel? _vm;

        public DailyWorkspace()
        {
            Root = Path.Combine(Path.GetTempPath(), "WeezTailDaily-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            _paths = AppPaths.BeginTestScope(rootPath: Root, localCacheDirectory: Path.Combine(Root, "Cache"));
        }

        public string Root { get; }

        public string WriteLog(string name)
        {
            var path = Path.Combine(Root, name);
            File.WriteAllText(path, "Log entry" + Environment.NewLine);
            return path;
        }

        internal static readonly DateTime RemoteLastModified = new(2026, 12, 2, 12, 0, 0);

        private static DateTime? ReadLastModified(string path)
            => path.StartsWith(@"\\example.invalid\", StringComparison.OrdinalIgnoreCase)
                ? RemoteLastModified
                : File.Exists(path) ? File.GetLastWriteTime(path) : null;

        public MainViewModel Create(ILogFileRepository files, ILogGroupRepository groups,
            ILogReaderService? reader = null, ISettingsRepository? settings = null, IMessageBoxService? messages = null,
            IFileDialogService? dialog = null, IPersistedStateRecoveryCoordinator? recovery = null,
            Func<IReadOnlyDictionary<string, string>, Task<Dictionary<string, DashboardFileProbeResult>>>? probeMembers = null,
            Func<string, CancellationToken, Task<DashboardFileProbeResult>>? probeFile = null,
            IEncodingDetectionService? encodingService = null, bool useByteNavigation = false,
            IFileTailService? tailService = null, Func<string, DateTime?>? metadata = null)
        {
            reader ??= new StubLogReaderService();
            var tail = tailService ?? new StubFileTailService();
            var encoding = encodingService ?? new FileEncodingDetectionService();
            var dispatcher = TestUiDispatcher.Current;
            var workspace = probeMembers == null && !useByteNavigation ? null : new WorkspaceServicesFactory(files, groups, reader, tail, encoding,
                dispatcher, activationFactory: probeMembers == null ? null : host => new DashboardActivationService(host, files, groups, probeMembers, probeFile),
                lastModifiedLocalProvider: metadata ?? ReadLastModified, useByteNavigation: useByteNavigation);
            _vm = TestMainViewModelFactory.Create(files, groups, settings ?? new StubSettingsRepository(), reader,
                new StubSearchService(), tail, encoding, messageBoxService: messages, fileDialogService: dialog,
                persistedStateRecoveryCoordinator: recovery, workspaceFactory: workspace);
            _vm.DailyFilenameDateProvider = () => _today;
            return _vm;
        }

        public void AdvanceDate()
        {
            _today = _today.AddDays(1);
            _vm!.RunTabLifecycleMaintenance();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_vm != null)
                {
                    _vm.BeginShutdown();
                    await WpfTestHost.DrainOwnedWorkAsync(_vm.ShutdownTask);
                    _vm.Dispose();
                    await WpfTestHost.DrainOwnedWorkAsync(_vm.ShutdownTask);
                }
            }
            finally
            {
                _paths.Dispose();
            }
            Directory.Delete(Root, recursive: true);
        }
    }
}
