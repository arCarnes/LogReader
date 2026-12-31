namespace LogReader.Tests;

using System.ComponentModel;
using System.IO;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;
using LogReader.Testing;

[Collection(nameof(ExclusiveTestCollection))]
public sealed partial class ByteFileSessionTests
{
    [Theory]
    [InlineData("scroll", false)]
    [InlineData("bottom", false)]
    [InlineData("search", false)]
    [InlineData("scroll", true)]
    [InlineData("bottom", true)]
    public Task FilteredNavigationReachesMatchesInSeparateByteWindows(string gesture, bool inverse)
    {
        var first = "match first " + new string('é', 300 * 1024);
        var second = "match second " + new string('漢', 200 * 1024);
        return WithByteTabAsync($"{first}\nhidden\n{second}\n", async (vm, tab, ct) =>
        {
            Assert.Equal(50, tab.ViewportLineCount);
            await ApplyFilterAsync(vm, inverse ? "hidden" : "match", inverse, ct);
            Assert.Equal(first, Assert.Single(tab.VisibleLines).Text);
            switch (gesture)
            {
                case "scroll":
                    await tab.RequestScrollBy(1).WaitAsync(TimeSpan.FromSeconds(5), ct);
                    break;
                case "bottom":
                    await tab.JumpToBottomCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                    break;
                case "search":
                    var result = await new SearchService().SearchFileAsync(tab.FilePath,
                        new SearchRequest { Query = "match second", UseByteLocations = true, MaxRetainedLineTextLength = 128 },
                        FileEncoding.Utf8, ct);
                    await tab.NavigateToByteSearchHitAsync(Assert.Single(result.Hits), tab.CurrentGenerationToken,
                        tab.SearchContentVersion).WaitAsync(TimeSpan.FromSeconds(5), ct);
                    break;
            }

            Assert.Equal(second, Assert.Single(tab.VisibleLines).Text);
            Assert.Equal(3, tab.VisibleLines[0].PhysicalLineNumber);
            tab.UpdateViewportLineCount(75);
            await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(second, Assert.Single(tab.VisibleLines).Text);
            await tab.RequestScrollBy(-1).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(first, Assert.Single(tab.VisibleLines).Text);
            vm.GlobalAutoScrollEnabled = true;
            await vm.AutoScrollSyncTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await WaitForStateAsync(tab, () => tab.VisibleLines.FirstOrDefault()?.Text == second, ct);
        });
    }

    [Fact]
    public Task RapidThumbBurstDoesNotDispatchQueuedReadsBehindAnIssuedRead()
        => WithByteTabAsync(string.Concat(Enumerable.Range(1, 20_000).Select(i => $"row {i:D5}\n")), async (_, tab, ct) =>
        {
            const int burstSize = 32;
            var competingAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCompetition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstIssued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var issued = 0;
            var competition = tab.ActiveSession.RunInteractiveReadAsync(async () =>
            {
                competingAdmitted.TrySetResult();
                await releaseCompetition.Task.WaitAsync(ct);
                return true;
            }, ct);
            using var diagnostics = new BaselineIoDiagnostics([tab.FilePath])
            {
                OnBytePayloadReadIssued = () =>
                {
                    if (Interlocked.Increment(ref issued) != 1)
                        return ValueTask.CompletedTask;
                    firstIssued.TrySetResult();
                    return new ValueTask(releaseRead.Task);
                }
            };

            var seeks = new List<Task<bool>>();
            try
            {
                await competingAdmitted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                seeks.Add(Assert.IsAssignableFrom<Task<bool>>(tab.RequestScrollTo(650_000)));
                await firstIssued.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                for (var i = 1; i <= burstSize; i++)
                    seeks.Add(Assert.IsAssignableFrom<Task<bool>>(tab.RequestScrollTo(i * 900_000 / burstSize)));
                Assert.False(seeks[0].IsCompleted);
                Assert.False(seeks[^1].IsCompleted);
                Assert.Equal(1, Volatile.Read(ref issued));

                releaseRead.TrySetResult();
                foreach (var seek in seeks.Take(burstSize))
                    Assert.False(await seek.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.True(await seeks[^1].WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal("row 18001", tab.VisibleLines[0].Text);
                Assert.Equal(2, Volatile.Read(ref issued));
                var interval = diagnostics.TakeInterval("thumb burst", 0);
                Assert.Equal(2, Assert.Single(interval.Work, item => item.Operation == "dashboardAdmitted").Started);
                var payload = Assert.Single(interval.Reads, item => item.Operation == "bytePayload");
                Assert.InRange(payload.Calls, 1, 2);
                Assert.InRange(payload.Bytes, ByteWindowReader.PageBytes, 2L * ByteWindowReader.PageBytes);
            }
            finally
            {
                releaseRead.TrySetResult();
                releaseCompetition.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(seeks.Append(competition)));
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task FilteredReversePagingRespectsPrecedingByteCoverage(bool inverse)
    {
        var matches = Enumerable.Range(1, 10)
            .Select(i => $"match {i:D2} " + new string('x', i == 4 ? 200 * 1024 : 600 * 1024))
            .ToArray();
        return WithByteTabAsync(string.Join("\nhidden\n", matches) + "\n", async (vm, tab, ct) =>
        {
            await ApplyFilterAsync(vm, inverse ? "hidden" : "match", inverse, ct);
            Assert.Equal(matches[0], tab.VisibleLines[0].Text);
            await tab.RequestScrollBy(tab.ViewportLineCount).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[1], tab.VisibleLines[0].Text);
            await tab.RequestScrollBy(tab.ViewportLineCount).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[2], tab.VisibleLines[0].Text);
            await tab.RequestScrollBy(-tab.ViewportLineCount).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[1], tab.VisibleLines[0].Text);
            await tab.RequestScrollBy(tab.ViewportLineCount).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[2], tab.VisibleLines[0].Text);
            await tab.RequestScrollBy(tab.ViewportLineCount).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[4], tab.VisibleLines[0].Text);
            await tab.RequestScrollBy(-tab.ViewportLineCount).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[2], tab.VisibleLines[0].Text);
            await tab.RequestScrollBy(-tab.ViewportLineCount).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[1], tab.VisibleLines[0].Text);

