namespace LogReader.Tests;

using LogReader.App.Services;

public sealed class DashboardLoadSchedulerTests
{
    [Fact]
    public async Task UncLargeReads_RequireOneActiveHostOperationAndNoPendingWork()
    {
        using var scheduler = new DashboardLoadScheduler();
        string[] scope = ["foreground"];
        scheduler.SetForeground(scope[0]);
        using var scan = await scheduler.AcquireAsync(@"\\host\share\scan", () => scope, false, default);
        Assert.True(scan.CanReadLargeUncBlocks());

        using (var remotePreview = await scheduler.AcquireAsync(@"\\other\share\preview", () => scope, true, default))
        {
            Assert.False(remotePreview.CanReadLargeUncBlocks());
            Assert.True(scan.CanReadLargeUncBlocks());
        }

        using (var sameHost = await scheduler.AcquireAsync(@"\\HOST\other\scan", () => scope, false, default))
        {
            Assert.False(scan.CanReadLargeUncBlocks());
            Assert.False(sameHost.CanReadLargeUncBlocks());
        }
        Assert.True(scan.CanReadLargeUncBlocks());

        using var local1 = await scheduler.AcquireAsync(@"C:\fixture\first", () => scope, false, default);
        using var local2 = await scheduler.AcquireAsync(@"C:\fixture\second", () => scope, false, default);
        Assert.False(local1.CanReadLargeUncBlocks());
        using var cancellation = new CancellationTokenSource();
        var pending = scheduler.AcquireAsync(@"C:\fixture\preview", () => scope, true, cancellation.Token);
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.False(scan.CanReadLargeUncBlocks());
        }
        finally
        {
            cancellation.Cancel();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(scan.CanReadLargeUncBlocks());
    }

