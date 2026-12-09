namespace LogReader.Tests;

using System.Windows;
using LogReader.App.Views;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Testing;

public class DailyFilenameWindowTests
{
    private static readonly DateOnly Today = new(2027, 1, 1);

    [Theory]
    [InlineData("file.20261202.log", 0, "file.20270101.log", "file.20261231.log")]
    [InlineData("file.20261202.20261202.log", 1, "file.20261202.20270101.log", "file.20261202.20261231.log")]
    public Task DetectedDate_PreviewsTheSelectedOccurrence(string path, int selection, string today, string previous)
        => WpfTestHost.RunAsync(() =>
        {
            var window = new DailyFilenameWindow(path, Today, DailyFilenameResolver.Detect(path));
            try
            {
                if (selection > 0)
                {
                    Assert.Equal(-1, window.DatePicker.SelectedIndex);
                    Assert.False(window.FollowButton.IsEnabled);
                    window.DatePicker.SelectedIndex = selection;
                }

                Assert.Equal(selection, window.DatePicker.SelectedIndex);
                Assert.Equal(today, window.TodayPath.Text);
                Assert.Equal(previous, window.PreviousPath.Text);
                Assert.True(window.FollowButton.IsEnabled);
            }
            finally { window.Close(); }

            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("file.02-Dec-2026.log", 5)]
    [InlineData("file.20261202.02-Dec-2026.log", 14)]
    public Task ManualDate_RequiresASelectionAndMatchingFormat(string path, int dateStart)
        => WpfTestHost.RunAsync(() =>
        {
            var candidates = DailyFilenameResolver.Detect(path);
            var window = new DailyFilenameWindow(path, Today, candidates);
            try
            {
                if (candidates.Count > 0)
                    window.DatePicker.SelectedIndex = candidates.Count;

                Assert.Equal(Visibility.Visible, window.ManualDatePanel.Visibility);
                Assert.False(window.FollowButton.IsEnabled);
                window.Filename.Select(dateStart, 11);
                window.ManualDateFormat.Text = "yyyyMMdd";
                Assert.Null(window.SelectedDefinition);
                Assert.Equal(Visibility.Visible, window.PreviewError.Visibility);
                Assert.False(window.FollowButton.IsEnabled);
                Assert.Empty(window.TodayPath.Text);

                window.ManualDateFormat.Text = "dd-MMM-yyyy";
                Assert.Equal(new DailyFilename(dateStart, 11, "dd-MMM-yyyy"), window.SelectedDefinition);
                Assert.Equal(path.Replace("02-Dec-2026", "01-Jan-2027"), window.TodayPath.Text);
                Assert.Equal(path.Replace("02-Dec-2026", "31-Dec-2026"), window.PreviousPath.Text);
                Assert.Equal(Visibility.Collapsed, window.PreviewError.Visibility);
                Assert.True(window.FollowButton.IsEnabled);

                window.Filename.Select(dateStart, 0);
                Assert.Null(window.SelectedDefinition);
                Assert.False(window.FollowButton.IsEnabled);
            }
            finally { window.Close(); }

            return Task.CompletedTask;
        });

    [Fact]
    public Task ManualDate_LongPreviewsScrollWithActionsInView()
        => WpfTestHost.RunAsync(() =>
        {
            const int dateStart = 156;
            var path = $@"C:\{new string('W', 75)}\{new string('W', dateStart - 1)}.02-Dec-2026.log";
            var window = new DailyFilenameWindow(path, Today, []);
            try
            {
                window.Filename.Select(dateStart, 11);
                window.ManualDateFormat.Text = "dd-MMM-yyyy";

                var content = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                var availableSize = new Size(524, 450);
                content.Measure(availableSize);
                content.Arrange(new Rect(availableSize));
                content.UpdateLayout();

                Assert.Equal(SystemParameters.WorkArea.Height, window.MaxHeight);
                Assert.True(window.FollowButton.IsEnabled);
                Assert.True(window.ContentScrollViewer.ScrollableHeight > 0);
                window.ContentScrollViewer.ScrollToBottom();
                content.UpdateLayout();
                Assert.Equal(window.ContentScrollViewer.ScrollableHeight, window.ContentScrollViewer.VerticalOffset);

                var actions = Assert.IsAssignableFrom<FrameworkElement>(window.FollowButton.Parent);
                var actionsTop = actions.TranslatePoint(new Point(), content).Y;
                Assert.True(actions.ActualHeight > 0);
                Assert.InRange(actionsTop + actions.ActualHeight, actions.ActualHeight, availableSize.Height);
            }
            finally { window.Close(); }

            return Task.CompletedTask;
        });
}
