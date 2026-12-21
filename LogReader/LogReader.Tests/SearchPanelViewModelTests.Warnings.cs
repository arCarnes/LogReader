namespace LogReader.Tests;

using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.App.Views;
using LogReader.Testing;
using LogReader.Core.Models;

public partial class SearchPanelViewModelTests
{
    [Theory]
    [InlineData("approve")]
    [InlineData("decline")]
    [InlineData("replace")]
    [InlineData("shutdown")]
    public Task SearchWarning_DecisionBelongsToOneSearch(string decision)
        => RunSearchTestAsync(async () =>
        {
            const string path = @"C:\logs\warning.log";
            var search = new RecordingSearchService();
            var main = CreateMainViewModel(new StubLogFileRepository(), new StubLogGroupRepository(),
                new StubSettingsRepository { Settings = new AppSettings { MaxSearchResultsPerFile = 0 } }, search);
            await main.InitializeAsync();
            await main.OpenFilePathAsync(path);
            var prompts = new List<SearchWarning>();
            Task? replacement = null;
            SearchPanelViewModel? panel = null;
            bool Confirm(SearchWarning warning, CancellationToken token)
            {
                Assert.True(WpfUiDispatcher.Instance.CheckAccess());
                prompts.Add(warning);
                if (decision == "replace")
                {
                    panel!.Query = "new";
                    replacement = panel.ExecuteSearchCommand.ExecuteAsync(null);
                }
                if (decision == "shutdown")
                    panel!.BeginShutdown();
                return decision == "approve";
            }

            panel = new SearchPanelViewModel(search, main, uiDispatcher: TestUiDispatcher.Current, confirmWarning: Confirm)
            {
                Query = "error",
                CaseSensitive = true
            };
            search.SearchFilesAsyncHandler = async (request, _, ct) =>
            {
                if (request.Query == "new")
                    return [CreateSearchResult(path, 1, "new")];

                var checkpoint = Assert.IsType<SearchResultCheckpoint>(request.ResultCheckpoint);
                await Task.Run(async () =>
                {
                    await checkpoint.ReportAsync(path, 100_000);
                    await checkpoint.ReportAsync(path, 100_001);
                    await checkpoint.ReportAsync(path, 101_000);
                });
                // A late completion must not repopulate a retired search.
                return [CreateSearchResult(path, 1, "error")];
            };
            try
            {
                await panel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
                if (replacement != null)
                    await replacement.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Single(prompts);
                Assert.Contains(100_001.ToString("N0"), prompts[0].Message);
                Assert.Equal("Stop and clear results", prompts[0].CancelLabel);
                Assert.True(panel.CaseSensitive);
                Assert.Equal(decision == "replace" ? "new" : "error", panel.Query);
                if (decision is "shutdown" or "decline")
                    Assert.Empty(panel.Results);
                else
                    Assert.Equal(panel.Query, Assert.Single(panel.Results).GetHitRow(0).Hit.LineText);

                if (decision is "approve" or "decline")
                {
                    Assert.False(panel.IsSearching);
                    await panel.ExecuteSearchCommand.ExecuteAsync(null);
                    Assert.Equal(2, prompts.Count);
                }
            }
            finally
            {
                panel.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(panel.ShutdownTask);
            }
        });