    [Fact]
    public async Task AllScopes_ShareTheSameRootCapacity()
    {
        using var scheduler = new DashboardLoadScheduler();
        scheduler.SetForeground("A");
        using var first = await scheduler.AcquireAsync(@"C:\fixture\a", () => new[] { "A" }, false, default);
        using var second = await scheduler.AcquireAsync(@"C:\fixture\b", () => new[] { "A" }, false, default);
        var third = scheduler.AcquireAsync(@"C:\fixture\c", () => new[] { "B" }, false, default);
        Assert.False(third.IsCompleted);
        first.Dispose();
        using var admitted = await third.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SelectedPreview_PrecedesPendingIndexAndRequestsCooperativeYield()
    {
        using var scheduler = new DashboardLoadScheduler();
        scheduler.SetForeground("A");
        using var first = await scheduler.AcquireAsync(@"C:\fixture\a", () => new[] { "A" }, false, default);
        using var second = await scheduler.AcquireAsync(@"C:\fixture\b", () => new[] { "A" }, false, default);
        var index = scheduler.AcquireAsync(@"C:\fixture\c", () => new[] { "A" }, false, default);
        var preview = scheduler.AcquireAsync(@"C:\fixture\a", () => new[] { "A" }, true, default);
        Assert.True(first.ShouldYield());
        second.Dispose();
        using var previewLease = await preview.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(index.IsCompleted);
        previewLease.Dispose();
        using var indexLease = await index.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task PreviewBlockedOnOneHost_AllowsOtherHostAndLocalWork_AndGetsNextHostSlot()
    {
        using var scheduler = new DashboardLoadScheduler();
        scheduler.SetForeground("A");
        string[] foreground = ["A"];
        string[] background = ["B"];
        using var a1 = await scheduler.AcquireAsync(@"\\host-a\share\1", () => foreground, false, default);
        using var a2 = await scheduler.AcquireAsync(@"\\host-a\share\2", () => foreground, false, default);
        using var a3 = await scheduler.AcquireAsync(@"\\host-a\share\3", () => foreground, false, default);
        using var a4 = await scheduler.AcquireAsync(@"\\host-a\share\4", () => foreground, false, default);
        using var cancellation = new CancellationTokenSource();
        var index = scheduler.AcquireAsync(@"\\host-a\share\5", () => foreground, false, default);
        var canceled = scheduler.AcquireAsync(@"\\host-a\other\canceled", () => foreground, true, cancellation.Token);
        var preview = scheduler.AcquireAsync(@"\\host-a\other\preview", () => foreground, true, default);
        var hostB = scheduler.AcquireAsync(@"\\host-b\share\index", () => background, false, default);
        var local = scheduler.AcquireAsync(@"C:\fixture\index", () => foreground, false, default);

        using var b = await hostB.WaitAsync(TimeSpan.FromSeconds(5));
        using var c = await local.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(b.ShouldYield());
        Assert.False(c.ShouldYield());
        Assert.True(a1.ShouldYield());
        Assert.False(preview.IsCompleted);
        Assert.False(index.IsCompleted);

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        a1.Dispose();
        using var admittedPreview = await preview.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(index.IsCompleted);
        admittedPreview.Dispose();
        using var admittedIndex = await index.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SwitchingScopes_DemotesRunningWorkAndPromotesWaitingForeground()
    {
        using var scheduler = new DashboardLoadScheduler();
        scheduler.SetForeground("A");
        using var first = await scheduler.AcquireAsync(@"C:\fixture\a", () => new[] { "A" }, false, default);
        using var second = await scheduler.AcquireAsync(@"C:\fixture\a2", () => new[] { "A" }, false, default);
        var background = scheduler.AcquireAsync(@"C:\fixture\c", () => new[] { "C" }, false, default);
        var next = scheduler.AcquireAsync(@"C:\fixture\b", () => new[] { "B" }, false, default);
        scheduler.SetForeground("B");
        Assert.True(first.ShouldYield());
        first.Dispose();
        using var nextLease = await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(background.IsCompleted);
        second.Dispose();
        using var backgroundLease = await background.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task BackgroundLane_IsSingleAndRetainsArrivalOrder()
    {
        using var scheduler = new DashboardLoadScheduler();
        using var first = await scheduler.AcquireAsync(@"\\host-a\share\a", () => new[] { "A" }, false, default);
        var second = scheduler.AcquireAsync(@"\\host-b\share\b", () => new[] { "B" }, false, default);
        var third = scheduler.AcquireAsync(@"\\host-c\share\c", () => new[] { "C" }, false, default);
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);
        first.Dispose();
        using var secondLease = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(third.IsCompleted);
        secondLease.Dispose();
        using var thirdLease = await third.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CanceledWaiter_DoesNotBlockTheNextPreview()
    {
        using var scheduler = new DashboardLoadScheduler();
        scheduler.SetForeground("A");
        using var first = await scheduler.AcquireAsync(@"C:\fixture\a", () => new[] { "A" }, false, default);
        using var second = await scheduler.AcquireAsync(@"C:\fixture\b", () => new[] { "A" }, false, default);
        using var cancellation = new CancellationTokenSource();
        var canceled = scheduler.AcquireAsync(@"C:\fixture\a", () => new[] { "A" }, true, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        var next = scheduler.AcquireAsync(@"C:\fixture\a", () => new[] { "A" }, true, default);
        first.Dispose();
        using var admitted = await next.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackgroundOrder_UsesCycleArrivalRatherThanIoArrival_AndReloadGetsANewPlace(bool reload)
    {
        using var scheduler = new DashboardLoadScheduler();
        using var blocker = await scheduler.AcquireAsync(@"C:\fixture\blocker", () => new[] { "blocker" }, false, default);
        scheduler.BeginCycle("A");
        scheduler.BeginCycle("B");
        if (reload) scheduler.BeginCycle("A");
        var secondRequested = scheduler.AcquireAsync(@"C:\fixture\b", () => new[] { "B" }, false, default);
        var firstRequested = scheduler.AcquireAsync(@"C:\fixture\a", () => new[] { "A" }, false, default);
        blocker.Dispose();
        var first = reload ? secondRequested : firstRequested;
        var second = reload ? firstRequested : secondRequested;
        using var firstLease = await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(second.IsCompleted);
        firstLease.Dispose();
        using var secondLease = await second.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task MultipleHosts_StillRespectTheGlobalCapacity()
    {
        using var scheduler = new DashboardLoadScheduler();
        scheduler.SetForeground("A");
        var tasks = Enumerable.Range(0, 30).Select(i => scheduler.AcquireAsync($@"\\host-{i}\share\file",
            () => new[] { "A" }, false, default)).ToArray();
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            Assert.Equal(23, tasks.Count(task => task.IsCompletedSuccessfully));
            using var local = await scheduler.AcquireAsync(@"C:\fixture\first", () => new[] { "A" }, false, default).WaitAsync(timeout);
            var nextLocal = scheduler.AcquireAsync(@"C:\fixture\second", () => new[] { "A" }, false, default);
            Assert.False(nextLocal.IsCompleted);
            local.Dispose();
            using var next = await nextLocal.WaitAsync(timeout);
            Assert.Equal(23, tasks.Count(task => task.IsCompletedSuccessfully));
        }
        finally
        {
            scheduler.Dispose();
            foreach (var task in tasks)
            {
                if (task.IsCompletedSuccessfully)
                    (await task).Dispose();
                else
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            }
        }
    }
}
