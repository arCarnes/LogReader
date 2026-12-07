using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using LogReader.App.ViewModels;
using LogReader.App.Views;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

namespace LogReader.Tests;

public partial class SearchPanelViewModelTests
{
    [Theory]
    [InlineData("cancel")]
    [InlineData("source")]
    [InlineData("target")]
    public Task DiskSearch_PublishesCompletedFilesPreservesTheSelectedHitAndDrainsOnCancel(string cancelBy)
        => RunSearchTestAsync(async () =>
        {
            string[] paths = [@"C:\logs\first.log", @"C:\logs\quick.log", @"C:\logs\last.log"];
            var timeout = TimeSpan.FromSeconds(5);
            var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lastRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lastStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var lastCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = new ConcurrentDictionary<string, SearchRequest>(StringComparer.OrdinalIgnoreCase);
            var search = new SearchService(async (path, request, _, ct) =>
            {
                requests.TryAdd(path, request);
                if (path == paths[0])
                    await firstRelease.Task.WaitAsync(ct);
                if (path == paths[2])
                {
                    using var registration = ct.Register(() => lastCanceled.TrySetResult());
                    lastStarted.TrySetResult();
                    // Simulate a disk operation that returns after cancellation is requested.
                    await lastRelease.Task;
                }
                return new SearchResult
                {
                    FilePath = path,
                    Hits = [new SearchHit { LineNumber = 1, LineText = "needle", MatchLength = 6 }]
                };
            });
            var vm = CreateMainViewModel(new StubLogFileRepository(), new StubLogGroupRepository(), new StubSettingsRepository(), search);
            await vm.InitializeAsync();
            foreach (var path in paths)
                await vm.OpenFilePathAsync(path);

            var panel = vm.SearchPanel;
            panel.TargetMode = SearchFilterTargetMode.AllOpenTabs;
            panel.Query = "needle";
            var view = new SearchWorkspaceView { DataContext = vm };
            var window = new Window { Content = view, Width = 900, Height = 600 };
            WpfTestHost.ShowHidden(window);
            var execution = panel.ExecuteSearchCommand.ExecuteAsync(null);
            try
            {
                await WaitForCoverageAsync("1 of 3 files searched");
                await lastStarted.Task.WaitAsync(timeout);
                Assert.True(panel.IsSearching);
                Assert.Equal(paths[1], Assert.Single(panel.Results).FilePath);
                var list = (ListBox)view.FindName("SearchResultsList");
                var hit = Assert.Single(list.Items.OfType<SearchResultHitRowViewModel>());
                list.SelectedItem = hit;
                var changes = new List<NotifyCollectionChangedAction>();
                panel.VisibleRows.CollectionChanged += (_, args) => changes.Add(args.Action);

                panel.Query = "draft query";
                firstRelease.TrySetResult();
                await WaitForCoverageAsync("2 of 3 files searched");
                Assert.Contains("needle", panel.StatusText);
                Assert.Equal(paths.Take(2), panel.Results.Select(result => result.FilePath));
                Assert.Same(hit, list.SelectedItem);

                Assert.Equal([NotifyCollectionChangedAction.Add], changes);
                switch (cancelBy)
                {
                    case "source":
                        panel.SearchDataMode = SearchDataMode.Tail;
                        break;
                    case "target":
                        panel.TargetMode = SearchFilterTargetMode.CurrentTab;
                        break;
                    default:
                        panel.SearchActionButtonCommand.Execute(null);
                        break;
                }
                const string cancelled = "Search cancelled. 2 of 3 files searched";
                Assert.Contains(cancelled, panel.StatusText);
                Assert.Contains(cancelled, panel.ResultsHeaderText);
                if (cancelBy == "source")
                    panel.SearchDataMode = SearchDataMode.DiskSnapshot;
                if (cancelBy == "target")
                    panel.TargetMode = SearchFilterTargetMode.AllOpenTabs;
                await lastCanceled.Task.WaitAsync(timeout);
                Assert.False(execution.IsCompleted);
                Assert.False(panel.ExecuteSearchCommand.CanExecute(null));
                lastRelease.TrySetResult();
                await execution.WaitAsync(timeout);
                Assert.True(panel.ExecuteSearchCommand.CanExecute(null));
                Assert.False(panel.IsSearching);
                Assert.Contains(cancelled, panel.StatusText);
                Assert.Equal(paths.Take(2), panel.Results.Select(result => result.FilePath));
                Assert.Same(hit, list.SelectedItem);
                Assert.Equal(paths.Length, requests.Count);
                Assert.All(requests.Values, request =>
                {
                    Assert.Equal("needle", request.Query);
                    Assert.Equal(paths, request.FilePaths);
                });
            }
            finally
            {
                panel.CancelSearchCommand.Execute(null);
                firstRelease.TrySetResult();
                lastRelease.TrySetResult();
                try { await WpfTestHost.DrainOwnedWorkAsync(execution); }
                finally { window.Close(); }
            }

            async Task WaitForCoverageAsync(string coverage)
            {
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Changed(object? sender, PropertyChangedEventArgs args)
                {
                    if (panel.StatusText.Contains(coverage, StringComparison.Ordinal))
                        ready.TrySetResult();
                }
                panel.PropertyChanged += Changed;
                try
                {
                    Changed(null, new PropertyChangedEventArgs(nameof(panel.StatusText)));
                    await ready.Task.WaitAsync(timeout);
                }
                finally { panel.PropertyChanged -= Changed; }
            }
        });
}