    [Theory]
    [InlineData("approve")]
    [InlineData("decline")]
    [InlineData("shutdown")]
    [InlineData("rotate")]
    public Task SearchWarning_MonitoringChecksAfterMergingAndKeepsApprovalUntilFreshSearch(string action)
        => RunSearchTestAsync(async () =>
        {
            const string path = @"C:\logs\warning.log";
            const int threshold = SearchResultCheckpoint.Threshold;
            var snapshot = new SearchResult
            {
                FilePath = path,
                EvaluatedThroughLine = threshold,
                Hits = Enumerable.Range(1, threshold).Select(i => new SearchHit { LineNumber = i, LineText = "hit" }).ToList()
            };
            var search = new RecordingSearchService
            {
                NextResults = [snapshot],
                SearchFileRangeAsyncHandler = (file, request, _, _, _) => Task.FromResult(new SearchResult
                {
                    FilePath = file,
                    Hits = Enumerable.Range((int)request.StartLineNumber!.Value,
                        (int)(request.EndLineNumber!.Value - request.StartLineNumber.Value + 1))
                        .Select(i => new SearchHit { LineNumber = i, LineText = "hit" }).ToList()
                })
            };
            var main = CreateMainViewModel(new StubLogFileRepository(), new StubLogGroupRepository(),
                new StubSettingsRepository { Settings = new AppSettings { MaxSearchResultsPerFile = 0 } }, search,
                new RecordingLogReaderService(Enumerable.Repeat("hit", threshold + 3)));
            await main.InitializeAsync();
            await main.OpenFilePathAsync(path);
            var tab = main.SelectedTab!;
            tab.TotalLines = threshold;
            var prompts = new List<SearchWarning>();
            var prompted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SearchPanelViewModel? panel = null;
            panel = new SearchPanelViewModel(search, main, uiDispatcher: TestUiDispatcher.Current,
                confirmWarning: (warning, _) =>
                {
                    prompts.Add(warning);
                    if (action == "shutdown")
                        panel!.BeginShutdown();
                    else if (action == "rotate")
                        tab.TotalLines = 0;
                    else
                        tab.TotalLines = threshold + 2;
                    prompted.TrySetResult();
                    return action != "decline";
                }) { Query = "hit" };
            try
            {
                await panel.ExecuteSearchCommand.ExecuteAsync(null);
                Assert.Empty(prompts);
                panel.ToggleMonitoringNewMatchesCommand.Execute(null);
                tab.TotalLines = threshold + 1;
                await prompted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Contains((threshold + 1).ToString("N0"), Assert.Single(prompts).Message);

                if (action == "approve")
                {
                    await WaitForConditionAsync(() => panel.Results.Single().HitCount == threshold + 2);
                    panel.StopMonitoringNewMatchesCommand.Execute(null);
                    panel.ToggleMonitoringNewMatchesCommand.Execute(null);
                    tab.TotalLines = threshold + 3;
                    await WaitForConditionAsync(() => panel.Results.Single().HitCount == threshold + 3);
                    Assert.Single(prompts);
                    Assert.Equal(threshold + 3, panel.Results.Single().GetHitRow(threshold + 2).Hit.LineNumber);
                }
                else if (action == "rotate")
                {
                    await WaitForConditionAsync(() => !panel.IsMonitoringNewMatches);
                    Assert.Contains("Monitoring stopped", panel.ResultsHeaderText);
                }
                else
                {
                    Assert.False(panel.IsMonitoringNewMatches);
                    if (action == "decline")
                    {
                        Assert.Empty(panel.Results);
                        Assert.False(panel.IsMonitorNewMatchesVisible);
                        Assert.Equal("hit", panel.Query);
                    }
                }
            }
            finally
            {
                panel.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(panel.ShutdownTask);
            }
        });

    [Fact]
    public Task SearchWarning_DialogDefaultsToStopping()
        => WpfTestHost.RunAsync(() =>
        {
            var window = new SearchWarningWindow(new SearchWarning("Title", "Message", "Stop", "Continue"));
            try
            {
                Assert.True(window.CancelButton.IsDefault);
                Assert.True(window.CancelButton.IsCancel);
                Assert.Equal("Stop", window.CancelButton.Content);
                Assert.Equal("Continue", window.ContinueButton.Content);
            }
            finally { window.Close(); }
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(12_499_999, false, false)]
    [InlineData(12_500_000, true, false)]
    [InlineData(12_500_001, true, false)]
    [InlineData(49_999_999, true, false)]
    [InlineData(50_000_000, true, true)]
    [InlineData(50_000_001, true, true)]
    public void CopyWarning_CountsUtf16AndSeparators(int characters, bool expected, bool strong)
    {
        const string first = "a\U0001F604";
        var warning = SearchPanelViewModel.GetCopyWarning([
            new SearchHit { LineText = first },
            new SearchHit { LineText = "…", LineTextTruncated = true,
                FullLineLength = characters - 3 - Environment.NewLine.Length }
        ]);
        Assert.Equal(expected, warning != null);
        Assert.Equal(strong, warning?.Message.Contains("memory") == true);
    }

    [Fact]
    public void CopyWarning_RejectsOversizeBeforeAllocating()
    {
        var hit = new SearchHit { FullLineLength = 800_000_000, LineTextTruncated = true };
        Assert.Throws<InvalidOperationException>(() => SearchPanelViewModel.GetCopyWarning([hit, hit, hit]));
    }
}