            await tab.RequestScrollBy(-3).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[0], tab.VisibleLines[0].Text);
            await tab.RequestScrollBy(-3).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[0], tab.VisibleLines[0].Text);
            await tab.RequestScrollTo(LogViewportService.ByteScrollMaximum).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[^1], tab.VisibleLines[^1].Text);
            tab.UpdateViewportLineCount(75);
            await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[^1], tab.VisibleLines[^1].Text);
            await tab.RequestScrollBy(3).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[^1], tab.VisibleLines[^1].Text);
            await tab.RequestScrollTo(0).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(matches[0], tab.VisibleLines[0].Text);
        });
    }

    [Fact]
    public Task ManualByteScrollingDoesNotRepublishReadinessOrCommands()
        => WithByteTabAsync(string.Concat(Enumerable.Repeat("log row\n", 100)), async (_, tab, ct) =>
        {
            var properties = new List<string?>();
            var commandUpdates = 0;
            tab.PropertyChanged += (_, args) => properties.Add(args.PropertyName);
            tab.JumpToBottomCommand.CanExecuteChanged += (_, _) => commandUpdates++;
            var offset = tab.VisibleLines[0].SourceBounds?.Start;
            for (var i = 0; i < 3; i++)
                await tab.RequestScrollBy(1).WaitAsync(TimeSpan.FromSeconds(5), ct);

            Assert.True(tab.VisibleLines[0].SourceBounds?.Start > offset);
            Assert.Contains(nameof(tab.ScrollBarValue), properties);
            Assert.DoesNotContain(nameof(tab.IsOpenReady), properties);
            Assert.DoesNotContain(nameof(tab.ShowViewportContent), properties);
            Assert.Equal(0, commandUpdates);
        });

    [Fact]
    public Task RepeatedVisibilityRefreshDoesNotSupersedeAManualByteJump()
        => WithByteTabAsync(string.Concat(Enumerable.Range(1, 1_000).Select(i => $"row {i:D4}\n")), async (_, tab, ct) =>
        {
            var gate = tab.ActiveSession.DebugLineIndexLock;
            Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Task? jump = null;
            try
            {
                tab.UpdateViewportLineCount(60);
                jump = tab.RequestScrollTo(LogViewportService.ByteScrollMaximum / 2);
                Assert.False(jump.IsCompleted);
                // A dashboard member can publish visibility while the selected tab is jumping.
                tab.OnBecameVisible(resumeTailing: false);
            }
            finally
            {
                gate.Release();
                if (jump != null)
                    await WpfTestHost.DrainOwnedWorkAsync(jump);
            }
            await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("row 0501", tab.VisibleLines[0].Text);
            Assert.Null(tab.VisibleLines[0].DisplayLineNumber);
        });

    [Fact]
    public Task TurningOffFollowSupersedesAnInFlightAutomaticByteJump()
        => WithByteTabAsync(string.Concat(Enumerable.Range(1, 100).Select(i => $"row {i:D3}\n")), async (_, tab, ct) =>
        {
            tab.AutoScrollEnabled = true;
            var guard = Assert.IsType<LogTabViewModel.AutomaticViewportGuard>(tab.CaptureAutomaticViewportGuard());
            var gate = tab.ActiveSession.DebugLineIndexLock;
            Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Task<bool>? pending = null;
            try
            {
                pending = tab.MoveViewportToBottomAsync(guard);
                Assert.False(pending.IsCompleted);
                tab.AutoScrollEnabled = false;
            }
            finally
            {
                gate.Release();
                if (pending != null)
                    await WpfTestHost.DrainOwnedWorkAsync(pending);
            }
            Assert.False(await pending!);
            Assert.Equal("row 001", tab.VisibleLines[0].Text);
        });

    [Fact]
    public Task RapidByteThumbDestinationsPublishOnlyTheLatestAfterReadAdmission()
        => WithByteTabAsync(string.Concat(Enumerable.Range(1, 20_000).Select(i => $"row {i:D5}\n")), async (_, tab, ct) =>
        {
            using var diagnostics = new BaselineIoDiagnostics([tab.FilePath]);
            var gate = tab.ActiveSession.DebugLineIndexLock;
            Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(5), ct));
            var seeks = new List<Task<bool>>();
            try
            {
                for (var i = 1; i <= 32; i++)
                    seeks.Add(Assert.IsAssignableFrom<Task<bool>>(tab.RequestScrollTo(i * 12_500)));
                Assert.False(seeks[^1].IsCompleted);
                Assert.Empty(diagnostics.TakeInterval("waiting-for-source", 0).Reads);
            }
            finally
            {
                gate.Release();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(seeks));
            }

            foreach (var seek in seeks.Take(31))
                Assert.False(await seek);
            Assert.True(await seeks[^1]);
            Assert.Equal("row 08001", tab.VisibleLines[0].Text);
            var completed = diagnostics.TakeInterval("read-published", 0);
            Assert.Equal(1, Assert.Single(completed.Work, item => item.Operation == "dashboardAdmitted").Started);
            Assert.Equal(1, Assert.Single(completed.Reads, item => item.Operation == "bytePayload").Calls);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SourceChangeDiscardsPreFilterBytePosition(bool replace)
    {
        var original = string.Concat(Enumerable.Range(1, 1_000).Select(i => $"row {i:D4}\n"));
        var tail = new StubFileTailService();
        return WithByteTabAsync(original, async (vm, tab, ct) =>
        {
            await tab.RequestScrollTo(LogViewportService.ByteScrollMaximum / 2).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("row 0501", tab.VisibleLines[0].Text);
            await ApplyFilterAsync(vm, "row", inverse: false, ct);

            if (replace)
            {
                File.Move(tab.FilePath, tab.FilePath + ".retired");
                await File.WriteAllTextAsync(tab.FilePath, original.Replace("row", "new"), ct);
                tail.RaiseFileRotated(tab.FilePath);
            }
            else
                tab.Encoding = FileEncoding.Utf8Bom;

            var expected = replace ? "new 0001" : "row 0001";
            await WaitForStateAsync(tab, () => tab.ShowViewportContent && !tab.IsFilterActive &&
                tab.VisibleLines.FirstOrDefault()?.Text == expected, ct);
            await ApplyFilterAsync(vm, replace ? "new" : "row", inverse: false, ct);
            await tab.ClearFilterAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(expected, tab.VisibleLines[0].Text);
        }, tailService: tail);
    }

    [Fact]
    public Task ZeroMatchByteFilterRetainsSnapshotAndActiveState()
        => WithByteTabAsync("ordinary log row\n", async (vm, tab, ct) =>
        {
            await ApplyFilterAsync(vm, "missing match", inverse: false, ct);
            Assert.True(tab.ShowViewportContent);
            Assert.Empty(tab.VisibleLines);
            Assert.Equal(0, tab.DisplayLineCount);
            Assert.Equal(0, tab.FilteredLineCount);
            var active = Assert.IsType<LogFilterSession.FilterSnapshot>(tab.CaptureActiveFilterSnapshot());
            Assert.NotNull(active.ByteMap);
            await tab.ClearFilterAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(tab.IsFilterActive);
            Assert.True(await tab.RestoreFilterSnapshotAsync(active, ct));
            Assert.True(tab.IsFilterActive);
            Assert.Empty(tab.VisibleLines);
        });

    [Fact]
    public Task FilteredNavigationStepsPastAnOversizedMatch()
        => WithByteTabAsync($"match oversized {new string('x', 2 * ByteWindowReader.MaximumWindowBytes)}\nmatch normal\n",
            async (vm, tab, ct) =>
            {
                await ApplyFilterAsync(vm, "match", inverse: false, ct);
                Assert.NotNull(Assert.Single(tab.VisibleLines).SourceFragment);
                await tab.RequestScrollBy(1).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("match normal", Assert.Single(tab.VisibleLines).Text);
                await tab.RequestScrollBy(-1).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.NotNull(Assert.Single(tab.VisibleLines).SourceFragment);
            });

    [Fact]
    public Task SearchResultCommandSelectsAndCopiesAnOversizedFilteredHit()
    {
        var oversized = "match oversized " + new string('x', 2 * ByteWindowReader.MaximumWindowBytes);
        var messages = new StubMessageBoxService();
        return WithByteTabAsync($"{oversized}\nmatch normal\n", async (vm, tab, ct) =>
        {
            await ApplyFilterAsync(vm, "match", inverse: false, ct);
            await tab.RequestScrollBy(1).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("match normal", Assert.Single(tab.VisibleLines).Text);

            vm.SearchPanel.Query = "match oversized";
            vm.SearchPanel.TargetMode = SearchFilterTargetMode.CurrentTab;
            await vm.SearchPanel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
            var result = Assert.Single(vm.SearchPanel.Results);
            var hit = Assert.Single(result.Hits);
            await result.NavigateToHitCommand.ExecuteAsync(hit).WaitAsync(TimeSpan.FromSeconds(5), ct);

            var selected = Assert.Single(tab.VisibleLines);
            Assert.NotNull(selected.SourceFragment);
            Assert.True(tab.IsByteRowSelected(selected));
            string? copied = null;
            await tab.CopySelectedLinesAsync(text => copied = text, ct);
            Assert.Equal(oversized, copied);
            await tab.RequestScrollBy(1).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("match normal", Assert.Single(tab.VisibleLines).Text);

            // Keep the identity, extent, and clipped prefix while changing the unrendered text.
            await using (var writer = new FileStream(tab.FilePath, FileMode.Open, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete))
            {
                writer.Position = ByteWindowReader.MaximumWindowBytes;
                await writer.WriteAsync("y"u8.ToArray(), ct);
            }
            await Assert.ThrowsAsync<IOException>(() => tab.NavigateToByteSearchHitAsync(result.GetHitForCopy(hit),
                tab.CurrentGenerationToken, tab.SearchContentVersion));
            Assert.Equal("match normal", Assert.Single(tab.VisibleLines).Text);

            // A same-size replacement with the same displayed prefix must not validate the old hit.
            var replacement = tab.FilePath + ".replacement";
            await File.WriteAllTextAsync(replacement, $"{oversized[..^1]}y\nmatch normal\n", ct);
            File.Move(tab.FilePath, tab.FilePath + ".retired");
            File.Move(replacement, tab.FilePath);
            await result.NavigateToHitCommand.ExecuteAsync(hit).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("Search Result Navigation Failed", messages.LastCaption);
            Assert.Equal("match normal", Assert.Single(tab.VisibleLines).Text);
        }, messages);
    }

    internal static Task WithByteTabAsync(string content, Func<MainViewModel, LogTabViewModel, CancellationToken, Task> test,
        StubMessageBoxService? messages = null, StubFileTailService? tailService = null, System.Text.Encoding? fileEncoding = null)
        => WpfTestHost.RunAsync(async ct =>
        {
            var directory = Directory.CreateTempSubdirectory("WeezTail-byte-tab-");
            using var paths = AppPaths.BeginTestScope(rootPath: directory.FullName);
            using var tail = tailService ?? new StubFileTailService();
            var files = new StubLogFileRepository();
            var groups = new StubLogGroupRepository();
            var reader = new StubLogReaderService();
            reader.BuildFailures.UnionWith(Enum.GetValues<FileEncoding>());
            var detector = new FileEncodingDetectionService();
            var workspace = new WorkspaceServicesFactory(files, groups, reader, tail, detector, WpfUiDispatcher.Instance,
                useByteNavigation: true);
            var vm = new MainViewModel(files, groups, new StubSettingsRepository(), reader, new SearchService(), tail, detector,
                enableLifecycleTimer: false, fileDialogService: null, messageBoxService: messages, settingsDialogService: null,
                bulkOpenPathsDialogService: null, settingsViewModelFactory: null, persistedStateRecoveryCoordinator: null,
                workspaceFactory: workspace, logAppearanceService: null, tabLifecycleScheduler: null, fileCatalogService: null,
                tabWorkspace: null, dashboardWorkspace: null);
            try
            {
                var file = Path.Combine(directory.FullName, "fixture.log");
                await File.WriteAllTextAsync(file, content, fileEncoding ?? new System.Text.UTF8Encoding(false), ct);
                await vm.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                vm.GlobalAutoScrollEnabled = false;
                await vm.OpenFilePathAsync(file, ct: ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
                var tab = Assert.IsType<LogTabViewModel>(vm.SelectedTab);
                Assert.True(tab.UsesByteNavigation);
                await WaitForStateAsync(tab, () => tab.ShowViewportContent, ct);
                tab.UpdateViewportLineCount(50);
                await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await test(vm, tab, ct);
                Assert.Equal(0, reader.BuildIndexCallCount);
                Assert.Equal(0, reader.UpdateIndexCallCount);
                Assert.Equal(0, reader.ReadLinesCallCount);
            }
            finally
            {
                vm.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(vm.ShutdownTask);
                directory.Delete(recursive: true);
            }
        });

    private static async Task ApplyFilterAsync(MainViewModel vm, string query, bool inverse, CancellationToken ct, bool regex = false)
    {
        var panel = vm.FilterPanel;
        panel.Query = query;
        panel.IsRegex = regex;
        panel.ExcludeMatches = inverse;
        panel.TargetMode = SearchFilterTargetMode.CurrentTab;
        await panel.ApplyFilterCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(vm.SelectedTab?.IsFilterActive, panel.StatusText);
    }

    [Fact]
    public Task CandidateOpenAndWindowReadsShareOneReadableSessionWithoutBuildingAnIndex()
        => WpfTestHost.RunAsync(async ct =>
        {
            var directory = Directory.CreateTempSubdirectory("WeezTail-byte-session-");
            var reader = new StubLogReaderService();
            reader.BuildFailures.UnionWith(Enum.GetValues<FileEncoding>());
            using var tail = new StubFileTailService();
            var registry = new FileSessionRegistry(reader, tail, new FileEncodingDetectionService(), useByteNavigation: true)
            {
                WarmRetentionDuration = TimeSpan.Zero
            };
            try
            {
                var path = Path.Combine(directory.FullName, "fixture.log");
                await File.WriteAllTextAsync(path, "first\r\nsecond\nthird", ct);
                using var primary = registry.Acquire(path, FileEncoding.Auto);
                using var alias = registry.Acquire(path, FileEncoding.Auto);
                Assert.Same(primary.Session, alias.Session);
                var session = primary.Session;

                await session.EnsureInteractiveLoadAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.True(session.HasReadableFile, session.LastErrorMessage);
                Assert.Equal(FileLoadPhase.Readable, session.LoadPhase);
                Assert.True(session.HasNoLineIndex);
                Assert.Equal(19, session.FileSizeBytes);
                Assert.NotNull(session.ReadableSnapshot);
                Assert.Null(await session.ReadRecentPreviewAsync(ct));

                var window = await alias.Session.ReadByteWindowAsync(new(ByteWindowDirection.End, 0, 2), ct)
                    .WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(session.ReadableSnapshot, window.Snapshot);
                Assert.Equal(new[] { "second", "third" }, window.Rows.Select(row => row.Text));
                Assert.Equal(19, window.ManagedBytesRead);
                var reused = await primary.Session.ReadByteWindowAsync(new(ByteWindowDirection.Forward, 7, 2), ct);
                Assert.Equal(window.Rows, reused.Rows);
                Assert.Equal(0, reused.ManagedBytesRead);
                Assert.Equal(0, reader.BuildIndexCallCount);
                Assert.Equal(0, reader.UpdateIndexCallCount);
                Assert.Equal(0, reader.ReadLinesCallCount);
            }
            finally
            {
                registry.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(registry.ShutdownTask);
                directory.Delete(recursive: true);
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CandidateDashboardOpensMembersWithoutIndexingAndNavigatesTheSelectedViewport(bool missingSibling)
        => WpfTestHost.RunAsync(async ct =>
        {
            var directory = Directory.CreateTempSubdirectory("WeezTail-byte-dashboard-");
            using var paths = AppPaths.BeginTestScope(rootPath: directory.FullName);
            var reader = new StubLogReaderService();
            reader.BuildFailures.UnionWith(Enum.GetValues<FileEncoding>());
            using var tail = new StubFileTailService();
            var fileRepository = new StubLogFileRepository();
            var groupRepository = new StubLogGroupRepository();
            var settings = new StubSettingsRepository();
            var detector = new FileEncodingDetectionService();
            var files = new List<string> { Path.Combine(directory.FullName, "first.log"), Path.Combine(directory.FullName, "second.log") };
            if (missingSibling)
                files.Add(Path.Combine(directory.FullName, "missing.log"));
            const int rowCount = 24_000;
            var text = string.Concat(Enumerable.Range(1, rowCount).Select(line => $"row {line:D6}\n"));
            var oversized = new string('x', 3 * ByteWindowReader.MaximumWindowBytes);
            var firstCopyHit = new string('é', 10_000) + " copy-candidate";
            var secondCopyHit = "copy-candidate " + new string('漢', 12_000);
            await File.WriteAllTextAsync(files[0], text, ct);
            await File.WriteAllTextAsync(files[1], text + oversized + "\r\nsuffix\n" + firstCopyHit + "\r\n" + secondCopyHit + "\n", ct);
            var entries = await fileRepository.GetOrCreateByPathsAsync(files);
            await groupRepository.AddAsync(new LogGroup { Id = "byte-dashboard", Name = "Byte dashboard", FileIds = files.Select(path => entries[path].Id).ToList() });

            var siblingProbeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releaseSiblingProbe = new ManualResetEventSlim();
            var factory = new WorkspaceServicesFactory(fileRepository, groupRepository, reader, tail, detector,
                WpfUiDispatcher.Instance, lastModifiedLocalProvider: path =>
                {
                    if (string.Equals(path, files[1], StringComparison.OrdinalIgnoreCase))
                    {
                        siblingProbeStarted.TrySetResult();
                        releaseSiblingProbe.Wait(ct);
                    }
                    return File.GetLastWriteTime(path);
                }, useByteNavigation: true);
            var vm = new MainViewModel(fileRepository, groupRepository, settings, reader, new SearchService(), tail, detector,
                enableLifecycleTimer: false, fileDialogService: null, messageBoxService: null, settingsDialogService: null,
                bulkOpenPathsDialogService: null, settingsViewModelFactory: null, persistedStateRecoveryCoordinator: null,
                workspaceFactory: factory, logAppearanceService: null, tabLifecycleScheduler: null, fileCatalogService: null,
                tabWorkspace: null, dashboardWorkspace: null);
            Task? dashboardLoad = null;
            try
            {
                await vm.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                vm.GlobalAutoScrollEnabled = false;
                var dashboard = Assert.Single(vm.Groups);
                dashboardLoad = vm.HandleDashboardGroupInvokedAsync(dashboard);
                await siblingProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                var tab = Assert.IsType<LogTabViewModel>(vm.SelectedTab);
                await WaitForStateAsync(tab, () => tab.ShowViewportContent, ct);
                Assert.False(dashboardLoad.IsCompleted);
                Assert.Equal("row 000001", tab.VisibleLines[0].Text);

                vm.SearchPanel.Query = "row 000001";
                vm.SearchPanel.TargetMode = SearchFilterTargetMode.CurrentTab;
                await vm.SearchPanel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Single(vm.SearchPanel.Results);

                vm.SearchPanel.TargetMode = SearchFilterTargetMode.AllOpenTabs;
                Assert.True(vm.SearchPanel.AreExecutionControlsEnabled);
                var search = vm.SearchPanel.ExecuteSearchCommand.ExecuteAsync(null);
                await WaitForStateAsync(vm.SearchPanel, () => vm.SearchPanel.Results.Any(result => result.HitCount == 1), ct);
                Assert.False(search.IsCompleted);
                Assert.Equal(tab.FilePath, Assert.Single(vm.SearchPanel.Results, result => result.HitCount > 0).FilePath);

                releaseSiblingProbe.Set();
                await search.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(2, vm.SearchPanel.Results.Sum(result => result.HitCount));
                await dashboardLoad.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(missingSibling ? DashboardLoadPhase.ReadyWithErrors : DashboardLoadPhase.Ready, dashboard.LoadProgress.Phase);
                Assert.Equal(2, dashboard.LoadProgress.Ready);
                Assert.Equal(missingSibling ? 1 : 0, dashboard.LoadProgress.Failed);
                Assert.Equal(2, vm.Tabs.Count(member => member.IsOpenReady));
                if (missingSibling)
                {
                    var failed = Assert.Single(vm.Tabs, member => member.FilePath == files[2]);
                    Assert.True(failed.HasLoadError);
                    var message = Assert.IsType<string>(failed.ActiveSession.LastErrorMessage);
                    Assert.DoesNotContain("Error: ", message);
                    Assert.Equal($"Error: {message}", failed.DisplayStatusText);
                    Assert.Empty(failed.VisibleLines);
                }
                Assert.Same(tab, vm.SelectedTab);
                Assert.True(tab.ShowViewportContent);
                Assert.Equal("row 000001", tab.VisibleLines[0].Text);
                Assert.Equal(1, tab.VisibleLines[0].DisplayLineNumber);
                var sibling = Assert.Single(vm.Tabs, member => member.FilePath == files[1]);
                Assert.Empty(sibling.VisibleLines);

                await tab.RequestScrollTo(LogViewportService.ByteScrollMaximum / 2).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("row 012001", tab.VisibleLines[0].Text);
                Assert.Null(tab.VisibleLines[0].DisplayLineNumber);
                Assert.True(tab.SelectByteRow(tab.VisibleLines[0], extend: false, toggle: false));
                await tab.RequestScrollBy(1).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("row 012002", tab.VisibleLines[0].Text);
                Assert.True(tab.SelectByteRow(tab.VisibleLines[1], extend: true, toggle: false));
                Assert.True(tab.IsByteRowSelected(tab.VisibleLines[0]));
                Assert.True(tab.IsByteRowSelected(tab.VisibleLines[1]));
                string? copied = null;
                await tab.CopySelectedLinesAsync(value => copied = value, ct);
                Assert.Equal(string.Join(Environment.NewLine, "row 012001", "row 012002", "row 012003"), copied);
                Assert.True(tab.SelectByteRow(tab.VisibleLines[0], extend: false, toggle: true));
                await tab.CopySelectedLinesAsync(value => copied = value, ct);
                Assert.Equal(string.Join(Environment.NewLine, "row 012001", "row 012003"), copied);

                var recent = tab.CaptureRecentState();
                vm.SelectedTab = sibling;
                await sibling.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("row 000001", sibling.VisibleLines[0].Text);
                await sibling.RequestScrollTo(LogViewportService.ByteScrollMaximum / 2).WaitAsync(TimeSpan.FromSeconds(5), ct);
                var fragment = Assert.Single(sibling.VisibleLines);
                Assert.NotNull(fragment.SourceFragment);
                await sibling.SelectByteRowAsync(fragment, extend: false, toggle: false).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.True(sibling.IsByteRowSelected(fragment));
                await sibling.CopySelectedLinesAsync(value => copied = value, ct);
                Assert.Equal(oversized, copied);
                vm.SelectedTab = tab;
                Assert.True(tab.HasCopyableSelection);
                await tab.NavigateToLineAsync(17).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("row 000017", tab.VisibleLines[0].Text);
                Assert.Equal(17, tab.VisibleLines[0].DisplayLineNumber);
                Assert.NotNull(recent.ByteAnchor);
                await tab.RestoreRecentStateAsync(recent, ct);
                Assert.Equal("row 012002", tab.VisibleLines[0].Text);

                vm.SearchPanel.Query = "row 012003";
                vm.SearchPanel.TargetMode = SearchFilterTargetMode.CurrentTab;
                vm.SearchPanel.SearchDataMode = SearchDataMode.DiskSnapshot;
                Assert.True(vm.SearchPanel.AreExecutionControlsEnabled);
                await vm.SearchPanel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                var results = Assert.Single(vm.SearchPanel.Results);
                var hit = Assert.Single(results.Hits);
                Assert.Equal(12003, hit.LineNumber);
                Assert.NotNull(hit.SourceBounds);
                await results.NavigateToHitCommand.ExecuteAsync(hit).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("row 012003", tab.VisibleLines[0].Text);
                Assert.True(tab.IsByteRowSelected(tab.VisibleLines[0]));
                Assert.Equal(12003, tab.VisibleLines[0].DisplayLineNumber);

                vm.SelectedTab = sibling;
                var clipboard = new RecordingClipboard();
                using var panel = new SearchPanelViewModel(new SearchService(), vm, uiDispatcher: WpfUiDispatcher.Instance,
                    clipboard: clipboard) { Query = "copy-candidate", TargetMode = SearchFilterTargetMode.CurrentTab };
                try
                {
                    await panel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                    var copyResults = Assert.Single(panel.Results).CaptureHitsForCopy();
                    Assert.Equal(2, copyResults.Length);
                    Assert.All(copyResults, result => Assert.True(result.LineTextTruncated));
                    await panel.CopyAllResultsCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                    Assert.Equal(string.Join(Environment.NewLine, firstCopyHit, secondCopyHit), clipboard.Text);
                }
                finally
                {
                    panel.Dispose();
                    await WpfTestHost.DrainOwnedWorkAsync(panel.ShutdownTask);
                }
                await VerifyByteFiltersAsync(vm, sibling, tail, ct);
                await VerifyIndependentByteSessionsAsync(vm, tab, ct);
                await VerifyLiveByteSearchAsync(vm, tab, tail, ct);
                await VerifyByteMonitorHandoffAsync(vm, tab, tail, ct);
                Assert.Equal(0, reader.BuildIndexCallCount);
                Assert.Equal(0, reader.UpdateIndexCallCount);
                Assert.Equal(0, reader.ReadLinesCallCount);
            }
            finally
            {
                releaseSiblingProbe.Set();
                vm.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(vm.ShutdownTask, dashboardLoad ?? Task.CompletedTask));
                directory.Delete(recursive: true);
            }
        });

    private static async Task VerifyIndependentByteSessionsAsync(MainViewModel vm, LogTabViewModel dashboardTab, CancellationToken ct)
    {
        vm.SelectedTab = dashboardTab;
        await WaitForStateAsync(dashboardTab, () => dashboardTab.ShowViewportContent, ct);
        var first = dashboardTab.VisibleLines[0];
        var gate = dashboardTab.ActiveSession.DebugLineIndexLock;
        Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Task? stale = null;
        try
        {
            stale = dashboardTab.RequestScrollTo(LogViewportService.ByteScrollMaximum);
            Assert.False(stale.IsCompleted);
            vm.ActivateAdHocScope();
        }
        finally
        {
            gate.Release();
            if (stale != null)
                await WpfTestHost.DrainOwnedWorkAsync(stale);
        }

        Assert.False(dashboardTab.ShowViewportContent);
        Assert.Equal(first.SourceBounds, dashboardTab.VisibleLines[0].SourceBounds);
        await vm.OpenFilePathInScopeAsync(dashboardTab.FilePath, scopeDashboardId: null, ct: ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        var adHoc = Assert.IsType<LogTabViewModel>(vm.SelectedTab);
        Assert.NotSame(dashboardTab, adHoc);
        Assert.NotSame(dashboardTab.ActiveSession, adHoc.ActiveSession);
        await WaitForStateAsync(adHoc, () => adHoc.ShowViewportContent, ct);
        Assert.False(adHoc.HasCopyableSelection);
        Assert.True(adHoc.SelectByteRow(adHoc.VisibleLines[0], extend: false, toggle: false));
        await adHoc.RequestScrollTo(LogViewportService.ByteScrollMaximum / 2).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(first.SourceBounds, dashboardTab.VisibleLines[0].SourceBounds);
        await vm.CloseTabCommand.ExecuteAsync(adHoc).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.DoesNotContain(adHoc, vm.Tabs);
        await vm.HandleDashboardGroupInvokedAsync(vm.Groups.Single()).WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SelectedTab = dashboardTab;
        await WaitForStateAsync(dashboardTab, () => dashboardTab.ShowViewportContent, ct);
        Assert.Equal(first.SourceBounds, dashboardTab.VisibleLines[0].SourceBounds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SelectedByteFilterRestorePublishesSearchReadinessWithBlockedSibling(bool cancel)
        => WithByteTabAsync("match\nordinary row\n", async (vm, tab, ct) =>
        {
            var siblingPath = tab.FilePath + ".sibling";
            await File.WriteAllTextAsync(siblingPath, "sibling\n", ct);
            await vm.OpenFilePathInScopeAsync(siblingPath, null, activateTab: false, ct: ct)
                .WaitAsync(TimeSpan.FromSeconds(5), ct);
            var sibling = Assert.Single(vm.Tabs, item => item != tab);
            sibling.SetDashboardContentRestoring(true, waitForFilter: true);

            await ApplyFilterAsync(vm, "match", inverse: false, ct);
            var saved = Assert.IsType<LogFilterSession.FilterSnapshot>(tab.CaptureActiveFilterSnapshot());
            await tab.ClearFilterAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var panel = vm.SearchPanel;
            panel.TargetMode = SearchFilterTargetMode.CurrentTab;
            var reasons = new List<bool>();
            var controls = new List<bool>();
            var commands = new List<bool>();
            panel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(panel.ExecutionWaitReason))
                    reasons.Add(panel.AreExecutionControlsEnabled);
                if (args.PropertyName == nameof(panel.AreExecutionControlsEnabled))
                    controls.Add(panel.AreExecutionControlsEnabled);
            };
            panel.ExecuteSearchCommand.CanExecuteChanged += (_, _) =>
                commands.Add(panel.ExecuteSearchCommand.CanExecute(null));

            using var restoreCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var gate = tab.DebugFilterMutationGate;
            Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Task<bool>? restore = null;
            try
            {
                tab.SetDashboardContentRestoring(true, waitForFilter: true);
                restore = tab.RestoreFilterSnapshotAsync(saved, restoreCancellation.Token);
                Assert.False(restore.IsCompleted);
                Assert.False(panel.AreExecutionControlsEnabled);
                Assert.False(panel.ExecuteSearchCommand.CanExecute(null));
                if (cancel)
                {
                    restoreCancellation.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restore.WaitAsync(TimeSpan.FromSeconds(5), ct));
                }
            }
            finally
            {
                gate.Release();
                if (restore != null)
                {
                    try
                    {
                        await WpfTestHost.DrainOwnedWorkAsync(restore);
                    }
                    catch (OperationCanceledException) when (restoreCancellation.IsCancellationRequested) { }
                }
            }

            if (cancel)
            {
                Assert.False(panel.AreExecutionControlsEnabled);
                await tab.ClearFilterAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            else
                Assert.True(await restore!);

            Assert.Same(tab, vm.SelectedTab);
            Assert.True(sibling.IsAwaitingByteFilter);
            Assert.True(panel.AreExecutionControlsEnabled);
            Assert.True(panel.ExecuteSearchCommand.CanExecute(null));
            Assert.Equal(new[] { false, true }, reasons);
            Assert.Equal(new[] { false, true }, controls);
            Assert.Equal(new[] { false, true }, commands);
        });

    private static async Task VerifyByteFiltersAsync(MainViewModel vm, LogTabViewModel tab, StubFileTailService tail, CancellationToken ct)
    {
        var filter = vm.FilterPanel;
        var expected = new[] { "row 012001", "row 012003", "row 012005" };
        filter.TargetMode = SearchFilterTargetMode.CurrentTab;
        filter.Query = "^row 01200[135]$|^candidate-filter-append$";
        filter.IsRegex = true;
        await filter.ApplyFilterCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(tab.IsFilterActive, filter.StatusText);
        Assert.Equal(expected, tab.VisibleLines.Select(row => row.Text));
        Assert.Equal(3, tab.ActiveByteFilterMap?.VisibleRows);

        Assert.True(tab.SelectByteRow(tab.VisibleLines[0], extend: false, toggle: false));
        Assert.True(tab.SelectByteRow(tab.VisibleLines[^1], extend: true, toggle: false));
        string? copied = null;
        await tab.CopySelectedLinesAsync(text => copied = text, ct);
        Assert.Equal(string.Join(Environment.NewLine, expected), copied);

        vm.SearchPanel.Query = "row 01200";
        vm.SearchPanel.TargetMode = SearchFilterTargetMode.CurrentTab;
        await vm.SearchPanel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(expected, Assert.Single(vm.SearchPanel.Results).Hits.Select(row => row.LineText));

        var beforeAppend = Assert.IsType<LogFilterSession.FilterSnapshot>(tab.CaptureActiveFilterSnapshot());
        vm.ActivateAdHocScope();
        Assert.False(tab.IsVisible);
        await File.AppendAllTextAsync(tab.FilePath, "hidden append\ncandidate-filter-append\n", ct);
        tail.RaiseLinesAppended(tab.FilePath);
        await WaitForStateAsync(tab, () => tab.ActiveByteFilterMap?.VisibleRows == 4, ct);
        Assert.False(tab.ShowViewportContent);
        Assert.Equal(expected, tab.VisibleLines.Select(row => row.Text));
        await vm.HandleDashboardGroupInvokedAsync(vm.Groups.Single()).WaitAsync(TimeSpan.FromSeconds(5), ct);
        vm.SelectedTab = tab;
        await WaitForStateAsync(tab, () => tab.ShowViewportContent && tab.VisibleLines.LastOrDefault()?.Text == "candidate-filter-append", ct);
        Assert.Equal(expected.Append("candidate-filter-append"), tab.VisibleLines.Select(row => row.Text));
        Assert.True(await tab.RestoreFilterSnapshotAsync(beforeAppend, ct));
        Assert.Equal(expected.Append("candidate-filter-append"), tab.VisibleLines.Select(row => row.Text));

        var saved = Assert.IsType<LogFilterSession.FilterSnapshot>(tab.CaptureActiveFilterSnapshot());
        filter.ExcludeMatches = true;
        await filter.ApplyFilterCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
        var inverted = Assert.IsType<ByteFilterMap>(tab.ActiveByteFilterMap);
        Assert.Equal(inverted.PhysicalRows - 4, inverted.VisibleRows);
        Assert.False(inverted.Includes(12_001));
        await filter.ClearFilterCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(tab.IsFilterActive);
        Assert.True(await tab.RestoreFilterSnapshotAsync(saved, ct));
        Assert.Equal(expected.Append("candidate-filter-append"), tab.VisibleLines.Select(row => row.Text));
        await tab.ClearFilterAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);

        tab.SetDashboardContentRestoring(true, waitForFilter: true);
        Assert.False(tab.ShowViewportContent);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tab.RestoreFilterSnapshotAsync(saved, new CancellationToken(canceled: true)));
        Assert.False(tab.ShowViewportContent);
        await filter.ClearFilterCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(tab.IsAwaitingByteFilter);
        Assert.True(tab.ShowViewportContent);
        Assert.False(tab.IsFilterActive);
    }

    private static async Task VerifyLiveByteSearchAsync(MainViewModel vm, LogTabViewModel tab, StubFileTailService tail, CancellationToken ct)
    {
        vm.SelectedTab = tab;
        var panel = vm.SearchPanel;
        panel.SearchDataMode = SearchDataMode.Tail;
        panel.Query = "000$";
        panel.IsRegex = true;
        await panel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Empty(panel.Results);

        var startingSize = tab.FileSizeBytes!.Value;
        await File.AppendAllTextAsync(tab.FilePath, "new-000", ct);
        tail.RaiseLinesAppended(tab.FilePath);
        await WaitForStateAsync(panel, () => ContainsOnly("new-000"), ct);
        var first = Assert.Single(Assert.Single(panel.Results).Hits);
        Assert.Equal(0, first.LineNumber);
        Assert.Equal(startingSize, first.SourceBounds?.Start);

        await File.AppendAllTextAsync(tab.FilePath, "-extended\r\nnext-000", ct);
        tail.RaiseLinesAppended(tab.FilePath);
        await WaitForStateAsync(panel, () => ContainsOnly("next-000"), ct);
        var next = Assert.Single(Assert.Single(panel.Results).Hits);
        Assert.True(next.SourceBounds?.Start > first.SourceBounds?.Start);

        bool ContainsOnly(string text) => panel.Results.Count == 1 && panel.Results[0].HitCount == 1 &&
            panel.Results[0].Hits[0].LineText == text;
    }

    private static async Task VerifyByteMonitorHandoffAsync(MainViewModel vm, LogTabViewModel tab, StubFileTailService tail, CancellationToken ct)
    {
        var panel = vm.SearchPanel;
        panel.SearchDataMode = SearchDataMode.DiskSnapshot;
        await panel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(panel.IsMonitorNewMatchesVisible);
        var hits = Assert.Single(panel.Results);
        Assert.Equal("next-000", hits.Hits[^1].LineText);
        var firstMatchCount = hits.HitCount;

        var append = "-extended\r\ncatchup-000";
        var newSize = tab.FileSizeBytes + append.Length;
        await File.AppendAllTextAsync(tab.FilePath, append, ct);
        tail.RaiseLinesAppended(tab.FilePath);
        await WaitForStateAsync(tab, () => tab.FileSizeBytes == newSize, ct);
        panel.StartMonitoringNewMatchesCommand.Execute(null);
        Assert.True(panel.IsMonitorNewMatchesChecked);
        await WaitForStateAsync(panel, () => hits.HitCount == firstMatchCount && hits.Hits[^1].LineText == "catchup-000", ct);
        Assert.DoesNotContain(hits.Hits, hit => hit.LineText == "next-000");
        Assert.Equal(24_003, hits.Hits[^1].LineNumber);

        File.Move(tab.FilePath, tab.FilePath + ".old");
        await File.WriteAllTextAsync(tab.FilePath, "replacement-000\n", ct);
        tail.RaiseFileRotated(tab.FilePath);
        await WaitForStateAsync(panel, () => !panel.IsMonitorNewMatchesChecked, ct);
        Assert.Contains("continuity", panel.ResultsHeaderText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(hits.Hits, hit => hit.LineText == "replacement-000");
    }

    internal static async Task WaitForStateAsync(INotifyPropertyChanged source, Func<bool> ready, CancellationToken ct)
    {
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (ready())
                observed.TrySetResult();
        }
        source.PropertyChanged += OnChanged;
        try
        {
            if (!ready())
                await observed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            source.PropertyChanged -= OnChanged;
        }
    }

    private sealed class RecordingClipboard : IClipboardService
    {
        internal string? Text { get; private set; }

        public void SetText(string text) => Text = text;
    }
}
