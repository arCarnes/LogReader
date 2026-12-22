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
public sealed class ByteFileSessionTests
{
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

    private static async Task WaitForStateAsync(INotifyPropertyChanged source, Func<bool> ready, CancellationToken ct)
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
