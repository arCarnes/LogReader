using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.Core.Models;
using LogReader.Testing;

namespace LogReader.Tests;

public class DashboardOpenCoordinatorTests
{
    [Fact]
    public async Task CancelDashboardLoadAndWaitAsync_BlocksOverlappingInteractiveOpens()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var release = new TaskCompletionSource<IReadOnlyList<DashboardOpenTarget>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var group = CreateGroup();
            var host = new RecordingDashboardWorkspaceHost();
            host.Groups.Add(group);
            var resolutions = 0;
            var coordinator = new DashboardOpenCoordinator(host, _ =>
            {
                resolutions++;
                return release.Task;
            });
            var load = coordinator.OpenGroupFilesAsync(group, requestedFileId: null);
            var drain = coordinator.CancelDashboardLoadAndWaitAsync(group.Id);
            var click = coordinator.OpenGroupFilesAsync(group, requestedFileId: null);
            var openedMember = false;
            var member = coordinator.OpenDashboardMemberAsync(group.Id, @"C:\fixture\member.log", (_, _) =>
            {
                openedMember = true;
                return Task.CompletedTask;
            });
            try
            {
                Assert.Equal(1, resolutions);
                Assert.False(openedMember);
                Assert.False(drain.IsCompleted);
                release.TrySetResult(Array.Empty<DashboardOpenTarget>());
                await Task.WhenAll(load, drain, click, member).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, resolutions);
                Assert.False(openedMember);
                await coordinator.OpenGroupFilesAsync(group, requestedFileId: null);
                Assert.Equal(2, resolutions);
            }
            finally { release.TrySetResult(Array.Empty<DashboardOpenTarget>()); }
        });
    }

    [Fact]
    public async Task RunDashboardTransitionAsync_ReleasesAdmissionAfterFailureAndDrainsQueuedWork()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new RecordingDashboardWorkspaceHost();
            var coordinator = new DashboardOpenCoordinator(host, _ => Task.FromResult<IReadOnlyList<DashboardOpenTarget>>([]));
            var error = new System.IO.IOException("Synthetic transition failure");
            var first = coordinator.RunDashboardTransitionAsync("dashboard", async () =>
            {
                await release.Task;
                throw error;
            });
            var queuedRan = false;
            var queued = coordinator.RunDashboardTransitionAsync("dashboard", () =>
            {
                queuedRan = true;
                return Task.CompletedTask;
            });
            var openedMember = false;
            Task OpenMember(CancellationToken _)
            {
                openedMember = true;
                return Task.CompletedTask;
            }
            var member = coordinator.OpenDashboardMemberAsync("dashboard", @"C:\fixture\member.log", (ct, _) => OpenMember(ct));
            var shutdown = coordinator.CancelAndDrainInteractiveLoadsAsync();
            try
            {
                Assert.False(queuedRan);
                Assert.False(openedMember);
                Assert.False(shutdown.IsCompleted);
                release.TrySetResult();
                Assert.Same(error, await Assert.ThrowsAsync<System.IO.IOException>(() => first));
                await Task.WhenAll(queued, member, shutdown).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(queuedRan);
                Assert.False(openedMember);
                await coordinator.OpenDashboardMemberAsync("dashboard", @"C:\fixture\member.log", (ct, _) => OpenMember(ct));
                Assert.True(openedMember);
            }
            finally { release.TrySetResult(); }
        });
    }

    [Fact]
    public async Task OpenGroupFilesAsync_PublishesOrderedDistinctPlaceholdersAndExactTerminalProgress()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var paths = new[] { @"C:\fixture\a.log", @"C:\fixture\b.log", @"C:\FIXTURE\A.LOG" };
            var host = new RecordingDashboardWorkspaceHost();
            var group = CreateGroup();
            host.Groups.Add(group);
            host.ActiveDashboardId = group.Id;
            var coordinator = new DashboardOpenCoordinator(host, _ => Task.FromResult<IReadOnlyList<DashboardOpenTarget>>(
                    paths.Select(path => new DashboardOpenTarget(path)).ToArray()),
                (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            try
            {
                await coordinator.OpenGroupFilesAsync(group, null).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(paths.Take(2), host.Tabs.Select(tab => tab.FilePath));
                Assert.All(host.Tabs, tab => Assert.True(tab.IsIndexReady));
                Assert.Equal(2, group.LoadProgress.Total);
                Assert.Equal(2, group.LoadProgress.Ready);
                Assert.Equal(0, group.LoadProgress.Failed);
                Assert.False(group.IsDashboardLoading);
                Assert.Equal(0, host.DashboardLoadDepth);
            }
            finally { foreach (var tab in host.Tabs) tab.Dispose(); }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OpenGroupFilesAsync_LoadsSelectedFileWhileAnotherPlaceholderIsPending(bool requestLastMember, bool requestMidLoad)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var timeout = TimeSpan.FromSeconds(5);
            const string selectedPath = @"C:\fixture\selected.log";
            const string blockedPath = @"C:\fixture\blocked.log";
            const string remainingPath = @"C:\fixture\remaining.log";
            string[] paths = requestLastMember ? [blockedPath, remainingPath, selectedPath] : [selectedPath, blockedPath, remainingPath];
            var group = CreateGroup();
            group.ReplaceMemberFiles(paths.Select(path => new GroupFileMemberViewModel(path, System.IO.Path.GetFileName(path), path, false)));
            var pendingPlaceholder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePlaceholder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceledPlaceholder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var indexed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new RecordingDashboardWorkspaceHost
            {
                ActiveDashboardId = group.Id,
                BeforePlaceholderAsync = async (path, ct) =>
                {
                    if (path != blockedPath)
                        return;
                    using var registration = ct.Register(() => canceledPlaceholder.TrySetResult());
                    pendingPlaceholder.TrySetResult();
                    await releasePlaceholder.Task;
                    ct.ThrowIfCancellationRequested();
                },
                PlaceholderCompleted = tab =>
                {
                    if (tab.FilePath == selectedPath && tab.IsIndexReady)
                        indexed.TrySetResult();
                }
            };
            host.Groups.Add(group);
            var coordinator = new DashboardOpenCoordinator(host, _ => Task.FromResult<IReadOnlyList<DashboardOpenTarget>>(
                    paths.Select(path => new DashboardOpenTarget(path)).ToArray()),
                (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            var load = coordinator.OpenGroupFilesAsync(group, requestLastMember && !requestMidLoad ? selectedPath : null);
            var drain = Task.CompletedTask;
            try
            {
                await pendingPlaceholder.Task.WaitAsync(timeout);
                if (requestMidLoad)
                    coordinator.PrioritizeDashboardMember(group.Id, selectedPath);
                await indexed.Task.WaitAsync(timeout);
                Assert.False(load.IsCompleted);
                var selectedTab = Assert.Single(host.Tabs);
                Assert.Same(selectedTab, host.SelectedTab);
                Assert.Equal(selectedPath, selectedTab.FilePath);
                Assert.True(selectedTab.IsIndexReady);

                drain = coordinator.CancelDashboardLoadAndWaitAsync(group.Id);
                await canceledPlaceholder.Task.WaitAsync(timeout);
                Assert.False(drain.IsCompleted);
                releasePlaceholder.TrySetResult();
                await Task.WhenAll(load, drain).WaitAsync(timeout);
                Assert.Same(selectedTab, Assert.Single(host.Tabs));
                Assert.Equal(DashboardLoadPhase.Canceled, group.LoadProgress.Phase);
            }
            finally
            {
                releasePlaceholder.TrySetResult();
                try { await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(load, drain)); }
                finally
                {
                    var sessions = host.Tabs.Select(tab => tab.ActiveSession).ToArray();
                    foreach (var tab in host.Tabs)
                        tab.Dispose();
                    await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(sessions.Select(session => session.ShutdownTask)));
                }
            }
        });
    }

    [Fact]
    public Task OpenGroupFilesAsync_IndexesTheLocalMemberBeforeBlockedHostsFreeGlobalSlots()
        => WpfTestHost.RunAsync(async () =>
        {
            const string localPath = @"C:\fixture\local.log";
            var remotePaths = Enumerable.Range(0, 6)
                .SelectMany(host => Enumerable.Range(0, 4).Select(file => $@"\\host-{host}\share\{file}.log"))
                .ToArray();
            var targets = remotePaths.Append(localPath).Select(path => new DashboardOpenTarget(path)).ToArray();
            var group = CreateGroup();
            using var tail = new StubFileTailService();
            // The session reads display metadata after indexing. Keep synthetic UNC hosts off the network.
            var lastModified = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local);
            var sessions = new FileSessionRegistry(new StubLogReaderService(), tail, new StubEncodingDetectionService(),
                TestUiDispatcher.Current, lastModifiedLocalProvider: _ => lastModified);
            sessions.LoadScheduler.SetForeground(group.Id);
            var releaseRemote = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var localReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new RecordingDashboardWorkspaceHost
            {
                ActiveDashboardId = group.Id,
                Sessions = sessions,
                PlaceholderCompleted = tab =>
                {
                    if (tab.FilePath == localPath && tab.IsIndexReady)
                        localReady.TrySetResult();
                }
            };
            host.Groups.Add(group);
            var coordinator = new DashboardOpenCoordinator(host, _ => Task.FromResult<IReadOnlyList<DashboardOpenTarget>>(targets),
                async (path, ct) =>
                {
                    if (!string.Equals(path, localPath, StringComparison.OrdinalIgnoreCase))
                        await releaseRemote.Task.WaitAsync(ct);
                    return DashboardFileProbeResult.Found;
                });
            var load = coordinator.OpenGroupFilesAsync(group, null);
            try
            {
                var timeout = TimeSpan.FromSeconds(5);
                await localReady.Task.WaitAsync(timeout);
                Assert.False(load.IsCompleted);
                releaseRemote.TrySetResult();
                await load.WaitAsync(timeout);
                Assert.Equal(targets.Length, group.LoadProgress.Ready);
                Assert.All(host.Tabs, tab => Assert.Equal(lastModified, tab.LastModifiedLocal));
            }
            finally
            {
                releaseRemote.TrySetResult();
                try { await WpfTestHost.DrainOwnedWorkAsync(load); }
                finally
                {
                    foreach (var tab in host.Tabs)
                        tab.Dispose();
                    sessions.Dispose();
                    await WpfTestHost.DrainOwnedWorkAsync(sessions.ShutdownTask);
                }
            }
        });

    [Fact]
    public Task ClosingAnAdmittedDashboardProbeKeepsItsHostPermitUntilThePhysicalReadReturns()
        => WpfTestHost.RunAsync(async () =>
        {
            const string path = @"\\fixture\logs\blocked.log";
            var timeout = TimeSpan.FromSeconds(5);
            var group = CreateGroup();
            group.ReplaceMemberFiles([new("blocked", "blocked.log", path, false)]);
            using var tail = new StubFileTailService();
            var sessions = new FileSessionRegistry(new StubLogReaderService(), tail, new StubEncodingDetectionService(),
                TestUiDispatcher.Current);
            var scheduler = sessions.LoadScheduler;
            scheduler.SetForeground(group.Id);
            using var extraReads = new CancellationTokenSource();
            var existing = new List<DashboardLoadScheduler.Lease>();
            var physicalProbeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePhysicalProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new RecordingDashboardWorkspaceHost { ActiveDashboardId = group.Id, Sessions = sessions };
            host.Groups.Add(group);
            var coordinator = new DashboardOpenCoordinator(host,
                _ => Task.FromResult<IReadOnlyList<DashboardOpenTarget>>([new(path)]),
                (probePath, ct) => DashboardFileProbe.ProbeOffUiAsync(probePath, ct, _ =>
                {
                    physicalProbeStarted.TrySetResult();
                    releasePhysicalProbe.Task.GetAwaiter().GetResult();
                    return DashboardFileProbeResult.Found;
                }));
            var load = Task.CompletedTask;
            Task<DashboardLoadScheduler.Lease>? next = null;
            try
            {
                for (var index = 0; index < 3; index++)
                    existing.Add(await scheduler.AcquireAsync($@"\\fixture\logs\read-{index}.log",
                        () => [group.Id], false, extraReads.Token).WaitAsync(timeout));
                load = coordinator.OpenGroupFilesAsync(group, null);
                await physicalProbeStarted.Task.WaitAsync(timeout);
                var tab = Assert.Single(host.Tabs);
                tab.Dispose();
                host.Tabs.Remove(tab);
                coordinator.CancelClosedTabOpen(group.Id, path);
                await load.WaitAsync(timeout);

                next = scheduler.AcquireAsync(path, () => [group.Id], false, extraReads.Token);
                Assert.False(next.IsCompleted);
                releasePhysicalProbe.TrySetResult();
                using var resumed = await next.WaitAsync(timeout);
            }
            finally
            {
                releasePhysicalProbe.TrySetResult();
                extraReads.Cancel();
                foreach (var lease in existing)
                    lease.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(load);
                if (next != null)
                {
                    try { (await next.WaitAsync(timeout)).Dispose(); }
                    catch (OperationCanceledException) when (extraReads.IsCancellationRequested) { }
                }
                foreach (var tab in host.Tabs)
                    tab.Dispose();
                sessions.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(sessions.ShutdownTask);
            }
        });

    [Fact]
    public Task OpenGroupFilesAsync_PublishesTerminalProgressAfterAnEarlierIndexDrains()
        => WpfTestHost.RunAsync(async () =>
        {
            const string blockedPath = @"C:\fixture\blocked.log";
            const string brokenPath = @"C:\fixture\broken.log";
            var failure = new System.IO.IOException("Synthetic placeholder registration failure.");
            var placeholderFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var host = new RecordingDashboardWorkspaceHost
            {
                BeforePlaceholderAsync = (path, _) =>
                {
                    if (path != brokenPath)
                        return Task.CompletedTask;
                    placeholderFailed.TrySetResult();
                    return Task.FromException(failure);
                }
            };
            var group = CreateGroup();
            host.Groups.Add(group);
            var coordinator = new DashboardOpenCoordinator(host,
                _ => Task.FromResult<IReadOnlyList<DashboardOpenTarget>>([new(blockedPath), new(brokenPath)]),
                async (_, ct) =>
                {
                    await releaseProbe.Task.WaitAsync(ct);
                    return DashboardFileProbeResult.Found;
                });
            var load = coordinator.OpenGroupFilesAsync(group, null);
            try
            {
                await placeholderFailed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(load.IsCompleted);
                Assert.True(group.IsDashboardLoading);
                releaseProbe.TrySetResult();
                Assert.Same(failure, await Assert.ThrowsAsync<System.IO.IOException>(() => load.WaitAsync(TimeSpan.FromSeconds(5))));
                Assert.True(Assert.Single(host.Tabs).IsIndexReady);
                Assert.Equal(DashboardLoadPhase.ReadyWithErrors, group.LoadProgress.Phase);
                Assert.Equal(1, group.LoadProgress.Ready);
                Assert.Equal(1, group.LoadProgress.Failed);
                Assert.False(group.IsDashboardLoading);
                Assert.False(host.IsDashboardLoading);
            }
            finally
            {
                releaseProbe.TrySetResult();
                try { await WpfTestHost.DrainOwnedWorkAsync(load); }
                catch (System.IO.IOException ex) when (ReferenceEquals(ex, failure)) { }
                finally { foreach (var tab in host.Tabs) tab.Dispose(); }
            }
        });

    [Fact]
    public Task OpenGroupFilesAsync_ReusesTheTabForANoncanonicalSavedPath()
        => WpfTestHost.RunAsync(async () =>
        {
            const string path = @"C:\fixture\sub\..\ready.log";
            var host = new RecordingDashboardWorkspaceHost();
            var group = CreateGroup();
            group.ReplaceMemberFiles([new("ready", "ready.log", path, false)]);
            host.Groups.Add(group);
            var coordinator = new DashboardOpenCoordinator(host,
                _ => Task.FromResult<IReadOnlyList<DashboardOpenTarget>>([new(path)]),
                (_, _) => Task.FromResult(DashboardFileProbeResult.Found));
            try
            {
                await coordinator.OpenGroupFilesAsync(group, null).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(1, group.LoadProgress.Ready);
                Assert.Equal(0, group.LoadProgress.Failed);
                var tab = Assert.Single(host.Tabs);
                Assert.True(tab.IsIndexReady);
                await coordinator.OpenGroupFilesAsync(group, null).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Same(tab, Assert.Single(host.Tabs));
            }
            finally { foreach (var tab in host.Tabs) tab.Dispose(); }
        });

    [Fact]
    public Task OpenGroupFilesAsync_TargetResolutionFailurePublishesFailedProgress()
        => WpfTestHost.RunAsync(async () =>
        {
            var host = new RecordingDashboardWorkspaceHost();
            var group = CreateGroup();
            host.Groups.Add(group);
            var failure = new System.IO.IOException("The test catalog could not be read.");
            var coordinator = new DashboardOpenCoordinator(host, _ => Task.FromException<IReadOnlyList<DashboardOpenTarget>>(failure));

            Assert.Same(failure, await Assert.ThrowsAsync<System.IO.IOException>(() => coordinator.OpenGroupFilesAsync(group, null)));
            Assert.Equal(DashboardLoadPhase.Failed, group.LoadProgress.Phase);
            Assert.False(host.IsDashboardLoading);
            Assert.Empty(host.Tabs);
        });

    [Fact]
    public async Task OpenGroupFilesAsync_InaccessibleTargetRetainsATruthfulFailureTab()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var host = new RecordingDashboardWorkspaceHost();
            var group = CreateGroup();
            host.Groups.Add(group);
            var coordinator = new DashboardOpenCoordinator(host,
                _ => Task.FromResult<IReadOnlyList<DashboardOpenTarget>>([new(@"C:\fixture\denied.log")]),
                (_, _) => Task.FromResult(DashboardFileProbeResult.AccessDenied));
            try
            {
                await coordinator.OpenGroupFilesAsync(group, null).WaitAsync(TimeSpan.FromSeconds(5));
                var tab = Assert.Single(host.Tabs);
                Assert.True(tab.HasLoadError);
                Assert.False(tab.IsIndexReady);
                Assert.Equal(1, group.LoadProgress.Failed);
                Assert.False(host.IsDashboardLoading);
            }
            finally { foreach (var tab in host.Tabs) tab.Dispose(); }
        });
    }

    private static LogGroupViewModel CreateGroup()
        => new(new LogGroup { Id = "dashboard-1", Name = "Dashboard", Kind = LogGroupKind.Dashboard }, _ => Task.CompletedTask);

    private sealed class RecordingDashboardWorkspaceHost : IDashboardWorkspaceHost
    {
        public ObservableCollection<LogGroupViewModel> Groups { get; } = new();
        public ObservableCollection<LogTabViewModel> Tabs { get; } = new();
        public LogTabViewModel? SelectedTab { get; set; }
        public bool ShowFullPathsInDashboard => false;
        public string? ActiveDashboardId { get; set; }
        public string DashboardTreeFilter => string.Empty;
        public bool IsDashboardLoading { get; set; }
        public string DashboardLoadingStatusText { get; set; } = string.Empty;
        public int DashboardLoadDepth { get; set; }
        public Func<string, CancellationToken, Task>? BeforePlaceholderAsync { get; init; }
        public FileSessionRegistry? Sessions { get; init; }
        public Action<LogTabViewModel>? PlaceholderCompleted { get; init; }
        public void NotifyFilteredTabsChanged() { }
        public void NotifyScopeMetadataChanged() { }
        public void EnsureSelectedTabInCurrentScope()
            => SelectedTab ??= Tabs.FirstOrDefault(tab => tab.ScopeDashboardId == ActiveDashboardId);
        public void ExitDashboardScopeIfCurrentDashboardFinishedEmpty(string dashboardId) { }
        public void BeginTabCollectionNotificationSuppression() { }
        public Task EndTabCollectionNotificationSuppressionAsync() => Task.CompletedTask;
        public Task OpenFilePathInScopeAsync(string path, string? scopeDashboardId, bool reloadIfLoadError = false,
            bool activateTab = true, bool deferVisibilityRefresh = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TabWorkspaceService.PreparedTabOpen?> PrepareDashboardFileOpenAsync(string path, string scopeDashboardId,
            CancellationToken ct = default) => throw new NotSupportedException();
        public Task FinalizeDashboardFileOpenAsync(TabWorkspaceService.PreparedTabOpen prepared, CancellationToken ct = default)
            => throw new NotSupportedException();
        public async Task<TabWorkspaceService.PreparedTabOpen?> CreateDashboardPlaceholderAsync(DashboardOpenTarget target, string dashboardId, CancellationToken ct)
        {
            var path = target.FilePath;
            if (BeforePlaceholderAsync != null)
                await BeforePlaceholderAsync(path, ct);
            var tab = new LogTabViewModel("file-" + Guid.NewGuid().ToString("N"), path, new StubLogReaderService(),
                new StubFileTailService(), new StubEncodingDetectionService(), new AppSettings(),
                skipInitialEncodingResolution: true, sessionRegistry: Sessions, initialEncoding: FileEncoding.Auto, scopeDashboardId: dashboardId);
            tab.SetDashboardContentRestoring(true);
            Tabs.Add(tab);
            var prepared = new TabWorkspaceService.PreparedTabOpen(tab, path, dashboardId, false, false);
            prepared.MarkCommitted();
            return prepared;
        }
        public Task CompleteDashboardPlaceholderAsync(TabWorkspaceService.PreparedTabOpen prepared, CancellationToken ct)
        {
            prepared.Tab.SetDashboardContentRestoring(false);
            PlaceholderCompleted?.Invoke(prepared.Tab);
            return Task.CompletedTask;
        }
        public LogTabViewModel? FindTabInScope(string path, string? dashboardId)
            => Tabs.FirstOrDefault(tab => string.Equals(tab.FilePath, path, StringComparison.OrdinalIgnoreCase) && tab.ScopeDashboardId == dashboardId);
    }
}
