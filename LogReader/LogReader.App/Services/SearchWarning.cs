namespace LogReader.App.Services;

using System.Windows;
using LogReader.App.Views;

internal sealed record SearchWarning(string Title, string Message, string CancelLabel, string ContinueLabel)
{
    internal static bool Confirm(SearchWarning warning, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return false;

        var dialog = new SearchWarningWindow(warning);
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            dialog.Owner = owner;

        // A modal dialog pumps the dispatcher. Its search may be retired while it is open.
        using var registration = token.Register(() => dialog.Dispatcher.InvokeAsync(() =>
        {
            if (dialog.IsVisible)
                dialog.Close();
        }));
        return dialog.ShowDialog() == true && !token.IsCancellationRequested;
    }
}
