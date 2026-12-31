namespace LogReader.Tests;

using System.Windows.Controls;
using CommunityToolkit.Mvvm.Input;
using LogReader.App.Services;
using LogReader.App.Views;
using LogReader.Core.Models;
using LogReader.Infrastructure.Repositories;

public sealed partial class DashboardLoadingResponsivenessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DashboardTransition_WaitsForSourceDisposalBeforeCompletingOrReopening(bool reload)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(sharedFile: true);
            fixture.Reader.Release();
            var vm = fixture.ViewModel;
            var timeout = TimeSpan.FromSeconds(5);
            var group = vm.Groups[0];
            await vm.HandleDashboardGroupInvokedAsync(group).WaitAsync(timeout);
            var old = Assert.Single(vm.Tabs);
            var session = old.ActiveSession;
            var gate = session.DebugLineIndexLock;
            var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.Tabs.CollectionChanged += (_, _) => { if (!vm.Tabs.Contains(old)) retired.TrySetResult(); };

            Assert.True(await gate.WaitAsync(timeout));
            Task transition = Task.CompletedTask;
            try
            {
                transition = reload ? vm.ReloadDashboardAsync(group) : vm.UnloadDashboardAsync(group);
                await retired.Task.WaitAsync(timeout);
                Assert.False(transition.IsCompleted);
                Assert.False(session.ShutdownTask.IsCompleted);
                Assert.Empty(vm.Tabs);
                await vm.HandleDashboardGroupInvokedAsync(vm.Groups[1]).WaitAsync(timeout);
                Assert.True(Assert.Single(vm.Tabs).IsIndexReady);
                Assert.False(transition.IsCompleted);
            }
            finally
            {
                gate.Release();
                await WpfTestHost.DrainOwnedWorkAsync(transition);
            }

            Assert.True(session.ShutdownTask.IsCompletedSuccessfully);
            Assert.Null(session.DebugLineIndex);
            Assert.Equal(reload ? 1 : 0, vm.Tabs.Count(tab => tab.ScopeDashboardId == group.Id));
            Assert.Equal(vm.Groups[1].Id, vm.ActiveDashboardId);
        });

    [Fact]
    public async Task ReloadDashboard_MaterializesNewPersistedAncestorsAndPreservesTheActiveScope()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var files = new JsonLogFileRepository();
            var groups = new JsonLogGroupRepository(files);
            await using var fixture = await CreateAsync(fileRepository: files, groupRepository: groups);
            fixture.Reader.Release();
            var vm = fixture.ViewModel;
            var timeout = TimeSpan.FromSeconds(5);
            var active = vm.Groups[0];
            var target = vm.Groups[1];
            await vm.HandleDashboardGroupInvokedAsync(target).WaitAsync(timeout);
            var oldTab = vm.SelectedTab;
            await vm.HandleDashboardGroupInvokedAsync(active).WaitAsync(timeout);
            var activeTab = vm.SelectedTab;

            var root = new LogGroup { Name = "New root", Kind = LogGroupKind.Branch };
            var folder = new LogGroup { Name = "New folder", Kind = LogGroupKind.Branch, ParentGroupId = root.Id };
            await groups.AddAsync(root);
            await groups.AddAsync(folder);
            var saved = (await groups.GetByIdAsync(target.Id))!;
            saved.ParentGroupId = folder.Id;
            await groups.UpdateAsync(saved);

            await vm.ReloadDashboardAsync(target).WaitAsync(timeout);

            Assert.Same(target, vm.Groups.Single(group => group.Id == target.Id));
            Assert.Equal(folder.Id, target.Parent?.Id);
            Assert.Equal(root.Id, target.Parent?.Parent?.Id);
            var replacement = Assert.Single(vm.Tabs, tab => tab.ScopeDashboardId == target.Id);
            Assert.NotSame(oldTab, replacement);
            Assert.True(replacement.IsIndexReady);
            Assert.Equal(active.Id, vm.ActiveDashboardId);
            Assert.Same(activeTab, vm.SelectedTab);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReloadAnotherDashboard_PreservesPendingProgressAndNavigation(bool plainReader)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(plainReader: plainReader);
            var vm = fixture.ViewModel;
            var pendingGroup = vm.Groups[0];
            var first = vm.HandleDashboardGroupInvokedAsync(pendingGroup);
            await fixture.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var pendingTab = vm.SelectedTab;
            pendingGroup.IsExpanded = true;
            var progress = pendingGroup.LoadProgress;
            Assert.True(pendingGroup.IsDashboardLoading);
            await vm.HandleDashboardGroupInvokedAsync(vm.Groups[1]).WaitAsync(TimeSpan.FromSeconds(5));
            var reloadedId = vm.Groups[1].Id;
            var oldRevision = vm.Groups[1].LoadProgress.Revision;
            var oldTab = vm.SelectedTab;

            await vm.ReloadDashboardAsync(vm.Groups[1]).WaitAsync(TimeSpan.FromSeconds(5));

            var retainedGroup = vm.Groups.Single(group => group.Id == pendingGroup.Id);
            Assert.True(retainedGroup.IsDashboardLoading);
            Assert.Equal(progress, retainedGroup.LoadProgress);
            Assert.Same(pendingGroup, retainedGroup);
            Assert.True(retainedGroup.IsExpanded);
            Assert.Contains(pendingTab!, vm.Tabs);
            Assert.DoesNotContain(oldTab!, vm.Tabs);
            Assert.Equal(reloadedId, vm.ActiveDashboardId);
            Assert.Equal(reloadedId, vm.SelectedTab!.ScopeDashboardId);
            Assert.True(vm.Groups.Single(group => group.Id == reloadedId).LoadProgress.Revision > oldRevision);
            Assert.False(first.IsCompleted);

            var returned = vm.HandleDashboardGroupInvokedAsync(retainedGroup);
            Assert.True(vm.IsCurrentDashboardLoading);
            Assert.Contains(retainedGroup.DashboardLoadStatus, vm.DashboardLoadingStatusText);
            Assert.Same(pendingTab, vm.SelectedTab);
            Assert.Equal(1, fixture.Reader.BuildCounts[fixture.LargePath]);
            fixture.Reader.Release();
            await Task.WhenAll(first, returned).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(DashboardLoadPhase.Ready, retainedGroup.LoadProgress.Phase);
            Assert.False(retainedGroup.IsDashboardLoading);
            Assert.Equal(0, retainedGroup.DashboardReadyRevision);
            Assert.Same(pendingTab, vm.SelectedTab);
            Assert.True(pendingTab!.IsIndexReady);
            Assert.Equal(1, fixture.Reader.BuildCounts[fixture.LargePath]);
        });
    }

    [Fact]
    public async Task ReloadAndUnloadNamedDashboard_PreserveTheActiveDashboardAndItsLoad()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync();
            var vm = fixture.ViewModel;
            var active = vm.Groups[0];
            var target = vm.Groups[1];
            var timeout = TimeSpan.FromSeconds(5);
            var window = new MainWindow { DataContext = vm };
            WpfTestHost.ShowHidden(window);
            var load = vm.HandleDashboardGroupInvokedAsync(active);
            ContextMenu? menu = null;
            try
            {
                await fixture.Reader.Started.Task.WaitAsync(timeout);
                var activeTab = vm.SelectedTab;
                await WpfTestHost.FlushAsync();
                var row = Find<Grid>(window, "GroupRowGrid", target)!;
                menu = row.ContextMenu;
                menu.PlacementTarget = row;
                menu.IsOpen = true;
                await WpfTestHost.FlushAsync();
                await InvokeAsync("Reload Dashboard", vm.ReloadDashboardCommand);
                Assert.True(vm.Tabs.Single(tab => tab.ScopeDashboardId == target.Id).IsIndexReady);
                Assert.Equal(active.Id, vm.ActiveDashboardId);
                Assert.Same(activeTab, vm.SelectedTab);
                Assert.False(load.IsCompleted);

                await InvokeAsync("Unload Dashboard", vm.UnloadDashboardCommand);
                Assert.Equal(active.Id, vm.ActiveDashboardId);
                Assert.Same(activeTab, Assert.Single(vm.Tabs));
                Assert.False(load.IsCompleted);

                async Task InvokeAsync(string label, IAsyncRelayCommand command)
                {
                    var item = menu!.Items.OfType<MenuItem>().Single(item => Equals(item.Header, label));
                    Assert.True(item.IsEnabled);
                    Assert.Same(target, item.CommandParameter);
                    Assert.Same(command, item.Command);
                    await command.ExecuteAsync(item.CommandParameter).WaitAsync(timeout);
                }
            }
            finally
            {
                if (menu != null) menu.IsOpen = false;
                fixture.Reader.Release();
                try { await WpfTestHost.DrainOwnedWorkAsync(load); }
                finally { window.Close(); }
            }
        });
    }
}
