namespace LogReader.Tests;

using System.Windows;
using System.Windows.Controls;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.App.Views;
using LogReader.Core.Models;

public class TimestampPickerTests
{
    [Theory]
    [InlineData("2026-12-27T09:45:00.1234567-05:00", "2026-12-27T09:46:00.1234567-05:00")]
    [InlineData("2026-12-27T09:45:00.120Z", "2026-12-27T09:46:00.120Z")]
    [InlineData("2026-12-27 09:45", "2026-12-27 09:46:00")]
    [InlineData("09:45:00.009", "09:46:00.009")]
    public Task PopupEditsOnlyChosenPartAndKeepsEditorBound(string original, string expected)
        => WpfTestHost.RunAsync(async () =>
        {
            using var vm = CreateViewModel();
            var view = new SearchWorkspaceView { DataContext = vm };
            view.FilterExpander.IsExpanded = true;
            view.Measure(new Size(1050, 500));
            view.Arrange(new Rect(0, 0, 1050, 500));
            await WpfTestHost.FlushAsync();
            Assert.Equal(FilterTimeRange.AllTime, view.FilterTimeRangeBox.SelectedValue);
            view.FilterTimeRangeBox.SelectedIndex = view.FilterTimeRangeBox.Items.Count - 1;
            await WpfTestHost.FlushAsync();
            Assert.True(vm.FilterPanel.IsCustomTimeRange);
            var picker = view.FromPicker;
            picker.Editor.SetCurrentValue(TextBox.TextProperty, original);
            await WpfTestHost.FlushAsync();
            Assert.Equal(original, vm.FilterPanel.FromTimestamp);
            Assert.Equal(original.StartsWith("2026"), picker.IncludeDate);
            picker.PrepareSelection(new DateTime(2027, 1, 1));
            Assert.Equal(45, picker.Minute.SelectedIndex);
            Assert.Equal(picker.IncludeDate ? Visibility.Visible : Visibility.Collapsed, picker.Date.Visibility);
            picker.Minute.SelectedIndex = 46;
            picker.CancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(original, vm.FilterPanel.FromTimestamp);
            picker.PrepareSelection(new DateTime(2027, 1, 1));
            picker.Minute.SelectedIndex = 46;
            picker.SetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WpfTestHost.FlushAsync();
            Assert.Equal(expected, vm.FilterPanel.FromTimestamp);
            Assert.Equal(expected, picker.Editor.Text);
            Assert.Empty(vm.FilterPanel.ToTimestamp);
            vm.FilterPanel.FromTimestamp = "invalid";
            Assert.Equal("invalid", picker.Editor.Text);
        });

    [Fact]
    public void IncludeDatePreservesOvernightBoundsAndLeavesBlanksEmpty()
        => WpfTestHost.Run(() =>
        {
            using var vm = CreateViewModel();
            var panel = vm.FilterPanel;
            panel.FromTimestamp = "2026-12-26T23:50:00.123-05:00";
            panel.ToTimestamp = "2026-12-27 00:05:00";
            panel.IncludeDate = false;
            Assert.Equal("23:50:00.123", panel.FromTimestamp);
            Assert.Equal("00:05:00", panel.ToTimestamp);
            panel.ToTimestamp = "00:07";
            panel.IncludeDate = true;
            Assert.Equal("2026-12-26T23:50:00.123-05:00", panel.FromTimestamp);
            Assert.Equal("2026-12-27 00:07:00", panel.ToTimestamp);
            panel.FromTimestamp = string.Empty;
            panel.IncludeDate = false;
            panel.IncludeDate = true;
            Assert.Empty(panel.FromTimestamp);
        });

