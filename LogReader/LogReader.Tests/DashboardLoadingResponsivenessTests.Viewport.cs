namespace LogReader.Tests;

using System.ComponentModel;
using System.IO;
using LogReader.App.ViewModels;
using LogReader.Core.Models;

public sealed partial class DashboardLoadingResponsivenessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ClosingAnUnfinishedAdHocReopenPreservesRecentState(bool filtered)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(adHoc: true);
            var vm = fixture.ViewModel;
            var timeout = TimeSpan.FromSeconds(5);
            vm.GlobalAutoScrollEnabled = false;
            fixture.Reader.Release();
            await vm.OpenFilePathAsync(fixture.LargePath).WaitAsync(timeout);
            var original = Assert.Single(vm.Tabs);
            Assert.False(original.IsPinned);
            var filterMatchCount = original.ViewportLineCount + 120;
            if (filtered)
                await original.ApplyFilterAsync(Enumerable.Range(1, filterMatchCount).ToArray(), "Filtered")
                    .WaitAsync(timeout);
            Assert.True(await original.LoadViewportAsync(60, original.ViewportLineCount).WaitAsync(timeout));
            Assert.Equal(60, original.ViewportStartLine);
            await vm.CloseTabCommand.ExecuteAsync(original).WaitAsync(timeout);
            await original.ActiveSession.ResetLineIndexAsync().WaitAsync(timeout);

            fixture.Reader.ResetGate();
            var interrupted = vm.OpenFilePathAsync(fixture.LargePath);
            var reopen = Task.CompletedTask;
            try
            {
                await fixture.Reader.Started.Task.WaitAsync(timeout);
                var placeholder = Assert.Single(vm.Tabs);
                Assert.False(interrupted.IsCompleted);
                Assert.False(placeholder.IsIndexReady);
                Assert.False(placeholder.IsPinned);
                vm.TogglePinTab(placeholder);
                Assert.True(placeholder.IsPinned);
                await vm.CloseTabCommand.ExecuteAsync(placeholder).WaitAsync(timeout);
                Assert.Empty(vm.Tabs);
                fixture.Reader.Release();
                await interrupted.WaitAsync(timeout);
                reopen = vm.OpenFilePathAsync(fixture.LargePath);
                await reopen.WaitAsync(timeout);
                var reopened = Assert.Single(vm.Tabs);
                Assert.True(reopened.IsIndexReady);
                Assert.True(reopened.IsPinned);
                Assert.Equal(filtered, reopened.IsFilterActive);
                Assert.Equal(filtered ? filterMatchCount : 0, reopened.FilteredLineCount);
                if (filtered)
                    Assert.Equal("Filtered", reopened.ActiveFilterStatusText);
                Assert.Equal(60, reopened.ViewportStartLine);
            }
            finally
            {
                fixture.Reader.Release();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(interrupted, reopen));
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AdHocAlias_ResolvesTheOpenedTabForNavigationAndRetry(bool retryAfterFailure)
        => WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(adHoc: true);
            var timeout = TimeSpan.FromSeconds(5);
            var vm = fixture.ViewModel;
            var alias = Path.Combine(Path.GetDirectoryName(fixture.LargePath)!, "sub", "..", Path.GetFileName(fixture.LargePath));
            fixture.Reader.Release();
            if (retryAfterFailure)
            {
                fixture.Reader.IndexAdvanceFailure = new IOException("The first read failed.");
                await vm.OpenFilePathAsync(fixture.LargePath).WaitAsync(timeout);
                var failed = Assert.Single(vm.Tabs);
                Assert.True(failed.HasLoadError);
                fixture.Reader.IndexAdvanceFailure = null;
                await vm.OpenFilePathAsync(alias, reloadIfLoadError: true).WaitAsync(timeout);
                Assert.Same(failed, Assert.Single(vm.Tabs));
                Assert.True(failed.IsIndexReady);
            }
            else
            {
                await vm.NavigateToLineAsync(alias, 17, disableAutoScroll: true).WaitAsync(timeout);
                var tab = Assert.Single(vm.Tabs);
                Assert.Same(tab, vm.SelectedTab);
                Assert.Equal(fixture.LargePath, tab.FilePath);
                Assert.Equal(17, tab.NavigateToLineNumber);
            }
        });

    [Fact]
    public Task AdHocReopen_IgnoresALateViewportFailureFromTheClosedTab()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(adHoc: true);
            var vm = fixture.ViewModel;
            var oldReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOldRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Reader.BeforeViewportReadAsync = async read =>
            {
                if (read != 1)
                    return;
                oldReadStarted.TrySetResult();
                await releaseOldRead.Task;
                throw new UnauthorizedAccessException("The closed tab's viewport read failed.");
            };
            fixture.Reader.Release();
            var first = vm.OpenFilePathAsync(fixture.LargePath);
            var second = Task.CompletedTask;
            try
            {
                var timeout = TimeSpan.FromSeconds(5);
                await oldReadStarted.Task.WaitAsync(timeout);
                var closedTab = Assert.Single(vm.Tabs);
                Assert.False(first.IsCompleted);
                await vm.CloseTabCommand.ExecuteAsync(closedTab).WaitAsync(timeout);
                second = vm.OpenFilePathAsync(fixture.LargePath);
                var replacement = await WaitForTabAsync(vm, tab => !ReferenceEquals(tab, closedTab));
                Assert.Same(closedTab.ActiveSession, replacement.ActiveSession);
                var publishedFailure = false;
                replacement.PropertyChanged += (_, change) =>
                {
                    if (change.PropertyName == nameof(replacement.HasLoadError) && replacement.HasLoadError)
                        publishedFailure = true;
                };

                releaseOldRead.TrySetResult();
                await Task.WhenAll(first, second).WaitAsync(timeout);
                Assert.False(publishedFailure);
                Assert.False(replacement.HasLoadError);
                Assert.True(replacement.IsIndexReady);
                Assert.Null(replacement.ActiveSession.LastErrorMessage);
            }
            finally
            {
                releaseOldRead.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(first, second));
            }
        });

    [Fact]
    public Task AdHocEncodingReload_TransfersThePreviewPositionAndSelectedLines()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(adHoc: true);
            var vm = fixture.ViewModel;
            vm.GlobalAutoScrollEnabled = false;
            fixture.Reader.Release();
            await vm.OpenFilePathAsync(fixture.LargePath);
            var tab = Assert.Single(vm.Tabs);
            Assert.True(tab.IsIndexReady);
            fixture.Reader.ResetGate();

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(tab.IsIndexReady) && tab.IsIndexReady)
                    ready.TrySetResult();
            }

            tab.PropertyChanged += Changed;
            try
            {
                tab.Encoding = FileEncoding.Ansi;
                await fixture.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await WaitForPreviewAsync(tab);
                tab.RememberPreviewPosition(tab.PreviewLines[20].ByteOffset, [tab.PreviewLines[22].ByteOffset]);
                fixture.Reader.Release();
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(11820, tab.ViewportStartLine);
                Assert.Contains(11823, tab.SelectedLineNumbers);
                Assert.Empty(tab.PreviewLines);
            }
            finally
            {
                fixture.Reader.Release();
                tab.PropertyChanged -= Changed;
            }
        });

    [Fact]
    public Task AdHocReopen_IgnoresALateReadFailureFromTheClosedTab()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(adHoc: true);
            var vm = fixture.ViewModel;
            var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var newStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseNew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Reader.BeforeIndexAdvanceAsync = async (attempt, ct) =>
            {
                if (attempt == 1)
                {
                    oldStarted.TrySetResult();
                    await releaseOld.Task;
                    throw new IOException("The closed tab's read failed.");
                }

                newStarted.TrySetResult();
                await releaseNew.Task.WaitAsync(ct);
            };
            fixture.Reader.Release();
            var first = vm.OpenFilePathAsync(fixture.LargePath);
            var second = Task.CompletedTask;
            try
            {
                var timeout = TimeSpan.FromSeconds(5);
                await oldStarted.Task.WaitAsync(timeout);
                var loading = Assert.Single(vm.Tabs);
                var session = loading.ActiveSession;
                await vm.CloseTabCommand.ExecuteAsync(loading).WaitAsync(timeout);
                second = vm.OpenFilePathAsync(fixture.LargePath);
                await newStarted.Task.WaitAsync(timeout);

                var replacement = Assert.Single(vm.Tabs);
                Assert.Same(session, replacement.ActiveSession);
                Assert.False(replacement.IsIndexReady);
                releaseOld.TrySetResult();
                await first.WaitAsync(timeout);
                Assert.False(replacement.HasLoadError);
                Assert.True(replacement.IsLoading);

                releaseNew.TrySetResult();
                await second.WaitAsync(timeout);
                Assert.Same(replacement, vm.SelectedTab);
                Assert.True(replacement.IsIndexReady);
                Assert.Null(replacement.ActiveSession.LastErrorMessage);
            }
            finally
            {
                releaseOld.TrySetResult();
                releaseNew.TrySetResult();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(first, second));
            }
        });

    [Fact]
    public Task AdHocEncodingReload_AllowsAnotherEncodingAfterAReadFailure()
        => WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync(adHoc: true);
            var vm = fixture.ViewModel;
            fixture.Reader.Release();
            await vm.OpenFilePathAsync(fixture.LargePath);
            var tab = Assert.Single(vm.Tabs);
            fixture.Reader.ResetGate();

            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(tab.CanChangeEncoding) && tab.HasLoadError && tab.CanChangeEncoding)
                    failed.TrySetResult();
                if (args.PropertyName == nameof(tab.IsIndexReady) && tab.IsIndexReady && tab.Encoding == FileEncoding.Utf8)
                    recovered.TrySetResult();
            }

            tab.PropertyChanged += Changed;
            try
            {
                fixture.Reader.IndexAdvanceFailure = new IOException("Synthetic reload failure");
                tab.Encoding = FileEncoding.Ansi;
                await fixture.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                fixture.Reader.Release();
                await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(tab.ShowIndexedContent);

                fixture.Reader.IndexAdvanceFailure = null;
                tab.Encoding = FileEncoding.Utf8;
                await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(tab.HasLoadError);
                Assert.True(tab.CanChangeEncoding);
            }
            finally
            {
                fixture.Reader.Release();
                tab.PropertyChanged -= Changed;
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HiddenIndexCompletion_PreservesInitialTailOrManualPreviewPosition(bool rememberPreview)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            await using var fixture = await CreateAsync();
            var vm = fixture.ViewModel;
            vm.GlobalAutoScrollEnabled = false;
            await vm.AutoScrollSyncTask;
            var group = vm.Groups[0];
            var load = vm.HandleDashboardGroupInvokedAsync(group);
            await fixture.Reader.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var tab = vm.SelectedTab!;
            long? anchor = null;
            if (rememberPreview)
            {
                await WaitForPreviewAsync(tab);
                anchor = tab.PreviewLines[20].ByteOffset;
                tab.RememberPreviewPosition(anchor, [tab.PreviewLines[22].ByteOffset]);
            }
            await vm.HandleDashboardGroupInvokedAsync(vm.Groups[1]).WaitAsync(TimeSpan.FromSeconds(5));
            var selected = vm.SelectedTab;
            var reads = fixture.Reader.ViewportReadCounts.GetValueOrDefault(fixture.LargePath);
            fixture.Reader.Release();
            await load.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(tab.IsIndexReady);
            Assert.Same(selected, vm.SelectedTab);
            Assert.Empty(tab.VisibleLines);
            Assert.Equal(reads, fixture.Reader.ViewportReadCounts.GetValueOrDefault(fixture.LargePath));
            var index = tab.ActiveSession.DebugLineIndex!;
            var expectedStart = anchor is { } offset
                ? Enumerable.Range(0, index.LineCount).Single(i => index.LineOffsets[i] == offset)
                : tab.MaxScrollPosition;
            Assert.Equal(expectedStart, tab.ViewportStartLine);
            Assert.Equal(expectedStart, tab.ScrollPosition);
            await vm.HandleDashboardGroupInvokedAsync(group).WaitAsync(TimeSpan.FromSeconds(5));
            await WaitForVisibleLinesAsync(tab);
            Assert.Equal(expectedStart, tab.ViewportStartLine);
            Assert.Equal($"row {expectedStart}", tab.VisibleLines[0].Text);
            if (rememberPreview)
                Assert.Contains(expectedStart + 3, tab.SelectedLineNumbers);
            await tab.LoadViewportAsync(10, tab.ViewportLineCount);
            await vm.HandleDashboardGroupInvokedAsync(vm.Groups[1]);
            await vm.HandleDashboardGroupInvokedAsync(group);
            await WaitForVisibleLinesAsync(tab);
            Assert.Equal(10, tab.ViewportStartLine);
            Assert.Equal("row 10", tab.VisibleLines[0].Text);
        });
    }
}
