namespace LogReader.App.Views;

using System.Windows;
using LogReader.App.Services;

public partial class SearchWarningWindow : Window
{
    internal SearchWarningWindow(SearchWarning warning)
    {
        InitializeComponent();
        Title = warning.Title;
        Message.Text = warning.Message;
        CancelButton.Content = warning.CancelLabel;
        ContinueButton.Content = warning.ContinueLabel;
    }

    private void Continue_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
