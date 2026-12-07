namespace LogReader.Tests;

using System.IO;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Repositories;

public sealed partial class DashboardLoadingResponsivenessTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BulkDashboardOpen_PersistsAllOpenedFilesInOneAtomicCatalogSave(bool unloadDuringSave, bool failSave)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var files = new SaveCountingCatalog();
            await using var fixture = await CreateAsync(includeMissing: true, includeSmallInFirstDashboard: true, fileRepository: files);
            var vm = fixture.ViewModel;
            var group = vm.Groups[0];
            var members = await files.GetAllAsync();
            var previousOpenedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach (var member in members)
            {
                member.LastOpenedAt = previousOpenedAt;
                await files.UpdateAsync(member);
                member.DisplayName = $"Saved {Path.GetFileName(member.FilePath)}";
                await vm.SetDashboardMemberDisplayNameAsync(group.MemberFiles.Single(row => row.FileId == member.Id), member.DisplayName);
            }
            var initialSaves = files.SaveCount;
            fixture.Reader.Release();
            files.HoldSave = true;
            files.FailSave = failSave;

            var open = vm.HandleDashboardGroupInvokedAsync(group);
            var unload = Task.CompletedTask;
            try
            {
                var timeout = TimeSpan.FromSeconds(5);
                await files.SaveStarted.Task.WaitAsync(timeout);
                Assert.Equal(initialSaves, files.SaveCount);
                Assert.Equal(group.Model.FileIds, vm.FilteredTabs.Select(tab => tab.FileId));
                foreach (var member in members)
                    Assert.Equal(member.DisplayName, vm.Tabs.Single(tab => tab.FileId == member.Id).DisplayName);
                if (unloadDuringSave)
                {
                    unload = vm.UnloadDashboardAsync(group);
                    Assert.False(unload.IsCompleted);
                }
                files.ReleaseSave.TrySetResult();
                await Task.WhenAll(open, unload).WaitAsync(timeout);
                Assert.Equal(initialSaves + (failSave ? 0 : 1), files.SaveCount);
                if (unloadDuringSave)
                    Assert.Empty(vm.Tabs);
                var updated = await files.GetByIdsAsync(group.Model.FileIds);
                Assert.Equal(3, updated.Count);
                Assert.Single(updated.Values.Select(entry => entry.LastOpenedAt).Distinct());
                foreach (var member in members)
                {
                    Assert.Equal(member.DisplayName, updated[member.Id].DisplayName);
                    Assert.Equal(member.FilePath, updated[member.Id].FilePath);
                    if (failSave)
                        Assert.Equal(previousOpenedAt, updated[member.Id].LastOpenedAt);
                    else
                        Assert.True(updated[member.Id].LastOpenedAt > previousOpenedAt);
                }
            }
            finally
            {
                files.ReleaseSave.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(open, unload));
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DashboardCycle_JoinsAnInFlightBulkPlaceholderCreation(bool plainReader)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var files = new GatedBulkScopeRepository();
            await using var fixture = await CreateAsync(fileRepository: files, plainReader: plainReader);
            var vm = fixture.ViewModel;
            files.Hold = true;
            var bulk = vm.OpenFilePathsAsync([fixture.LargePath]);
            Task? cycle = null;
            try
            {
                await files.ScopeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                files.ReleaseScope.TrySetResult();
                await files.OpenStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                cycle = vm.HandleDashboardGroupInvokedAsync(vm.Groups[0]);
                await WpfTestHost.FlushAsync();
                Assert.Empty(vm.Tabs);
                Assert.False(cycle.IsCompleted);
                files.ReleaseOpen.TrySetResult();
                await fixture.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                fixture.Reader.Release();
                await Task.WhenAll(bulk, cycle).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(Assert.Single(vm.Tabs).IsIndexReady);
                Assert.Equal(1, fixture.Reader.BuildCounts[fixture.LargePath]);
            }
            finally
            {
                files.ReleaseScope.TrySetResult();
                files.ReleaseOpen.TrySetResult();
                fixture.Reader.Release();
                await Task.WhenAll(bulk, cycle ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5));
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DashboardCycleFirst_StandaloneOpenReusesItsPlaceholder(bool plainReader)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(plainReader: plainReader);
            var vm = fixture.ViewModel;
            var group = vm.Groups[0];
            var cycle = vm.HandleDashboardGroupInvokedAsync(group);
            Task standaloneOpen = Task.CompletedTask;
            try
            {
                await fixture.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var tab = Assert.Single(vm.Tabs);
                standaloneOpen = vm.OpenFilePathInScopeAsync(fixture.LargePath.ToUpperInvariant(), group.Id, activateTab: false);
                await standaloneOpen.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Same(tab, Assert.Single(vm.Tabs));
                Assert.False(cycle.IsCompleted);
                fixture.Reader.Release();
                await cycle.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, fixture.Reader.BuildCounts[fixture.LargePath]);
                Assert.True(tab.IsIndexReady);
            }
            finally
            {
                fixture.Reader.Release();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(standaloneOpen, cycle));
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedOpen_CallerCancellationPreservesTheJoinedDashboard(bool plainReader)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(plainReader: plainReader);
            var vm = fixture.ViewModel;
            var group = vm.Groups[0];
            using var cancellation = new CancellationTokenSource();
            var open = vm.OpenFilePathInScopeAsync(fixture.LargePath, group.Id, activateTab: false, ct: cancellation.Token);
            await fixture.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cycle = vm.HandleDashboardGroupInvokedAsync(group);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open);
            Assert.False(cycle.IsCompleted);
            fixture.Reader.Release();
            await cycle.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Assert.Single(vm.Tabs).IsIndexReady);
            Assert.Equal(1, fixture.Reader.BuildCounts[fixture.LargePath]);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedOpen_FailureReleasesAdmissionForReload(bool plainReader)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(includeMissing: true, allMissing: true, plainReader: plainReader);
            var vm = fixture.ViewModel;
            var group = vm.Groups[0];
            var path = group.MemberFiles.Single().FilePath;
            await vm.OpenFilePathInScopeAsync(path, group.Id, activateTab: false).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Assert.Single(vm.Tabs).HasLoadError);
            await vm.UnloadDashboardAsync(group).WaitAsync(TimeSpan.FromSeconds(5));
            await File.WriteAllTextAsync(path, "available");
            await vm.OpenFilePathInScopeAsync(path, group.Id, activateTab: false).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(Assert.Single(vm.Tabs).IsIndexReady);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task BulkDashboardOverlap_PublishesOneTabAndPreservesNewerNavigation(bool uppercase, bool plainReader)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(plainReader: plainReader);
            var vm = fixture.ViewModel;
            var group = vm.Groups[0];
            var path = uppercase ? fixture.LargePath.ToUpperInvariant() : fixture.LargePath;
            var bulk = vm.OpenFilePathsAsync([path]);
            await fixture.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cycle = vm.HandleDashboardGroupInvokedAsync(group);
            var tab = Assert.Single(vm.Tabs, tab => tab.ScopeDashboardId == group.Id);
            Assert.False(tab.IsIndexReady);
            await vm.HandleDashboardGroupInvokedAsync(vm.Groups[1]).WaitAsync(TimeSpan.FromSeconds(5));
            var selected = vm.SelectedTab;
            fixture.Reader.Release();
            await Task.WhenAll(bulk, cycle).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(tab, Assert.Single(vm.Tabs, tab => tab.ScopeDashboardId == group.Id));
            Assert.True(tab.IsIndexReady);
            Assert.Equal(1, fixture.Reader.BuildCounts[fixture.LargePath]);
            Assert.Equal(vm.Groups[1].Id, vm.ActiveDashboardId);
            Assert.Same(selected, vm.SelectedTab);
            Assert.Equal(0, vm.DashboardLoadDepth);
        });
    }

    [Theory]
    [InlineData("unload")]
    [InlineData("reload")]
    [InlineData("shutdown")]
    public async Task BulkDashboardOverlap_DrainsWithTheDashboardLifetime(string action)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync();
            var vm = fixture.ViewModel;
            var group = vm.Groups[0];
            var bulk = vm.OpenFilePathsAsync([fixture.LargePath]);
            await fixture.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (action == "shutdown")
            {
                vm.Dispose();
                await vm.ShutdownTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else if (action == "reload")
            {
                fixture.Reader.ResetGate();
                var reload = vm.ReloadDashboardAsync(group);
                await fixture.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                fixture.Reader.Release();
                await reload.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
                await vm.UnloadDashboardAsync(group).WaitAsync(TimeSpan.FromSeconds(5));

            fixture.Reader.Release();
            await bulk.WaitAsync(TimeSpan.FromSeconds(5));
            if (action == "reload")
                Assert.True(Assert.Single(vm.Tabs).IsIndexReady);
            else
                Assert.Empty(vm.Tabs);
            Assert.Equal(0, vm.DashboardLoadDepth);
        });
    }
    private sealed class SaveCountingCatalog : JsonLogFileRepository
    {
        private int _saveCount;
        public int SaveCount => Volatile.Read(ref _saveCount);
        public volatile bool FailSave;
        public volatile bool HoldSave;
        public TaskCompletionSource SaveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSave { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal override async Task SaveEntriesCoreAsync(List<LogFileEntry> entries)
        {
            if (HoldSave)
            {
                SaveStarted.TrySetResult();
                await ReleaseSave.Task;
                if (FailSave)
                    throw new IOException("Could not save the test catalog.");
            }
            await base.SaveEntriesCoreAsync(entries);
            Interlocked.Increment(ref _saveCount);
        }
    }

    private sealed class GatedBulkScopeRepository : StubLogFileRepository, ILogFileRepository
    {
        public bool Hold { get; set; }
        public TaskCompletionSource ScopeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OpenStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseScope { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseOpen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<IReadOnlyDictionary<string, LogFileEntry>> ILogFileRepository.GetByPathsAsync(IEnumerable<string> paths)
        {
            if (Hold)
            {
                ScopeStarted.TrySetResult();
                await ReleaseScope.Task;
            }
            return await GetByPathsAsync(paths);
        }

        async Task<LogFileEntry> ILogFileRepository.GetOrCreateByPathAsync(string path, DateTime? openedAt)
        {
            if (Hold)
            {
                OpenStarted.TrySetResult();
                await ReleaseOpen.Task;
            }
            return await GetOrCreateByPathAsync(path, openedAt);
        }
    }
}