    [Theory]
    [InlineData(AppTheme.Default, 540)]
    [InlineData(AppTheme.EasyReading, 780)]
    [InlineData(AppTheme.Dark, 1100)]
    public Task CustomControlsFitAvailableWidth(AppTheme theme, int width)
        => WpfTestHost.RunAsync(async () =>
        {
            var previous = (AppTheme)Application.Current.Resources["AppThemeResource"];
            var appearance = new WpfLogAppearanceService();
            try
            {
                appearance.Apply(new AppSettings { Theme = theme });
                using var vm = CreateViewModel();
                vm.FilterPanel.FromTimestamp = "2026-12-27T09:45:00.1234567-05:00";
                vm.FilterPanel.ToTimestamp = "2026-12-27T10:00:00.1234567-05:00";
                var view = new SearchWorkspaceView { DataContext = vm };
                view.FilterExpander.IsExpanded = true;
                await WpfTestHost.FlushAsync();
                view.Measure(new Size(width, 500));
                view.Arrange(new Rect(0, 0, width, 500));
                view.UpdateLayout();
                foreach (var control in new FrameworkElement[] { view.FilterTimeRangeBox, view.IncludeDateBox, view.FromPicker, view.ToPicker })
                {
                    Assert.True(control.ActualWidth > 0);
                    var right = control.TranslatePoint(new Point(control.ActualWidth, 0), view);
                    Assert.InRange(right.X, 0, width);
                }
                Assert.Equal(Application.Current.Resources["AppTextBrush"], view.FromPicker.Editor.Foreground);
                var date = view.FromPicker.Date;
                date.ApplyTemplate();
                var dateEditor = Assert.IsAssignableFrom<TextBox>(date.Template.FindName("PART_TextBox", date));
                Assert.Equal(Application.Current.Resources["AppTextBrush"], dateEditor.Foreground);
                Assert.Equal(Application.Current.Resources["AppControlSurfaceBrush"], dateEditor.Background);
                view.IncludeDateBox.SetCurrentValue(CheckBox.IsCheckedProperty, false);
                Assert.Equal("09:45:00.1234567", view.FromPicker.Editor.Text);
                Assert.Equal("10:00:00.1234567", view.ToPicker.Editor.Text);
            }
            finally
            {
                appearance.Apply(new AppSettings { Theme = previous });
            }
        });

    [Fact]
    [Trait("Category", "InteractiveDesktop")]
    public Task PopupOpensAndCommitsCalendarAndTimeSelection()
        => WpfTestHost.RunAsync(async () =>
        {
            InteractiveDesktop.RequireAvailable();
            using var vm = CreateViewModel();
            var view = new SearchWorkspaceView { DataContext = vm };
            var window = new Window { Width = 560, Height = 450, Content = view };
            try
            {
                view.FilterExpander.IsExpanded = true;
                vm.FilterPanel.FromTimestamp = "2026-12-27 09:45:00";
                WpfTestHost.ShowHidden(window);
                await WpfTestHost.FlushAsync();
                var picker = view.FromPicker;
                Assert.True(picker.IsVisible);
                picker.OpenButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WpfTestHost.FlushAsync();
                Assert.True(picker.PickerPopup.IsOpen);
                picker.Date.IsDropDownOpen = true;
                await WpfTestHost.FlushAsync();
                Assert.True(picker.Date.IsDropDownOpen);
                picker.Date.SelectedDate = new DateTime(2026, 12, 26);
                picker.Date.IsDropDownOpen = false;
                picker.Second.IsDropDownOpen = true;
                await WpfTestHost.FlushAsync();
                Assert.True(picker.PickerPopup.IsOpen);
                picker.Second.SelectedIndex = 21;
                picker.Second.IsDropDownOpen = false;
                picker.SetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WpfTestHost.FlushAsync();
                Assert.False(picker.PickerPopup.IsOpen);
                Assert.Equal("2026-12-26 09:45:21", vm.FilterPanel.FromTimestamp);
            }
            finally
            {
                view.FromPicker.PickerPopup.IsOpen = false;
                window.Close();
            }
        });

    private static MainViewModel CreateViewModel() =>
        TestMainViewModelFactory.Create(new StubLogFileRepository(), new StubLogGroupRepository(),
            new StubSettingsRepository(), new StubLogReaderService(), new StubSearchService(),
            new StubFileTailService(), new StubEncodingDetectionService());
}
