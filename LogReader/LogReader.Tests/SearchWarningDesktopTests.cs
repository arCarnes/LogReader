namespace LogReader.Tests;

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LogReader.App.Services;
using LogReader.App.Views;

public sealed class SearchWarningDesktopTests
{
    [Theory]
    [Trait("Category", "InteractiveDesktop")]
    [InlineData("escape")]
    [InlineData("approve")]
    [InlineData("retire")]
    public Task Warning_UsesOwnerAndDefaultsToStopping(string action)
        => WpfTestHost.RunAsync(async () =>
        {
            InteractiveDesktop.RequireAvailable();
            var owner = new Window { Width = 550, Height = 300 };
            Application.Current.MainWindow = owner;
            WpfTestHost.ShowHidden(owner);
            using var retirement = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var prompt = new SearchWarning("Large number of search results", "Continue?",
                    "Stop and clear results", "Continue searching");
                var inspect = owner.Dispatcher.InvokeAsync(() =>
                {
                    var dialog = Assert.Single(Application.Current.Windows.OfType<SearchWarningWindow>());
                    try
                    {
                        Assert.Same(owner, dialog.Owner);
                        Assert.Same(dialog.CancelButton, FocusManager.GetFocusedElement(dialog));
                        if (action == "retire")
                        {
                            retirement.Cancel();
                            return;
                        }

                        if (action == "approve")
                            dialog.ContinueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        else
                            AccessKeyManager.ProcessKey(PresentationSource.FromVisual(dialog), "\x1b", false);
                        Assert.False(dialog.IsVisible);
                    }
                    catch
                    {
                        if (dialog.IsVisible) dialog.Close();
                        throw;
                    }
                }, DispatcherPriority.ApplicationIdle);
                var approved = SearchWarning.Confirm(prompt, retirement.Token);
                await inspect.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(action == "approve", approved);
                Assert.Equal(action == "retire", retirement.IsCancellationRequested);
            }
            finally
            {
                owner.Close();
            }
        });
}
