using LogReader.App.Controls;
using LogReader.App.Views;
using LogReader.App.ViewModels;
using LogReader.Core;
using LogReader.Core.Models;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Data;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LogReader.Tests;

public class LogViewportViewTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public Task TailReadKeepsPaneVisibleOnlyForAppends(bool autoScroll, bool replacement)
    {
        var tail = new StubFileTailService();
        var content = string.Concat(Enumerable.Range(1, 20_000).Select(i => $"row {i:D5}\n"));
        return ByteFileSessionTests.WithByteTabAsync(content, async (vm, tab, ct) =>
        {
            vm.GlobalAutoScrollEnabled = autoScroll;
            await vm.AutoScrollSyncTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var view = new LogViewportView { DataContext = vm };
            var window = new Window { Content = view, Width = 640, Height = 320 };
            var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();
                await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (!autoScroll)
                    await tab.RequestScrollTo(tab.ScrollBarMaximum).WaitAsync(TimeSpan.FromSeconds(5), ct);
                await WpfTestHost.FlushAsync();

                var list = Assert.IsType<ListBox>(FindDescendant<ListBox>(view, "LogListBox"));
                Assert.True(list.IsVisible);
                var hidden = false;
                list.IsVisibleChanged += (_, _) => hidden |= !list.IsVisible;
                Assert.Equal("row 20000", tab.VisibleLines[^1].Text);
                var rows = tab.VisibleLines.ToArray();
                var session = tab.ActiveSession;
                var previous = session.ReadableSnapshot;
                using var diagnostics = new BaselineIoDiagnostics([tab.FilePath])
                {
                    OnBytePayloadReadIssued = () =>
                    {
                        if (session.ReadableSnapshot == previous)
                            return ValueTask.CompletedTask;
                        readStarted.TrySetResult();
                        return new ValueTask(releaseRead.Task);
                    }
                };

                if (replacement)
                {
                    await System.IO.File.WriteAllTextAsync(tab.FilePath, content + "replacement\n", ct);
                    tail.RaiseFileRotated(tab.FilePath);
                }
                else
                {
                    await System.IO.File.AppendAllTextAsync(tab.FilePath, "appended\n", ct);
                    tail.RaiseLinesAppended(tab.FilePath);
                }
                await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                await WpfTestHost.FlushAsync();
                Assert.Equal(!replacement, list.IsVisible);
                Assert.Equal(replacement, tab.IsWaitingForContent);
                if (replacement)
                    Assert.Empty(tab.VisibleLines);
                else
                    Assert.Equal(rows, tab.VisibleLines.ToArray());
                Assert.False(tab.SelectByteRow(rows[0], extend: false, toggle: false));

                releaseRead.TrySetResult();
                await ByteFileSessionTests.WaitForStateAsync(tab, () => tab.ShowViewportContent, ct);
                await WpfTestHost.FlushAsync();
                Assert.True(list.IsVisible);
                Assert.Equal(replacement, hidden);
                var expectedLastRow = replacement ? "replacement" : autoScroll ? "appended" : "row 20000";
                Assert.Equal(expectedLastRow, tab.VisibleLines[^1].Text);
                if (!autoScroll)
                    Assert.Equal(rows[0].Text, tab.VisibleLines[0].Text);
            }
            finally
            {
                releaseRead.TrySetResult();
                window.Close();
            }
        }, tailService: tail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ByteKeyboardSelectionCrossesDisjointWindows(bool filtered)
    {
        var first = "match first " + new string('a', filtered ? 600 * 1024 : 0);
        var second = "match second " + new string('b', filtered ? 600 * 1024 : 0);
        var content = filtered ? $"{first}\nhidden\n{second}\n" : $"{first}\n{second}\n";
        return ByteFileSessionTests.WithByteTabAsync(content, async (vm, tab, ct) =>
        {
            if (filtered)
            {
                vm.FilterPanel.Query = "match";
                vm.FilterPanel.TargetMode = SearchFilterTargetMode.CurrentTab;
                await vm.FilterPanel.ApplyFilterCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.True(tab.IsFilterActive);
            }
            else
            {
                tab.UpdateViewportLineCount(1);
                await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            Assert.True(tab.SelectByteRow(Assert.Single(tab.VisibleLines), extend: false, toggle: false));
            await MoveAndCopyAsync(1, false, second, second);
            await MoveAndCopyAsync(-1, false, first, first);
            var both = first + Environment.NewLine + second;
            await MoveAndCopyAsync(1, true, second, both);
            await MoveAndCopyAsync(-1, true, first, first);
            await MoveAndCopyAsync(1, false, second, second);
            await MoveAndCopyAsync(-1, true, first, both);

            async Task MoveAndCopyAsync(int delta, bool extend, string caret, string expected)
            {
                await tab.MoveByteSelectionAsync(delta, extend, additive: false).WaitAsync(TimeSpan.FromSeconds(5), ct);
                var row = Assert.Single(tab.VisibleLines);
                Assert.Equal(caret, row.Text);
                Assert.True(tab.IsByteRowSelected(row));
                string? copied = null;
                await tab.CopySelectedLinesAsync(text => copied = text, ct);
                Assert.Equal(expected, copied);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ByteKeyboardMovesThroughOversizedRowInOneRowWindow(bool interior)
    {
        const string before = "before";
        const string after = "after";
        var oversized = new string('x', 3 * 1024 * 1024);
        return ByteFileSessionTests.WithByteTabAsync($"{before}\n{oversized}\n{after}\n", async (_, tab, ct) =>
        {
            tab.UpdateViewportLineCount(1);
            await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            if (interior)
                await tab.RequestScrollTo(tab.ScrollBarMaximum / 2).WaitAsync(TimeSpan.FromSeconds(5), ct);
            else
                await tab.RequestScrollBy(1).WaitAsync(TimeSpan.FromSeconds(5), ct);

            var start = Assert.Single(tab.VisibleLines);
            var fragment = Assert.IsType<ByteWindowFragment>(start.SourceFragment);
            Assert.Equal(interior, fragment.ContinuesBefore);
            await tab.SelectByteRowAsync(start, extend: false, toggle: false).WaitAsync(TimeSpan.FromSeconds(5), ct);
            await MoveAsync(1, true);
            var forward = Assert.IsType<ByteWindowFragment>(Assert.Single(tab.VisibleLines).SourceFragment);
            Assert.True(forward.Start > fragment.Start);
            await AssertCopyAsync(oversized);
            await MoveAsync(-1, true);
            var back = Assert.IsType<ByteWindowFragment>(Assert.Single(tab.VisibleLines).SourceFragment);
            Assert.True(back.Start < forward.Start);
            await AssertCopyAsync(oversized);

            for (var step = 0; step < 64 && tab.VisibleLines[0].SourceFragment != null; step++)
                await MoveAsync(-1, true);
            Assert.Equal(before, Assert.Single(tab.VisibleLines).Text);
            await AssertCopyAsync(before + Environment.NewLine + oversized);

            for (var step = 0; step < 64 && tab.VisibleLines[0].Text != after; step++)
                await MoveAsync(1, true);
            Assert.Equal(after, Assert.Single(tab.VisibleLines).Text);
            await AssertCopyAsync(oversized + Environment.NewLine + after);

            async Task MoveAsync(int delta, bool extend)
            {
                await tab.MoveByteSelectionAsync(delta, extend, additive: false).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.True(tab.IsByteRowSelected(Assert.Single(tab.VisibleLines)));
            }

            async Task AssertCopyAsync(string expected)
            {
                string? copied = null;
                await tab.CopySelectedLinesAsync(text => copied = text, ct);
                Assert.Equal(expected, copied);
            }
        });
    }

    [Fact]
    public Task ByteViewportUsesSourceBoundsForMouseKeyboardAndCopyAcrossResize()
        => ByteFileSessionTests.WithByteTabAsync(
            string.Concat(Enumerable.Range(1, 1_000).Select(number => $"row {number:D4}\n")), async (vm, tab, ct) =>
            {
                string? clipboard = null;
                var viewport = new LogViewportView(text => clipboard = text) { DataContext = vm };
                var window = new Window { Content = viewport, Width = 640, Height = 320 };
                try
                {
                    WpfTestHost.ShowHidden(window);
                    await WpfTestHost.FlushAsync();
                    await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                    await tab.RequestScrollTo(tab.ScrollBarMaximum / 2).WaitAsync(TimeSpan.FromSeconds(5), ct);
                    await WpfTestHost.FlushAsync();
                    var list = Assert.IsType<ListBox>(FindDescendant<ListBox>(viewport, "LogListBox"));
                    var selected = tab.VisibleLines[0];
                    var bounds = Assert.IsType<ByteLineBounds>(selected.SourceBounds);
                    Assert.Null(selected.DisplayLineNumber);
                    var container = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(selected));
                    container.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    {
                        RoutedEvent = Mouse.PreviewMouseDownEvent
                    });
                    Assert.True(tab.IsByteRowSelected(selected));

                    var next = tab.VisibleLines[1];
                    list.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(list), 0, Key.Down)
                    {
                        RoutedEvent = Keyboard.PreviewKeyDownEvent
                    });
                    Assert.True(tab.IsByteRowSelected(next));
                    Assert.False(tab.IsByteRowSelected(selected));
                    Assert.Equal(bounds.NextStart, next.SourceBounds?.Start);
                    Assert.Null(next.DisplayLineNumber);

                    var initialCapacity = tab.ViewportLineCount;
                    window.Height = 480;
                    window.UpdateLayout();
                    await WpfTestHost.FlushAsync();
                    await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                    Assert.True(tab.ViewportLineCount > initialCapacity);
                    Assert.Equal(bounds, tab.VisibleLines[0].SourceBounds);
                    await viewport.CopySelectedLinesAsync(list).WaitAsync(TimeSpan.FromSeconds(5), ct);
                    Assert.Equal(next.Text, clipboard);

                    list.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
                    {
                        RoutedEvent = Mouse.PreviewMouseWheelEvent
                    });
                    await ByteFileSessionTests.WaitForStateAsync(tab, () => tab.VisibleLines[0].SourceBounds?.Start < bounds.Start, ct);
                    Assert.Contains(tab.VisibleLines, row => row.SourceBounds == next.SourceBounds && tab.IsByteRowSelected(row));

                    var source = tab.ActiveSession;
                    tab.Encoding = FileEncoding.Ansi;
                    await ByteFileSessionTests.WaitForStateAsync(tab, () => tab.ShowViewportContent &&
                        tab.ActiveSession.ReadableSnapshot?.Encoding == FileEncoding.Ansi, ct);
                    Assert.NotSame(source, tab.ActiveSession);
                    Assert.False(tab.HasCopyableSelection);
                }
                finally { window.Close(); }
            });

    [Fact]
    public async Task ViewportRendersLogTextWithoutLineNumberGutter()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var service = new LogReader.App.Services.WpfLogAppearanceService();
            service.Apply(new AppSettings());
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(), new StubLogGroupRepository(), new StubSettingsRepository(),
                new StubLogReaderService(), new StubSearchService(), new StubFileTailService(),
                new StubEncodingDetectionService(), enableLifecycleTimer: false);
            var tab = CreateTab("line-number-visibility");
            await tab.LoadAsync();
            viewModel.Tabs.Add(tab);
            viewModel.SelectedTab = tab;
            var viewport = new LogViewportView { DataContext = viewModel };
            var window = new Window { Style = new Style(typeof(Window)), Content = viewport, Width = 640, Height = 320 };
            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();
                var listBox = Assert.IsType<ListBox>(FindDescendant<ListBox>(viewport, "LogListBox"));
                var row = Assert.IsType<LogLineViewModel>(listBox.Items[0]);
                Assert.NotNull(row.DisplayLineNumber);
                var container = Assert.IsType<ListBoxItem>(listBox.ItemContainerGenerator.ContainerFromItem(row));
                var panel = Assert.IsType<LogLinePanel>(FindDescendant<LogLinePanel>(container));
                var text = Assert.IsType<TextBlock>(Assert.Single(panel.Children));
                Assert.Equal(row.Text, text.Text);
                Assert.Equal(0, text.TranslatePoint(new Point(), panel).X);
            }
            finally
            {
                window.Close();
                service.Apply(new AppSettings());
            }
        });
    }

    [Theory]
    [InlineData(Orientation.Vertical)]
    [InlineData(Orientation.Horizontal)]
    public void ViewportScrollBars_UseLargerMinimumWithoutChangingTrackNavigation(Orientation orientation)
    {
        WpfTestHost.Run(() =>
        {
            var view = new LogViewportView();
            var scrollBar = new ScrollBar
            {
                Orientation = orientation,
                Style = (Style)view.FindResource(typeof(ScrollBar)),
                Minimum = 0,
                Maximum = 1000,
                ViewportSize = 0
            };
            scrollBar.ApplyTemplate();
            var track = Assert.IsType<Track>(scrollBar.Template.FindName("PART_Track", scrollBar));

            void Arrange(double length)
            {
                var size = orientation == Orientation.Vertical ? new Size(14, length) : new Size(length, 14);
                scrollBar.Measure(size);
                scrollBar.Arrange(new Rect(size));
                scrollBar.UpdateLayout();
            }

            double ThumbLength() => orientation == Orientation.Vertical ? track.Thumb.ActualHeight : track.Thumb.ActualWidth;
            double ThumbOffset()
            {
                var origin = track.Thumb.TranslatePoint(new Point(), track);
                return orientation == Orientation.Vertical ? origin.Y : origin.X;
            }

            Arrange(328);
            Assert.Equal(20, ThumbLength(), 3);
            Assert.Equal(0, ThumbOffset(), 3);

            scrollBar.Value = scrollBar.Maximum;
            Arrange(328);
            Assert.Equal(280, ThumbOffset(), 3);

            scrollBar.Value = 0;
            Arrange(328);
            track.Thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            track.Thumb.RaiseEvent(new DragDeltaEventArgs(
                orientation == Orientation.Horizontal ? 30 : 0,
                orientation == Orientation.Vertical ? 30 : 0) { RoutedEvent = Thumb.DragDeltaEvent });
            track.Thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            Assert.InRange(scrollBar.Value, 1, scrollBar.Maximum - 1);

            scrollBar.ViewportSize = 1000;
            Arrange(328);
            Assert.Equal(150, ThumbLength(), 3);

            scrollBar.ViewportSize = 0;
            scrollBar.Value = 0;
            Arrange(68);
            Assert.Equal(Visibility.Visible, track.Visibility);
            Assert.Equal(20, ThumbLength(), 3);
            scrollBar.Value = scrollBar.Maximum;
            Arrange(68);
            Assert.Equal(20, ThumbOffset(), 3);
        });
    }

    [Fact]
    public async Task ViewportScrollBars_UseLiveAppearanceColors()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var service = new LogReader.App.Services.WpfLogAppearanceService();
            service.Apply(new AppSettings());
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(),
                new StubLogGroupRepository(),
                new StubSettingsRepository(),
                new StubLogReaderService(),
                new StubSearchService(),
                new StubFileTailService(),
                new StubEncodingDetectionService(),
                enableLifecycleTimer: false);
            var tab = CreateTab("appearance-scrollbar");
            await tab.LoadAsync();
            viewModel.Tabs.Add(tab);
            viewModel.SelectedTab = tab;
            var viewport = new LogViewportView { DataContext = viewModel };
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = viewport,
                Width = 640,
                Height = 320
            };
            WpfTestHost.ShowHidden(window);
            await WpfTestHost.FlushAsync();

            var vertical = Assert.IsType<ScrollBar>(FindDescendant<ScrollBar>(viewport, "VerticalScrollBar"));
            var horizontal = Assert.IsType<ScrollBar>(FindScrollBar(viewport, Orientation.Horizontal));
            var logList = Assert.IsType<ListBox>(FindDescendant<ListBox>(viewport, "LogListBox"));
            Assert.Equal(Orientation.Vertical, vertical.Orientation);
            Assert.Equal(Orientation.Horizontal, horizontal.Orientation);
            Assert.Equal(Color.FromRgb(0xFC, 0xFD, 0xFE), Assert.IsType<SolidColorBrush>(logList.Background).Color);

            service.Apply(new AppSettings { Theme = AppTheme.EasyReading });
            await WpfTestHost.FlushAsync();
            Assert.Equal(Color.FromRgb(0xF4, 0xF6, 0xF8), Assert.IsType<SolidColorBrush>(logList.Background).Color);

            service.Apply(new AppSettings { IsDarkMode = true });
            await WpfTestHost.FlushAsync();
            Assert.Equal(Color.FromRgb(0x11, 0x18, 0x20), Assert.IsType<SolidColorBrush>(logList.Background).Color);
            foreach (var scrollBar in new[] { vertical, horizontal })
            {
                var track = Assert.IsType<Track>(scrollBar.Template.FindName("PART_Track", scrollBar));
                var thumbSurface = Assert.IsType<Border>(FindDescendant<Border>(track.Thumb));
                Assert.Equal(Color.FromRgb(0x53, 0x67, 0x79), Assert.IsType<SolidColorBrush>(thumbSurface.Background).Color);
            }

            service.Apply(new AppSettings());
            await WpfTestHost.FlushAsync();
            Assert.Equal(Color.FromRgb(0xFC, 0xFD, 0xFE), Assert.IsType<SolidColorBrush>(logList.Background).Color);
            foreach (var scrollBar in new[] { vertical, horizontal })
            {
                var thumbSurface = Assert.IsType<Border>(FindDescendant<Border>(Assert.IsType<Track>(scrollBar.Template.FindName("PART_Track", scrollBar)).Thumb));
                Assert.Equal(Color.FromRgb(0xAE, 0xBE, 0xCB), Assert.IsType<SolidColorBrush>(thumbSurface.Background).Color);
            }
            window.Close();
        });
    }

    [Fact]
    public Task LoadError_ShowsLongPathOnceWithFullMessageInToolTip()
        => WpfTestHost.RunAsync(async ct =>
        {
            using var vm = TestMainViewModelFactory.Create(new StubLogFileRepository(), new StubLogGroupRepository(),
                new StubSettingsRepository(), new StubLogReaderService(), new StubSearchService(),
                new StubFileTailService(), new StubEncodingDetectionService(), enableLifecycleTimer: false);
            var tab = CreateTab(new string('x', 140));
            vm.Tabs.Add(tab);
            vm.SelectedTab = tab;
            var view = new LogViewportView { DataContext = vm };
            var window = new Window { Content = view, Width = 640, Height = 320, ShowInTaskbar = false };
            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();
                var path = Assert.IsType<TextBlock>(FindDescendant<TextBlock>(view, "StatusFilePathText"));
                Assert.Equal(tab.FilePath, path.Text);
                Assert.Equal(tab.FilePath, path.ToolTip);

                await tab.SetDashboardLoadFailureAsync($"Could not find '{tab.FilePath}'.", ct);
                await WpfTestHost.FlushAsync();
                var status = Assert.IsType<TextBlock>(FindDescendant<TextBlock>(view, "StatusMessageText"));
                Assert.Equal($"Error: Could not find '{tab.FilePath}'.", status.Text);
                Assert.Equal(status.Text, status.ToolTip);
                Assert.Equal(TextTrimming.CharacterEllipsis, status.TextTrimming);
                Assert.InRange(status.ActualWidth, 1, view.ActualWidth);
                Assert.Empty(path.Text);

                await tab.SetDashboardLoadFailureAsync("Access denied.", ct);
                await WpfTestHost.FlushAsync();
                Assert.Equal(tab.FilePath, path.Text);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public async Task EmptyWorkspace_HidesTabContentUntilATabIsSelected()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(),
                new StubLogGroupRepository(),
                new StubSettingsRepository(),
                new StubLogReaderService(),
                new StubSearchService(),
                new StubFileTailService(),
                new StubEncodingDetectionService(),
                enableLifecycleTimer: false);
            var tailService = new StubFileTailService();
            var tab = new LogTabViewModel(
                fileId: Guid.NewGuid().ToString("N"),
                filePath: @"C:\test\selected.log",
                logReader: new StubLogReaderService(),
                tailService: tailService,
                encodingDetectionService: new StubEncodingDetectionService(),
                settings: new AppSettings());
            var view = new LogViewportView { DataContext = viewModel };
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = view,
                Width = 640,
                Height = 320,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow
            };

            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();

                var tabContentHost = Assert.IsType<ContentControl>(view.FindName("TabContentHost"));
                var emptyState = Assert.IsType<TextBlock>(view.FindName("EmptyStateTextBlock"));
                Assert.Null(viewModel.SelectedTab);
                Assert.Equal(Visibility.Collapsed, tabContentHost.Visibility);
                Assert.Equal(Visibility.Visible, emptyState.Visibility);

                viewModel.Tabs.Add(tab);
                viewModel.SelectedTab = tab;
                await WpfTestHost.FlushAsync();

                Assert.Equal(Visibility.Visible, tabContentHost.Visibility);
                Assert.Equal(Visibility.Collapsed, emptyState.Visibility);
                var missingWarning = FindDescendant<TextBlock>(view, "FileMissingWarningText");
                Assert.NotNull(missingWarning);
                Assert.Equal(Visibility.Collapsed, missingWarning!.Visibility);

                tailService.RaiseFileAvailabilityChanged(tab.FilePath, isAvailable: false, sequence: 1);
                await WaitForAsync(() => tab.IsFileMissing);
                await WpfTestHost.FlushAsync();

                Assert.Equal(Visibility.Visible, missingWarning.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(nameof(MainViewModel.SelectedTab))]
    [InlineData(nameof(MainViewModel.ViewportRefreshVersion))]
    public void ShouldRefreshViewportForPropertyChange_ReturnsTrueForViewportRefreshTriggers(string propertyName)
    {
        Assert.True(LogViewportView.ShouldRefreshViewportForPropertyChange(propertyName));
    }

    [Fact]
    public void ShouldRefreshViewportForPropertyChange_ReturnsFalseForUnrelatedProperties()
    {
        Assert.False(LogViewportView.ShouldRefreshViewportForPropertyChange(nameof(MainViewModel.GlobalAutoScrollEnabled)));
        Assert.False(LogViewportView.ShouldRefreshViewportForPropertyChange(null));
    }

    [Fact]
    public void ShouldRefreshViewportForTabPropertyChange_ReturnsTrueForViewportRefreshToken()
    {
        Assert.True(LogViewportView.ShouldRefreshViewportForTabPropertyChange(nameof(LogTabViewModel.ViewportRefreshToken)));
        Assert.False(LogViewportView.ShouldRefreshViewportForTabPropertyChange(nameof(LogTabViewModel.NavigateToLineNumber)));
        Assert.False(LogViewportView.ShouldRefreshViewportForTabPropertyChange(null));
    }

    [Fact]
    public void ShouldApplyPendingLineSelection_ReturnsTrueOnlyForMatchingSelectedTabAndLine()
    {
        var tab = CreateTab("selected");
        var pending = new LogViewportView.PendingLineSelection(tab.TabInstanceId, 42);

        tab.NavigateToLineNumber = 42;
        Assert.True(LogViewportView.ShouldApplyPendingLineSelection(pending, tab, tab.NavigateToLineNumber));

        Assert.False(LogViewportView.ShouldApplyPendingLineSelection(null, tab, tab.NavigateToLineNumber));
        Assert.False(LogViewportView.ShouldApplyPendingLineSelection(pending, null, 42));
        Assert.False(LogViewportView.ShouldApplyPendingLineSelection(pending, CreateTab("other"), 42));
        Assert.False(LogViewportView.ShouldApplyPendingLineSelection(pending, tab, 41));
    }

    [Fact]
    public void TryCalculateViewportLineCount_ReturnsNullUntilARealRowHeightIsAvailable()
    {
        Assert.Null(LogViewportView.TryCalculateViewportLineCount(0, 18));
        Assert.Null(LogViewportView.TryCalculateViewportLineCount(320, null));
        Assert.Null(LogViewportView.TryCalculateViewportLineCount(320, 0));
        Assert.Equal(20, LogViewportView.TryCalculateViewportLineCount(320, 16));
    }

    [Fact]
    public void ResolveViewportHeightForLineCount_UsesContentViewportHeightWhenAvailable()
    {
        Assert.Equal(304, LogViewportView.ResolveViewportHeightForLineCount(320, 304));
        Assert.Equal(19, LogViewportView.TryCalculateViewportLineCount(
            LogViewportView.ResolveViewportHeightForLineCount(320, 304),
            16));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ResolveViewportHeightForLineCount_FallsBackToListBoxHeightWhenContentViewportHeightIsUnavailable(double? contentViewportHeight)
    {
        Assert.Equal(320, LogViewportView.ResolveViewportHeightForLineCount(320, contentViewportHeight));
    }

    [Fact]
    public async Task ForceLayout_RealizesFirstViewportItemContainer()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var listBox = CreateLogListBox(1, 2, 3);
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = listBox,
                Width = 320,
                Height = 180,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow
            };

            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();

                LogViewportView.ForceLayout(listBox);

                Assert.NotNull(listBox.ItemContainerGenerator.ContainerFromItem(listBox.Items[0]));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void MeasureWidestRealizedRowWidth_IgnoresEmptyList()
    {
        WpfTestHost.Run(() =>
        {
            var listBox = new ListBox();

            Assert.Null(LogViewportView.MeasureWidestRealizedRowWidth(listBox));
        });
    }

    [Fact]
    public void HorizontalContentMinWidth_GrowsMonotonicallyAndResets()
    {
        var tab = CreateTab("horizontal-width");

        tab.GrowHorizontalContentMinWidth(120);
        tab.GrowHorizontalContentMinWidth(80);

        Assert.Equal(120, tab.HorizontalContentMinWidth);

        tab.GrowHorizontalContentMinWidth(180);

        Assert.Equal(180, tab.HorizontalContentMinWidth);

        tab.ResetHorizontalContentMinWidth();

        Assert.Equal(0, tab.HorizontalContentMinWidth);
    }

    [Fact]
    public void TryMoveSelectionByLine_DownWithinVisibleLines_ChangesSelectionWithoutScrolling()
    {
        WpfTestHost.Run(() =>
        {
            var tab = CreateTab("selection-down");
            tab.TotalLines = 100;
            tab.ScrollPosition = 9;
            var listBox = CreateLogListBox(10, 11, 12);
            listBox.SelectedItem = listBox.Items[1];

            var handled = LogViewportView.TryMoveSelectionByLine(listBox, tab, Key.Down, ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(9, tab.ScrollPosition);
            Assert.Equal(12, Assert.IsType<LogLineViewModel>(listBox.SelectedItem).LineNumber);
        });
    }

    [Fact]
    public void TryMoveSelectionByLine_UpWithinVisibleLines_ChangesSelectionWithoutScrolling()
    {
        WpfTestHost.Run(() =>
        {
            var tab = CreateTab("selection-up");
            tab.TotalLines = 100;
            tab.ScrollPosition = 9;
            var listBox = CreateLogListBox(10, 11, 12);
            listBox.SelectedItem = listBox.Items[1];

            var handled = LogViewportView.TryMoveSelectionByLine(listBox, tab, Key.Up, ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(9, tab.ScrollPosition);
            Assert.Equal(10, Assert.IsType<LogLineViewModel>(listBox.SelectedItem).LineNumber);
        });
    }

    [Fact]
    public void TryMoveSelectionByLine_NoSelection_SelectsFirstVisibleLine()
    {
        WpfTestHost.Run(() =>
        {
            var tab = CreateTab("selection-empty");
            tab.TotalLines = 100;
            var listBox = CreateLogListBox(10, 11, 12);

            var handled = LogViewportView.TryMoveSelectionByLine(listBox, tab, Key.Down, ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(10, Assert.IsType<LogLineViewModel>(listBox.SelectedItem).LineNumber);
        });
    }

    [Fact]
    public void TryMoveSelectionByLine_TargetBelowVisibleLines_ScrollsToTargetAndKeepsDurableSelection()
    {
        WpfTestHost.Run(() =>
        {
            var tab = CreateTab("selection-edge");
            tab.TotalLines = 100;
            tab.AutoScrollEnabled = false;
            tab.ScrollPosition = 9;
            tab.UpdateViewportLineCount(2);
            var listBox = CreateLogListBox(10, 11);
            listBox.SelectedItem = listBox.Items[1];

            var handled = LogViewportView.TryMoveSelectionByLine(listBox, tab, Key.Down, ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(10, tab.ScrollPosition);
            Assert.Empty(listBox.SelectedItems);
            Assert.Equal(new[] { 12 }, tab.SelectedLineNumbers);
        });
    }

    [Fact]
    public void TryMoveSelectionByLine_TargetAboveVisibleLines_ScrollsToTargetAndKeepsDurableSelection()
    {
        WpfTestHost.Run(() =>
        {
            var tab = CreateTab("selection-up-edge");
            tab.TotalLines = 100;
            tab.AutoScrollEnabled = false;
            tab.ScrollPosition = 10;
            tab.UpdateViewportLineCount(2);
            var listBox = CreateLogListBox(11, 12);
            listBox.SelectedItem = listBox.Items[0];

            var handled = LogViewportView.TryMoveSelectionByLine(listBox, tab, Key.Up, ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(9, tab.ScrollPosition);
            Assert.Empty(listBox.SelectedItems);
            Assert.Equal(new[] { 10 }, tab.SelectedLineNumbers);
        });
    }

    [Fact]
    public void TryMoveSelectionByLine_DownAtLastLine_KeepsSelectionAndDoesNotScroll()
    {
        WpfTestHost.Run(() =>
        {
            var tab = CreateTab("selection-bottom");
            tab.TotalLines = 12;
            tab.ScrollPosition = 9;
            var listBox = CreateLogListBox(10, 11, 12);
            listBox.SelectedItem = listBox.Items[2];

            var handled = LogViewportView.TryMoveSelectionByLine(listBox, tab, Key.Down, ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(9, tab.ScrollPosition);
            Assert.Single(listBox.SelectedItems);
            Assert.Equal(12, Assert.IsType<LogLineViewModel>(listBox.SelectedItem).LineNumber);
        });
    }

    [Fact]
    public void TryMoveSelectionByLine_UpAtFirstLine_KeepsSelectionAndDoesNotScroll()
    {
        WpfTestHost.Run(() =>
        {
            var tab = CreateTab("selection-top");
            tab.TotalLines = 100;
            tab.ScrollPosition = 0;
            var listBox = CreateLogListBox(1, 2, 3);
            listBox.SelectedItem = listBox.Items[0];

            var handled = LogViewportView.TryMoveSelectionByLine(listBox, tab, Key.Up, ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(0, tab.ScrollPosition);
            Assert.Single(listBox.SelectedItems);
            Assert.Equal(1, Assert.IsType<LogLineViewModel>(listBox.SelectedItem).LineNumber);
        });
    }

    [Fact]
    public void TryMoveSelectionByLine_DurableCaretBelowVisibleLines_ContinuesScrollingFromIntendedCaret()
    {
        WpfTestHost.Run(() =>
        {
            var tab = CreateTab("selection-pending-down");
            tab.TotalLines = 100;
            tab.AutoScrollEnabled = false;
            tab.ScrollPosition = 9;
            tab.SelectSingleLine(12);
            tab.UpdateViewportLineCount(2);
            var listBox = CreateLogListBox(10, 11);

            var handled = LogViewportView.TryMoveSelectionByLine(
                listBox,
                tab,
                Key.Down,
                ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(11, tab.ScrollPosition);
            Assert.Empty(listBox.SelectedItems);
            Assert.Equal(new[] { 13 }, tab.SelectedLineNumbers);
        });
    }

    [Fact]
    public void TryMoveSelectionByLine_DurableCaretIgnoresStaleVisibleSelection()
    {
        WpfTestHost.Run(() =>
        {
            var tab = CreateTab("selection-pending-stale-visible");
            tab.TotalLines = 100;
            tab.AutoScrollEnabled = false;
            tab.ScrollPosition = 10;
            tab.SelectSingleLine(12);
            tab.UpdateViewportLineCount(2);
            var listBox = CreateLogListBox(10, 11);
            listBox.SelectedItem = listBox.Items[0];

            var handled = LogViewportView.TryMoveSelectionByLine(
                listBox,
                tab,
                Key.Down,
                ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(11, tab.ScrollPosition);
            Assert.Empty(listBox.SelectedItems);
            Assert.Equal(new[] { 13 }, tab.SelectedLineNumbers);
        });
    }

    [Fact]
    public void TryMoveSelectionByLine_DurableCaretAtLastLine_DoesNotSelectFirstVisibleLine()
    {
        WpfTestHost.Run(() =>
        {
            var tab = CreateTab("selection-pending-bottom");
            tab.TotalLines = 12;
            tab.ScrollPosition = 9;
            tab.SelectSingleLine(12);
            var listBox = CreateLogListBox(10, 11);

            var handled = LogViewportView.TryMoveSelectionByLine(
                listBox,
                tab,
                Key.Down,
                ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(9, tab.ScrollPosition);
            Assert.Empty(listBox.SelectedItems);
            Assert.Null(listBox.SelectedItem);
        });
    }

    [Fact]
    public async Task TryMoveSelectionByLine_FilteredLines_MoveByDisplayOrder()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var tab = CreateTab("selection-filtered");
            await tab.LoadAsync();
            tab.AutoScrollEnabled = false;
            await tab.ApplyFilterAsync(
                matchingLineNumbers: new[] { 10, 20, 30 },
                statusText: "Filter active: 3 matching lines.");

            var listBox = CreateLogListBox(10, 20, 30);
            listBox.SelectedItem = listBox.Items[0];

            var handled = LogViewportView.TryMoveSelectionByLine(listBox, tab, Key.Down, ModifierKeys.None);

            Assert.True(handled);
            Assert.Equal(20, Assert.IsType<LogLineViewModel>(listBox.SelectedItem).LineNumber);
        });
    }

    [Fact]
    public void RestoreSelectionByLineNumber_PreservesOnlyMatchingVisibleLineNumbers()
    {
        WpfTestHost.Run(() =>
        {
            var listBox = CreateLogListBox(11, 12, 13);
            listBox.SelectedItem = listBox.Items[0];

            var restored = LogViewportView.RestoreSelectionByLineNumber(listBox, new[] { 12, 99 });

            Assert.True(restored);
            Assert.Single(listBox.SelectedItems);
            Assert.Equal(12, Assert.IsType<LogLineViewModel>(listBox.SelectedItem).LineNumber);
        });
    }

    [Fact]
    public void RestoreSelectionByLineNumber_ClearsSelectionWhenSelectedLineScrolledOut()
    {
        WpfTestHost.Run(() =>
        {
            var listBox = CreateLogListBox(20, 21, 22);
            listBox.SelectedItem = listBox.Items[0];

            var restored = LogViewportView.RestoreSelectionByLineNumber(listBox, new[] { 12 });

            Assert.False(restored);
            Assert.Empty(listBox.SelectedItems);
            Assert.Null(listBox.SelectedItem);
        });
    }

    [Fact]
    public void DurableSelection_PartialProjectionRetainsOffscreenMembers()
    {
        WpfTestHost.Run(() =>
        {
            using var tab = CreateTab("selection-overlap");
            tab.TotalLines = 100;
            tab.SelectSingleLine(12);
            tab.SelectRangeTo(20, additive: false);
            var listBox = CreateLogListBox(19, 20, 21);
            LogViewportView.RestoreSelectionByLineNumber(listBox, tab.SelectedLineNumbers.ToArray());
            Assert.Equal(new[] { 19, 20 }, listBox.SelectedItems.Cast<LogLineViewModel>().Select(line => line.LineNumber));
            Assert.Equal(Enumerable.Range(12, 9), tab.SelectedLineNumbers.Order());
            listBox.ItemsSource = CreateLogListBox(10, 11, 12).Items;
            LogViewportView.RestoreSelectionByLineNumber(listBox, tab.SelectedLineNumbers.ToArray());
            Assert.Equal(12, Assert.IsType<LogLineViewModel>(listBox.SelectedItem).LineNumber);
            Assert.Equal(9, tab.SelectedLineNumbers.Count);
        });
    }

    [Fact]
    public void SearchTarget_ReplacesDurableMultiLineSelection()
    {
        using var tab = CreateTab("selection-navigation");
        tab.TotalLines = 100;
        tab.SelectSingleLine(12);
        tab.SelectRangeTo(20, additive: false);
        tab.SetNavigateTargetLine(42);
        Assert.Equal(new[] { 42 }, tab.SelectedLineNumbers);
        Assert.Equal(42, tab.SelectionAnchor);
        Assert.Equal(42, tab.SelectionCaret);
    }

    [Fact]
    public async Task NavigationSelection_RemainsBlueAfterViewportReplacement()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(),
                new StubLogGroupRepository(),
                new StubSettingsRepository(),
                new StubLogReaderService(),
                new StubSearchService(),
                new StubFileTailService(),
                new StubEncodingDetectionService(),
                enableLifecycleTimer: false);
            var tab = CreateTab("navigation-blue");
            await tab.LoadAsync();
            viewModel.Tabs.Add(tab);
            viewModel.SelectedTab = tab;

            var view = new LogViewportView { DataContext = viewModel };
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = view,
                Width = 640,
                Height = 320,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow
            };

            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();

                await viewModel.NavigateToLineAsync(tab.FilePath, 42, disableAutoScroll: true);
                var listBox = await WaitForSelectedLineAsync(view, tab, 42);
                AssertSelectedBlueLine(listBox, 42);

                tab.ApplyVisibleLines(tab.VisibleLines
                    .Select(line => new LogLineViewModel
                    {
                        LineNumber = line.LineNumber,
                        Text = line.Text,
                        HighlightColor = line.HighlightColor,
                        TextColor = line.TextColor
                    })
                    .ToList());
                await WaitForSelectedLineAsync(view, tab, 42);

                AssertSelectedBlueLine(listBox, 42);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task HighlightColors_SurviveScrollingAndSelectedTextUsesThemeColor()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            new LogReader.App.Services.WpfLogAppearanceService().Apply(new AppSettings());
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(),
                new StubLogGroupRepository(),
                new StubSettingsRepository(),
                new StubLogReaderService(),
                new StubSearchService(),
                new StubFileTailService(),
                new StubEncodingDetectionService(),
                enableLifecycleTimer: false);
            var tab = CreateTab("highlight-colors", new AppSettings
            {
                HighlightRules =
                [
                    new LineHighlightRule
                    {
                        Pattern = "Line",
                        Color = "#FFF59D",
                        TextColor = "#B91C1C",
                        IsTextColorEnabled = true
                    }
                ]
            });
            await tab.LoadAsync();
            viewModel.Tabs.Add(tab);
            viewModel.SelectedTab = tab;

            var viewport = new LogViewportView { DataContext = viewModel };
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = viewport,
                Width = 640,
                Height = 320,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow
            };

            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();
                var listBox = Assert.IsType<ListBox>(FindDescendant<ListBox>(viewport, "LogListBox"));
                var firstLine = Assert.IsType<LogLineViewModel>(listBox.Items[0]);
                Assert.Equal("#FFF59D", firstLine.HighlightColor);
                Assert.Equal("#B91C1C", firstLine.TextColor);
                var firstContainer = Assert.IsType<ListBoxItem>(listBox.ItemContainerGenerator.ContainerFromItem(firstLine));
                var lineText = Assert.IsType<TextBlock>(FindDescendant<TextBlock>(firstContainer, "HighlightedLineText"));
                Assert.Equal(Color.FromRgb(0xB9, 0x1C, 0x1C), Assert.IsType<SolidColorBrush>(lineText.Foreground).Color);

                listBox.SelectedItem = firstLine;
                await WpfTestHost.FlushAsync();
                Assert.Equal(Color.FromRgb(0x1F, 0x29, 0x37), Assert.IsType<SolidColorBrush>(lineText.Foreground).Color);
                AssertSelectedBlueLine(listBox, firstLine.LineNumber);

                tab.AutoScrollEnabled = false;
                await tab.RequestScrollTo(30);
                await WpfTestHost.FlushAsync();
                var scrolledLine = Assert.IsType<LogLineViewModel>(listBox.Items[0]);
                Assert.Equal(31, scrolledLine.LineNumber);
                Assert.Equal("#FFF59D", scrolledLine.HighlightColor);
                Assert.Equal("#B91C1C", scrolledLine.TextColor);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task NavigationSelection_IsBlueWhenNavigationSwitchesTabs()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(),
                new StubLogGroupRepository(),
                new StubSettingsRepository(),
                new StubLogReaderService(),
                new StubSearchService(),
                new StubFileTailService(),
                new StubEncodingDetectionService(),
                enableLifecycleTimer: false);
            var sourceTab = CreateTab("navigation-source");
            var targetTab = CreateTab("navigation-target");
            await sourceTab.LoadAsync();
            await targetTab.LoadAsync();
            viewModel.Tabs.Add(sourceTab);
            viewModel.Tabs.Add(targetTab);
            viewModel.SelectedTab = sourceTab;

            var view = new LogViewportView { DataContext = viewModel };
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = view,
                Width = 640,
                Height = 320,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow
            };

            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();

                await viewModel.NavigateToLineAsync(targetTab.FilePath, 42, disableAutoScroll: true);
                var listBox = await WaitForSelectedLineAsync(view, targetTab, 42);

                Assert.Same(targetTab, viewModel.SelectedTab);
                Assert.Same(targetTab, listBox.DataContext);
                AssertSelectedBlueLine(listBox, 42);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task SearchHitNavigation_IsBlueInCurrentTabAfterViewportCapacityChanges()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(),
                new StubLogGroupRepository(),
                new StubSettingsRepository(),
                new StubLogReaderService(),
                new StubSearchService(),
                new StubFileTailService(),
                new StubEncodingDetectionService(),
                enableLifecycleTimer: false);
            var tab = CreateTab("search-current-tab");
            await tab.LoadAsync();
            viewModel.Tabs.Add(tab);
            viewModel.SelectedTab = tab;

            var fileResult = new FileSearchResultViewModel(
                new SearchResult
                {
                    FilePath = tab.FilePath,
                    Hits =
                    [
                        new SearchHit
                        {
                            LineNumber = 42,
                            LineText = "Line 42 content",
                            MatchStart = 5,
                            MatchLength = 2
                        }
                    ]
                },
                viewModel);
            var hitRow = fileResult.GetHitRow(0);
            var searchResultsList = new ListBox
            {
                ItemsSource = new[] { hitRow },
                SelectedItem = hitRow,
                Width = 320,
                Height = 120
            };
            var viewport = new LogViewportView { DataContext = viewModel };
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = new Grid
                {
                    RowDefinitions =
                    {
                        new RowDefinition(),
                        new RowDefinition { Height = new GridLength(120) }
                    },
                    Children =
                    {
                        viewport,
                        searchResultsList
                    }
                },
                Width = 640,
                Height = 440,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow
            };
            Grid.SetRow(searchResultsList, 1);

            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();
                searchResultsList.Focus();

                await fileResult.NavigateToHitCommand.ExecuteAsync(hitRow.Hit);
                tab.UpdateViewportLineCount(14);
                var listBox = await WaitForSelectedLineAsync(viewport, tab, 42);

                Assert.Same(tab, viewModel.SelectedTab);
                AssertSelectedBlueLine(listBox, 42);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchNavigation_AcrossTabs_ShiftsKeyboardFocusToViewport(bool replaceViewportAfterNavigation)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(),
                new StubLogGroupRepository(),
                new StubSettingsRepository(),
                new StubLogReaderService(),
                new StubSearchService(),
                new StubFileTailService(),
                new StubEncodingDetectionService(),
                enableLifecycleTimer: false);
            var sourceTab = CreateTab("search-focus-source");
            var tab = CreateTab("search-focus-target");
            await sourceTab.LoadAsync();
            await tab.LoadAsync();
            viewModel.Tabs.Add(sourceTab);
            viewModel.Tabs.Add(tab);
            viewModel.SelectedTab = sourceTab;

            var fileResult = new FileSearchResultViewModel(
                new SearchResult
                {
                    FilePath = tab.FilePath,
                    Hits =
                    [
                        new SearchHit
                        {
                            LineNumber = 42,
                            LineText = "Line 42 content",
                            MatchStart = 5,
                            MatchLength = 2
                        }
                    ]
                },
                viewModel);
            var hitRow = fileResult.GetHitRow(0);
            var searchResultsList = new ListBox
            {
                ItemsSource = new[] { hitRow },
                SelectedItem = hitRow,
                Width = 320,
                Height = 120
            };
            var viewport = new LogViewportView { DataContext = viewModel };
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = new Grid
                {
                    RowDefinitions =
                    {
                        new RowDefinition(),
                        new RowDefinition { Height = new GridLength(120) }
                    },
                    Children =
                    {
                        viewport,
                        searchResultsList
                    }
                },
                Width = 640,
                Height = 440,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow
            };
            Grid.SetRow(searchResultsList, 1);

            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();
                searchResultsList.Focus();
                Assert.True(searchResultsList.IsKeyboardFocusWithin);

                await fileResult.NavigateToHitCommand.ExecuteAsync(hitRow.Hit);
                tab.UpdateViewportLineCount(14);
                var listBox = await WaitForSelectedLineAsync(viewport, tab, 42);
                await WaitForViewportFocusAsync(listBox);

                if (replaceViewportAfterNavigation)
                {
                    await tab.RefreshViewportAsync();
                    listBox = await WaitForSelectedLineAsync(viewport, tab, 42);
                    await WaitForViewportFocusAsync(listBox);
                }

                Assert.True(listBox!.IsKeyboardFocusWithin, "Expected keyboard focus to move into the viewport list box.");
                Assert.False(searchResultsList.IsKeyboardFocusWithin, "Expected the search results list to lose keyboard focus.");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public async Task ScrollBar_TracksNavigationAndRemainsBottomPinnedAcrossAutoScrollTransitions()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(),
                new StubLogGroupRepository(),
                new StubSettingsRepository(),
                new StubLogReaderService(),
                new StubSearchService(),
                new StubFileTailService(),
                new StubEncodingDetectionService(),
                enableLifecycleTimer: false);
            var tab = CreateTab("scrollbar-navigation");
            var otherTab = CreateTab("scrollbar-navigation-other");
            await tab.LoadAsync();
            await otherTab.LoadAsync();
            viewModel.Tabs.Add(tab);
            viewModel.Tabs.Add(otherTab);
            viewModel.SelectedTab = tab;

            var viewport = new LogViewportView { DataContext = viewModel };
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = viewport,
                Width = 640,
                Height = 320,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow
            };

            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();

                var scrollBar = FindDescendant<ScrollBar>(viewport, "VerticalScrollBar");
                Assert.NotNull(scrollBar);
                Assert.Equal(tab.MaxScrollPosition, scrollBar!.Maximum);
                AssertScrollBarThumbAtBottom(scrollBar);

                LogViewportView.HandleMouseWheel(viewModel, tab, 120);
                await WpfTestHost.FlushAsync();

                Assert.False(tab.AutoScrollEnabled);
                Assert.Equal(tab.ScrollPosition, scrollBar.Value);

                await viewModel.NavigateToLineAsync(tab.FilePath, 42, disableAutoScroll: true);
                await WpfTestHost.FlushAsync();

                Assert.Equal(tab.ScrollPosition, scrollBar.Value);

                for (var iteration = 0; iteration < 5; iteration++)
                {
                    viewModel.GlobalAutoScrollEnabled = true;
                    await tab.MoveViewportToBottomAsync();
                    await WpfTestHost.FlushAsync();

                    Assert.Equal(tab.MaxScrollPosition, scrollBar.Maximum);
                    Assert.Equal(tab.ViewportLineCount, scrollBar.ViewportSize);
                    AssertScrollBarThumbAtBottom(scrollBar);

                    viewModel.GlobalAutoScrollEnabled = false;
                    await tab.LoadViewportAsync(
                        Math.Max(0, tab.MaxScrollPosition - 10 - iteration),
                        tab.ViewportLineCount);
                    await WpfTestHost.FlushAsync();

                    Assert.Equal(tab.ScrollPosition, scrollBar.Value);
                }

                viewModel.GlobalAutoScrollEnabled = true;
                await tab.MoveViewportToBottomAsync();
                await otherTab.MoveViewportToBottomAsync();
                foreach (var selectedTab in new[] { otherTab, tab, otherTab, tab })
                {
                    viewModel.SelectedTab = selectedTab;
                    await WpfTestHost.FlushAsync();

                    scrollBar = FindDescendant<ScrollBar>(viewport, "VerticalScrollBar");
                    Assert.NotNull(scrollBar);
                    Assert.Same(selectedTab, scrollBar!.DataContext);
                    Assert.Equal(selectedTab.MaxScrollPosition, scrollBar.Maximum);
                    Assert.Equal(selectedTab.ViewportLineCount, scrollBar.ViewportSize);
                    AssertScrollBarThumbAtBottom(scrollBar);
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeScrollBarInput_PreservesBindingAcrossToolbarAndAutoScrollNavigation(bool dragThumb)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(),
                new StubLogGroupRepository(),
                new StubSettingsRepository(),
                new StubLogReaderService(),
                new StubSearchService(),
                new StubFileTailService(),
                new StubEncodingDetectionService(),
                enableLifecycleTimer: false);
            var tab = CreateTab("native-scrollbar");
            var otherTab = CreateTab("native-scrollbar-other");
            await tab.LoadAsync();
            await otherTab.LoadAsync();
            viewModel.Tabs.Add(tab);
            viewModel.Tabs.Add(otherTab);
            viewModel.SelectedTab = tab;

            var viewport = new LogViewportView { DataContext = viewModel };
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = viewport,
                Width = 640,
                Height = 320,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow
            };

            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();
                var scrollBar = FindDescendant<ScrollBar>(viewport, "VerticalScrollBar")!;
                var topButton = FindDescendant<Button>(viewport, "JumpToTopButton")!;
                var bottomButton = FindDescendant<Button>(viewport, "JumpToBottomButton")!;
                var previousPosition = tab.ScrollPosition;
                LogViewportView.TryExitStickyAutoScrollForScrollBar(viewModel, MouseButton.Left);

                if (dragThumb)
                {
                    var thumb = FindDescendant<Track>(scrollBar)!.Thumb;
                    thumb.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                    thumb.RaiseEvent(new DragDeltaEventArgs(0, -20) { RoutedEvent = Thumb.DragDeltaEvent });
                    thumb.RaiseEvent(new DragCompletedEventArgs(0, -20, false) { RoutedEvent = Thumb.DragCompletedEvent });
                }
                else
                {
                    ScrollBar.LineUpCommand.Execute(null, scrollBar);
                }

                Assert.True(BindingOperations.IsDataBound(scrollBar, ScrollBar.ValueProperty));
                await WaitForAsync(() => tab.ViewportStartLine == tab.ScrollPosition && tab.ScrollPosition < previousPosition);
                await WpfTestHost.FlushAsync();
                Assert.Equal(tab.ViewportStartLine, scrollBar.Value);

                InvokeButton(topButton);
                await WpfTestHost.FlushAsync();
                await tab.JumpToTopCommand.ExecutionTask!;
                await WpfTestHost.FlushAsync();
                Assert.Equal(1, tab.VisibleLines.First().LineNumber);
                Assert.Equal(0, scrollBar.Value);

                InvokeButton(bottomButton);
                await WpfTestHost.FlushAsync();
                await tab.JumpToBottomCommand.ExecutionTask!;
                await WpfTestHost.FlushAsync();
                AssertScrollBarThumbAtBottom(scrollBar);

                viewModel.GlobalAutoScrollEnabled = true;
                await viewModel.AutoScrollSyncTask;
                InvokeButton(topButton);
                await WpfTestHost.FlushAsync();
                await tab.JumpToTopCommand.ExecutionTask!;
                await WpfTestHost.FlushAsync();
                Assert.Equal(1, tab.VisibleLines.First().LineNumber);
                Assert.False(viewModel.GlobalAutoScrollEnabled);
                Assert.False(tab.AutoScrollEnabled);
                Assert.False(otherTab.AutoScrollEnabled);
                Assert.Equal(0, scrollBar.Value);

                viewModel.GlobalAutoScrollEnabled = true;
                await viewModel.AutoScrollSyncTask;
                await WpfTestHost.FlushAsync();
                Assert.Equal(tab.MaxScrollPosition, tab.ViewportStartLine);
                AssertScrollBarThumbAtBottom(scrollBar);
                Assert.True(BindingOperations.IsDataBound(scrollBar, ScrollBar.ValueProperty));
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void InvokeButton(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        var provider = (IInvokeProvider)peer.GetPattern(PatternInterface.Invoke);
        provider.Invoke();
    }

    [Fact]
    public async Task AutoScrollCheckbox_NativeToggle_PropagatesToEveryTab()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var vm = TestMainViewModelFactory.Create(new StubLogFileRepository(), new StubLogGroupRepository(),
                new StubSettingsRepository(), new StubLogReaderService(), new StubSearchService(),
                new StubFileTailService(), new StubEncodingDetectionService(), enableLifecycleTimer: false);
            var tab = CreateTab("checkbox");
            var other = CreateTab("checkbox-other");
            await tab.LoadAsync();
            await other.LoadAsync();
            vm.Tabs.Add(tab);
            vm.Tabs.Add(other);
            vm.SelectedTab = tab;
            var viewport = new LogViewportView { DataContext = vm };
            var window = new Window { Style = new Style(typeof(Window)), Content = viewport, DataContext = vm, Width = 640, Height = 320 };
            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();
                var checkbox = FindDescendant<CheckBox>(viewport)!;
                var binding = BindingOperations.GetBinding(checkbox, ToggleButton.IsCheckedProperty);
                Assert.Equal(BindingMode.TwoWay, binding!.Mode);
                var provider = (IToggleProvider)new CheckBoxAutomationPeer(checkbox).GetPattern(PatternInterface.Toggle);
                provider.Toggle();
                Assert.False(vm.GlobalAutoScrollEnabled);
                Assert.All(vm.Tabs, item => Assert.False(item.AutoScrollEnabled));
                provider.Toggle();
                await vm.AutoScrollSyncTask;
                Assert.True(vm.GlobalAutoScrollEnabled);
                Assert.All(vm.Tabs, item => Assert.True(item.AutoScrollEnabled));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task ArrowSelectionPastViewportEdge_ExitsAutoScrollAndMovesScrollBar()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            using var viewModel = TestMainViewModelFactory.Create(
                new StubLogFileRepository(),
                new StubLogGroupRepository(),
                new StubSettingsRepository(),
                new StubLogReaderService(),
                new StubSearchService(),
                new StubFileTailService(),
                new StubEncodingDetectionService(),
                enableLifecycleTimer: false);
            var tab = CreateTab("scrollbar-arrow");
            await tab.LoadAsync();
            viewModel.Tabs.Add(tab);
            viewModel.SelectedTab = tab;

            var viewport = new LogViewportView { DataContext = viewModel };
            var window = new Window
            {
                Style = new Style(typeof(Window)),
                Content = viewport,
                Width = 640,
                Height = 320,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow
            };

            try
            {
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();

                var listBox = FindDescendant<ListBox>(viewport, "LogListBox");
                var scrollBar = FindDescendant<ScrollBar>(viewport, "VerticalScrollBar");
                Assert.NotNull(listBox);
                Assert.NotNull(scrollBar);
                listBox!.SelectedItem = listBox.Items[0];
                var startingScrollPosition = tab.ScrollPosition;

                var handled = LogViewportView.HandleKeyboardNavigation(
                    listBox,
                    viewModel,
                    tab,
                    Key.Up,
                    ModifierKeys.None);
                await WpfTestHost.FlushAsync();

                Assert.True(handled);
                Assert.False(tab.AutoScrollEnabled);
                Assert.Equal(startingScrollPosition - 1, tab.ScrollPosition);
                Assert.Equal(tab.ScrollPosition, scrollBar!.Value);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static LogTabViewModel CreateTab(string fileName, AppSettings? settings = null)
    {
        return new LogTabViewModel(
            fileId: Guid.NewGuid().ToString("N"),
            filePath: $@"C:\test\{fileName}.log",
            logReader: new StubLogReaderService(),
            tailService: new StubFileTailService(),
            encodingDetectionService: new StubEncodingDetectionService(),
            settings: settings ?? new AppSettings());
    }

    private static async Task<ListBox> WaitForSelectedLineAsync(
        LogViewportView view, LogTabViewModel tab, int lineNumber)
    {
        // A dispatcher flush does not await reads running on the thread pool or
        // the selection/container work those reads subsequently queue on the UI.
        ListBox? listBox = null;
        await WaitForAsync(() =>
        {
            listBox = FindDescendant<ListBox>(view, "LogListBox");
            return listBox is { IsLoaded: true, SelectedItem: LogLineViewModel selected } &&
                ReferenceEquals(listBox.DataContext, tab) &&
                selected.LineNumber == lineNumber &&
                listBox.ItemContainerGenerator.ContainerFromItem(selected) is ListBoxItem;
        }, () => $"Target line {lineNumber}; navigate target {tab.NavigateToLineNumber}; " +
            $"viewport start {tab.ViewportStartLine}, capacity {tab.ViewportLineCount}; " +
            $"loaded {listBox?.IsLoaded}, tab matches {ReferenceEquals(listBox?.DataContext, tab)}, " +
            $"items match {ReferenceEquals(listBox?.ItemsSource, tab.VisibleLines)}, " +
            $"selected {(listBox?.SelectedItem as LogLineViewModel)?.LineNumber}.");
        return listBox!;
    }

    private static Task WaitForViewportFocusAsync(ListBox listBox)
        => WaitForAsync(() => listBox.IsKeyboardFocusWithin,
            () => $"Viewport focus missing; loaded {listBox.IsLoaded}, " +
                $"window active {Window.GetWindow(listBox)?.IsActive}, focused element {Keyboard.FocusedElement}.");

    private static async Task WaitForAsync(Func<bool> condition, Func<string>? describeState = null)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(5))
                throw new TimeoutException($"Condition was not met within the allotted time. {describeState?.Invoke()}");

            await Task.Delay(25);
        }
    }

    private static ListBox CreateLogListBox(params int[] lineNumbers)
    {
        var listBox = new ListBox
        {
            SelectionMode = SelectionMode.Extended,
            ItemsSource = lineNumbers
                .Select(lineNumber => new LogLineViewModel
                {
                    LineNumber = lineNumber,
                    Text = $"Line {lineNumber}"
                })
                .ToArray()
        };

        listBox.ApplyTemplate();
        listBox.UpdateLayout();
        return listBox;
    }

    private static void AssertSelectedBlueLine(ListBox listBox, int lineNumber)
    {
        var selectedLine = Assert.IsType<LogLineViewModel>(listBox.SelectedItem);
        Assert.Equal(lineNumber, selectedLine.LineNumber);

        listBox.UpdateLayout();
        var container = Assert.IsType<ListBoxItem>(listBox.ItemContainerGenerator.ContainerFromItem(selectedLine));
        var background = Assert.IsType<SolidColorBrush>(container.Background);
        Assert.Equal(Color.FromRgb(0xB0, 0xD4, 0xFF), background.Color);
        Assert.Equal(Color.FromRgb(0xB0, 0xD4, 0xFF), RenderBackgroundColor(container));
    }

    private static void AssertScrollBarThumbAtBottom(ScrollBar scrollBar)
    {
        scrollBar.ApplyTemplate();
        scrollBar.UpdateLayout();
        var track = FindDescendant<Track>(scrollBar);
        var thumb = track?.Thumb;
        Assert.NotNull(track);
        Assert.NotNull(thumb);
        var thumbBottom = thumb!.TranslatePoint(new Point(0, thumb.ActualHeight), track).Y;
        Assert.InRange(Math.Abs(track!.ActualHeight - thumbBottom), 0, 1);
        Assert.Equal(scrollBar.Maximum, scrollBar.Value);
    }

    private static Color RenderBackgroundColor(ListBoxItem container)
    {
        var window = Window.GetWindow(container) ??
            throw new InvalidOperationException("Expected the selected row to be hosted in a window.");
        window.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);

        var samplePoint = container.TranslatePoint(
            new Point(Math.Max(0, container.ActualWidth - 5), container.ActualHeight / 2),
            window);
        var pixel = new byte[4];
        bitmap.CopyPixels(
            new Int32Rect(
                Math.Clamp((int)Math.Floor(samplePoint.X), 0, width - 1),
                Math.Clamp((int)Math.Floor(samplePoint.Y), 0, height - 1),
                1,
                1),
            pixel,
            stride: 4,
            offset: 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    private static T? FindDescendant<T>(DependencyObject parent, string? name = null)
        where T : FrameworkElement
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match && (name == null || match.Name == name))
                return match;

            var descendant = FindDescendant<T>(child, name);
            if (descendant != null)
                return descendant;
        }

        return null;
    }

    private static ScrollBar? FindScrollBar(DependencyObject parent, Orientation orientation)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ScrollBar scrollBar && scrollBar.Orientation == orientation)
                return scrollBar;

            if (FindScrollBar(child, orientation) is { } descendant)
                return descendant;
        }

        return null;
    }
}
