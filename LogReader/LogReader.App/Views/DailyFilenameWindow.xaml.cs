namespace LogReader.App.Views;

using System.Windows;
using System.Windows.Controls;
using LogReader.App.Services;

public partial class DailyFilenameWindow : Window
{
    internal DailyFilenameWindow(IReadOnlyList<DailyFilenameChoice> choices)
    {
        InitializeComponent();
        RulePicker.ItemsSource = choices;
        RulePicker.SelectedIndex = 0;
    }

    internal int SelectedIndex => RulePicker.SelectedIndex;

    private void RulePicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RulePicker.SelectedItem is not DailyFilenameChoice choice)
            return;

        TodayPath.Text = choice.TodayPath;
        PreviousPath.Text = choice.PreviousPath;
    }

    private void Follow_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedIndex >= 0)
            DialogResult = true;
    }
}
