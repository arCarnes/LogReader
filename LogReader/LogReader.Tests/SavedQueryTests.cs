namespace LogReader.Tests;

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.App.Views;
using LogReader.Infrastructure.Repositories;

public class SavedQueryTests
{
    [Theory]
    [InlineData(650)]
    [InlineData(1100)]
    public Task Recall_ChangesOnlyTheDestinationQuery(int width)
        => WpfTestHost.RunAsync(async () =>
        {
            using var vm = CreateViewModel();
            var view = new SearchWorkspaceView { DataContext = vm };
            view.FilterExpander.IsExpanded = true;
            vm.SearchPanel.Query = "search";
            vm.SearchPanel.TargetMode = SearchFilterTargetMode.AllOpenTabs;
            vm.SearchPanel.SearchDataMode = SearchDataMode.Tail;
            vm.SearchPanel.CaseSensitive = true;
            vm.FilterPanel.Query = "filter";
            vm.FilterPanel.IsRegex = true;
            vm.FilterPanel.ExcludeMatches = true;
            vm.FilterPanel.TimeRange = FilterTimeRange.LastFifteenMinutes;
            view.Measure(new Size(width, 550));
            view.Arrange(new Rect(0, 0, width, 550));
            await WpfTestHost.FlushAsync();

            Assert.True(view.SearchSavedButton.ActualWidth > 0);
            Assert.True(view.FilterSavedButton.ActualWidth > 0);
            Assert.True(view.SearchSavedButton.Padding.Left > view.SearchSavedButton.Padding.Right);
            Assert.Equal(view.SearchSavedButton.Padding, view.FilterSavedButton.Padding);
            Assert.True(view.SearchBox.ActualWidth > 0);
            Assert.True(view.FilterQueryBox.ActualWidth > 0);
            SavedQuery[] entries = [new("error|timeout", "Errors"), new("warning")];
            var filterMenu = view.CreateSavedMenu(view.FilterSavedButton, entries);
            var item = Assert.IsType<MenuItem>(filterMenu.Items[2]);
            Assert.Equal("Errors", Assert.IsType<TextBlock>(item.Header).Text);
            Assert.Equal("error|timeout", item.ToolTip);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WpfTestHost.FlushAsync();

            Assert.Equal("error|timeout", vm.FilterPanel.Query);
            Assert.Equal("search", vm.SearchPanel.Query);
            Assert.True(vm.FilterPanel.IsRegex);
            Assert.True(vm.FilterPanel.ExcludeMatches);
            Assert.Equal(FilterTimeRange.LastFifteenMinutes, vm.FilterPanel.TimeRange);
            Assert.False(vm.FilterPanel.IsApplying);

            var searchMenu = view.CreateSavedMenu(view.SearchSavedButton, entries);
            ((MenuItem)searchMenu.Items[3]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            await WpfTestHost.FlushAsync();
            Assert.Equal("warning", vm.SearchPanel.Query);
            Assert.Equal("error|timeout", vm.FilterPanel.Query);
            Assert.Equal(SearchFilterTargetMode.AllOpenTabs, vm.SearchPanel.TargetMode);
            Assert.Equal(SearchDataMode.Tail, vm.SearchPanel.SearchDataMode);
            Assert.True(vm.SearchPanel.CaseSensitive);
            Assert.False(vm.SearchPanel.IsSearching);
            vm.SearchPanel.CaseSensitive = false;
            Assert.Equal("warning", vm.SearchPanel.Query);
        });

    [Fact]
    public Task Manage_PreservesDraftsAndFlagsDuplicateText()
        => WpfTestHost.RunAsync(async () =>
        {
            var root = Directory.CreateTempSubdirectory("WeezTail-queries-");
            var path = Path.Combine(root.FullName, "queries.json");
            var repository = new JsonSavedQueryRepository(path);
            SavedQuery[] entries = [new("one"), new("two")];
            var editor = new SavedQueriesWindow(repository, entries, null);
            try
            {
                await repository.SaveAsync(entries);
                editor.NameBox.Text = "First";
                editor.QueryBox.Text = "  changed  ";
                editor.Entries.SelectedIndex = 1;
                editor.NameBox.Text = "Second";
                editor.QueryBox.Text = "  changed  ";
                await editor.SaveAsync();
                Assert.Contains("identical", editor.ErrorText.Text);
                Assert.All(editor.Entries.Items.Cast<SavedQueriesWindow.Draft>(), entry => Assert.True(entry.HasConflict));
                Assert.Equal("First", editor.NameBox.Text);
                Assert.Equal("  changed  ", editor.QueryBox.Text);
                editor.Entries.SelectedIndex = 1;
                Assert.Equal("Second", editor.NameBox.Text);
                Assert.Equal("  changed  ", editor.QueryBox.Text);
                using (File.Create(path + ".tmp"))
                {
                    await editor.DeleteSelectedAsync();
                    Assert.Contains("Could not save", editor.ErrorText.Text);
                    Assert.Equal(1, editor.Entries.SelectedIndex);
                    Assert.Equal(entries, await repository.LoadAsync());
                }
                await editor.DeleteSelectedAsync();
                Assert.Equal(entries[0], Assert.Single(await repository.LoadAsync()));
                Assert.Equal("First", editor.NameBox.Text);
                Assert.Equal("  changed  ", editor.QueryBox.Text);
                Assert.False(Assert.IsType<SavedQueriesWindow.Draft>(editor.Entries.SelectedItem).HasConflict);
            }
            finally
            {
                editor.Close();
                root.Delete(recursive: true);
            }
        });

    [Fact]
    [Trait("Category", "InteractiveDesktop")]
    public Task SharedLibrary_SavesRenamesAndEditsAcrossMenus()
        => WpfTestHost.RunAsync(async () =>
        {
            InteractiveDesktop.RequireAvailable();
            using var vm = CreateViewModel();
            var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            var repository = new JsonSavedQueryRepository(Path.Combine(root, "queries.json"));
            var view = new SearchWorkspaceView(repository) { DataContext = vm };
            view.FilterExpander.IsExpanded = true;
            var owner = new Window { Content = view, Width = 1050, Height = 600 };
            try
            {
                WpfTestHost.ShowHidden(owner);
                Assert.True(view.SearchSavedButton.IsVisible);
                Assert.True(view.FilterSavedButton.IsVisible);
                vm.SearchPanel.Query = "timeout";
                await WpfTestHost.FlushAsync();
                await EditAsync(view, view.SearchSavedButton, 0, editor =>
                {
                    editor.NameBox.Text = "Database";
                    return editor.SaveAsync();
                });
                foreach (var button in new[] { view.SearchSavedButton, view.FilterSavedButton })
                {
                    await view.ShowSavedMenuAsync(button);
                    var openMenu = Assert.IsType<ContextMenu>(button.ContextMenu);
                    Assert.True(openMenu.IsOpen);
                    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    openMenu.Closed += (_, _) => closed.TrySetResult();
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.False(openMenu.IsOpen);
                    Assert.Null(button.ContextMenu);
                }
                await view.ShowSavedMenuAsync(view.FilterSavedButton);
                var menu = view.FilterSavedButton.ContextMenu;
                Assert.True(menu.IsOpen);
                Assert.True(view.FilterSavedButton.IsTabStop);
                Assert.True(((MenuItem)menu.Items[2]).Focus());
                Assert.True(((MenuItem)menu.Items[2]).MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                ((MenuItem)menu.Items[2]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.IsOpen = false;
                await WpfTestHost.FlushAsync();
                Assert.Equal("timeout", vm.FilterPanel.Query);

                await EditAsync(view, view.FilterSavedButton, 0, editor =>
                {
                    Assert.Equal("Database", editor.NameBox.Text);
                    Assert.Equal("Rename", editor.SaveButton.Content);
                    editor.NameBox.Text = "Canceled";
                    editor.Close();
                    return Task.CompletedTask;
                });
                Assert.Equal("Database", Assert.Single(await repository.LoadAsync()).Name);
                await EditAsync(view, view.FilterSavedButton, 0, editor =>
                {
                    editor.NameBox.Text = "Network";
                    return editor.SaveAsync();
                });
                await EditAsync(view, view.SearchSavedButton, 4, editor =>
                {
                    Assert.Equal("Network", editor.NameBox.Text);
                    editor.QueryBox.Text = "timeout|disconnect";
                    return editor.SaveAsync();
                });
                Assert.Equal(new SavedQuery("timeout|disconnect", "Network"), Assert.Single(await repository.LoadAsync()));
                Assert.Equal("timeout", vm.SearchPanel.Query);
                Assert.Equal("timeout", vm.FilterPanel.Query);
                await ExerciseDraftsAsync(view, repository, root);
                await EditAsync(view, view.FilterSavedButton, 4, async editor =>
                {
                    await editor.DeleteSelectedAsync();
                    Assert.Empty(editor.Entries.Items);
                    Assert.False(editor.SaveButton.IsEnabled);
                    Assert.Empty(await repository.LoadAsync());
                    editor.Close();
                });
                Assert.Empty(await repository.LoadAsync());
                await view.ShowSavedMenuAsync(view.SearchSavedButton);
                var emptyMenu = view.SearchSavedButton.ContextMenu;
                Assert.False(((MenuItem)emptyMenu.Items[4]).IsEnabled);
                emptyMenu.IsOpen = false;
            }
            finally
            {
                owner.Close();
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        });

    private static async Task ExerciseDraftsAsync(SearchWorkspaceView view, JsonSavedQueryRepository repository, string root)
    {
        var original = new SavedQuery("timeout|disconnect", "Network");
        var other = new SavedQuery("other", "Other");
        await repository.SaveAsync([original, other]);
        await EditAsync(view, view.SearchSavedButton, 0, async editor =>
        {
            editor.NameBox.Text = "New name";
            editor.QueryBox.Text = original.Text;
            await editor.SaveAsync();
            Assert.Contains("Network", editor.Notice.Text);
            Assert.Equal("Rename", editor.SaveButton.Content);
            Assert.True(editor.QueryBox.IsReadOnly);
            editor.KeepEditingButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(editor.QueryBox.IsReadOnly);
            Assert.Equal("New name", editor.NameBox.Text);
            await editor.SaveAsync();
            Assert.Equal(original, (await repository.LoadAsync())[0]);
            await editor.SaveAsync();
        });
        var renamed = original with { Name = "New name" };
        Assert.Equal(new[] { renamed, other }, await repository.LoadAsync());

        await EditAsync(view, view.FilterSavedButton, 5, editor =>
        {
            editor.NameBox.Text = "Canceled";
            editor.Entries.SelectedIndex = 1;
            editor.Close();
            return Task.CompletedTask;
        });
        Assert.Equal(new[] { renamed, other }, await repository.LoadAsync());
        await EditAsync(view, view.SearchSavedButton, 5, async editor =>
        {
            editor.NameBox.Text = "First";
            editor.Entries.SelectedIndex = 1;
            editor.QueryBox.Text = "  second  ";
            editor.Entries.SelectedIndex = 0;
            Assert.Equal("First", editor.NameBox.Text);
            using (File.Create(Path.Combine(root, "queries.json.tmp")))
            {
                await editor.SaveAsync();
                Assert.Contains("Could not save", editor.ErrorText.Text);
                Assert.Equal(new[] { renamed, other }, await repository.LoadAsync());
            }
            await editor.SaveAsync();
        });
        Assert.Equal(new[] { renamed with { Name = "First" }, other with { Text = "  second  " } },
            await repository.LoadAsync());
        await EditAsync(view, view.FilterSavedButton, 5, async editor =>
        {
            editor.NameBox.Text = "Updated";
            editor.Entries.SelectedIndex = 1;
            await editor.DeleteSelectedAsync();
            Assert.Equal(renamed with { Name = "First" }, Assert.Single(await repository.LoadAsync()));
            Assert.Equal("Updated", editor.NameBox.Text);
            await editor.SaveAsync();
        });
        Assert.Equal(renamed with { Name = "Updated" }, Assert.Single(await repository.LoadAsync()));
    }

    [Fact]
    [Trait("Category", "InteractiveDesktop")]
    public Task StalledEditor_DeadlineClosesModalDialogAndDrainsInspection()
        => WpfTestHost.RunAsync(async () =>
        {
            InteractiveDesktop.RequireAvailable();
            using var vm = CreateViewModel();
            var view = new SearchWorkspaceView { DataContext = vm };
            var owner = new Window { Content = view, Width = 1050, Height = 600 };
            var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                WpfTestHost.ShowHidden(owner);
                vm.SearchPanel.Query = "timeout";
                await WpfTestHost.FlushAsync();
                var item = (MenuItem)view.CreateSavedMenu(view.SearchSavedButton, []).Items[0];
                var drained = false;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await Assert.ThrowsAsync<TimeoutException>(() => InspectDialogAsync(item, async editor =>
                {
                    deadline.Cancel();
                    await released.Task;
                    drained = true;
                }, deadline.Token, () => released.TrySetResult()));
                Assert.True(drained);
                Assert.Empty(Application.Current.Windows.OfType<SavedQueriesWindow>());
            }
            finally
            {
                released.TrySetResult();
                owner.Close();
            }
        });

    private static async Task EditAsync(SearchWorkspaceView view, Button button, int index, Func<SavedQueriesWindow, Task> edit)
    {
        await view.ShowSavedMenuAsync(button);
        var menu = button.ContextMenu;
        var item = (MenuItem)menu.Items[index];
        menu.IsOpen = false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await InspectDialogAsync(item, edit, deadline.Token);
    }

    private static async Task InspectDialogAsync(MenuItem item, Func<SavedQueriesWindow, Task> edit,
        CancellationToken deadline, Action? release = null)
    {
        var finished = false;
        using var registration = deadline.Register(() => item.Dispatcher.InvokeAsync(() =>
        {
            if (finished)
                return;
            release?.Invoke();
            foreach (var dialog in Application.Current.Windows.OfType<SavedQueriesWindow>().ToArray())
                dialog.Close();
        }, DispatcherPriority.Send));
        var inspect = item.Dispatcher.InvokeAsync(async () =>
        {
            var editor = Assert.Single(Application.Current.Windows.OfType<SavedQueriesWindow>());
            try
            {
                await edit(editor);
            }
            finally
            {
                if (editor.IsVisible)
                    editor.Close();
            }
        }, DispatcherPriority.ApplicationIdle);
        try
        {
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        }
        finally
        {
            finished = true;
            release?.Invoke();
            if (inspect.Status == DispatcherOperationStatus.Pending)
                inspect.Abort();
            else
                await WpfTestHost.DrainOwnedWorkAsync(inspect.Task.Unwrap());
        }
        if (deadline.IsCancellationRequested)
            throw new TimeoutException("The saved query editor did not close before the deadline.");
        Assert.Equal(DispatcherOperationStatus.Completed, inspect.Status);
    }

    private static MainViewModel CreateViewModel() =>
        TestMainViewModelFactory.Create(new StubLogFileRepository(), new StubLogGroupRepository(),
            new StubSettingsRepository(), new StubLogReaderService(), new StubSearchService(),
            new StubFileTailService(), new StubEncodingDetectionService());
}
