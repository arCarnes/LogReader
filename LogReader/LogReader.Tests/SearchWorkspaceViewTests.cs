using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using LogReader.App.Services;
using LogReader.App.Controls;
using LogReader.App.ViewModels;
using LogReader.App.Views;
using LogReader.Core.Models;

namespace LogReader.Tests;

public class SearchWorkspaceViewTests
{
    [Fact]
    public void GetSelectedHits_ReturnsSelectedHitsInDisplayOrder()
    {
        WpfTestHost.Run(() =>
        {
            var first = CreateHitRow(10, "ten");
            var second = CreateHitRow(20, "twenty");
            var third = CreateHitRow(30, "thirty");
            var listBox = CreateSearchHitsListBox(first, second, third);

            listBox.SelectedItems.Add(third);
            listBox.SelectedItems.Add(first);

            var lines = SearchWorkspaceView.GetSelectedHits(listBox).Select(row => row.Hit.LineText);

            Assert.Equal(new[] { "ten", "thirty" }, lines);
        });
    }

    [Fact]
    public void GetSelectedHits_StaleResultUsesCapturedText()
    {
        WpfTestHost.Run(() =>
        {
            var fileResult = CreateFileResult((42, "captured before rollover"));
            var token = FileGenerationToken.Create(1, 42);
            fileResult.SetGenerationCorrelation(
                new FileScanGenerationEvidence(token, FileGenerationCorrelation.Current),
                "original-tab",
                searchContentVersion: 1,
                encoding: FileEncoding.Utf8);
            fileResult.MarkGenerationStale();
            var row = fileResult.GetHitRow(0);
            var listBox = CreateSearchResultsListBox(row);
            listBox.SelectedItem = row;

            var lines = SearchWorkspaceView.GetSelectedHits(listBox).Select(row => row.Hit.LineText);

            Assert.Equal(FileGenerationCorrelation.Stale, fileResult.GenerationEvidence.Correlation);
            Assert.Equal(new[] { "captured before rollover" }, lines);
        });
    }

    [Fact]
    public void FileResult_StaleGenerationPublishesAccessibleWarningState()
    {
        var fileResult = CreateFileResult((42, "captured before rollover"));
        var changedProperties = new List<string?>();
        fileResult.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        fileResult.MarkGenerationStale();

        Assert.True(fileResult.IsGenerationStale);
        Assert.Contains("captured before the file changed", fileResult.GenerationStatusToolTip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("stale", fileResult.HeaderAccessibleName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nameof(FileSearchResultViewModel.IsGenerationStale), changedProperties);
        Assert.Contains(nameof(FileSearchResultViewModel.GenerationStatusToolTip), changedProperties);
        Assert.Contains(nameof(FileSearchResultViewModel.HeaderAccessibleName), changedProperties);
    }

    [Fact]
    public void FileResult_UnknownGenerationDoesNotShowStaleWarning()
    {
        var fileResult = CreateFileResult((42, "captured text"));

        fileResult.SetGenerationCorrelation(
            FileScanGenerationEvidence.Unknown,
            tabInstanceId: null,
            searchContentVersion: 0,
            encoding: FileEncoding.Utf8);

        Assert.False(fileResult.IsGenerationStale);
        Assert.Equal(string.Empty, fileResult.GenerationStatusToolTip);
        Assert.DoesNotContain("stale", fileResult.HeaderAccessibleName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetSelectedHits_LazyRowsPreserveSelectionBeyondPreviousCacheWindow()
    {
        WpfTestHost.Run(() =>
        {
            var fileResult = CreateDynamicFileResult(
                null,
                Enumerable.Range(1, 400)
                    .Select(index => ((long)index, $"line-{index}", MatchStart: 0, MatchLength: 4))
                    .ToArray());
            fileResult.IsExpanded = true;
            var rows = new SearchResultsFlatCollection();
            rows.Refresh(new[] { fileResult });
            var listBox = new ListBox
            {
                ItemsSource = rows,
                SelectionMode = SelectionMode.Extended,
                Width = 400,
                Height = 200
            };
            listBox.ApplyTemplate();
            listBox.Measure(new Size(400, 200));
            listBox.Arrange(new Rect(0, 0, 400, 200));
            listBox.UpdateLayout();
            listBox.SelectedIndex = 350;

            var lines = SearchWorkspaceView.GetSelectedHits(listBox).Select(row => row.Hit.LineText);

            Assert.Single(listBox.SelectedItems);
            Assert.Equal(new[] { "line-350" }, lines);
        });
    }

    [Fact]
    public void GetSelectedHits_StableRowsPreserveSelectionAndCopyBeyondTenThousandRows()
    {
        WpfTestHost.Run(() =>
        {
            var firstFileResult = CreateDynamicFileResult(
                null,
                Enumerable.Range(1, 6_000)
                    .Select(index => ((long)index, $"line-{index}", MatchStart: 0, MatchLength: 4))
                    .ToArray());
            var secondFileResult = CreateDynamicFileResult(
                null,
                Enumerable.Range(6_001, 6_000)
                    .Select(index => ((long)index, $"line-{index}", MatchStart: 0, MatchLength: 4))
                    .ToArray());
            firstFileResult.IsExpanded = true;
            secondFileResult.IsExpanded = true;
            var rows = new SearchResultsFlatCollection();
            rows.Refresh(new[] { firstFileResult, secondFileResult });
            var listBox = new ListBox
            {
                ItemsSource = rows,
                SelectionMode = SelectionMode.Extended,
                Width = 400,
                Height = 200
            };
            listBox.ApplyTemplate();
            listBox.Measure(new Size(400, 200));
            listBox.Arrange(new Rect(0, 0, 400, 200));
            listBox.UpdateLayout();
            listBox.SelectedIndex = 11_000;

            var lines = SearchWorkspaceView.GetSelectedHits(listBox).Select(row => row.Hit.LineText);

            Assert.Single(listBox.SelectedItems);
            Assert.Equal(new[] { "line-10999" }, lines);
        });
    }

    [Fact]
    public void HitRow_LineText_ExposesFullLongLine()
    {
        WpfTestHost.Run(() =>
        {
            var fullLine = new string('x', 2_100) + " tail";
            var hit = CreateHitRow(10, fullLine);

            Assert.Equal(fullLine, hit.Hit.LineText);
        });
    }

    [Fact]
    public void SearchResultTextBlock_HighlightsEveryMatchSpan()
    {
        WpfTestHost.Run(() =>
        {
            var textBlock = new SearchResultTextBlock
            {
                LineText = "first needle second needle",
                Matches = new[]
                {
                    new SearchMatchSpan { MatchStart = 6, MatchLength = 6 },
                    new SearchMatchSpan { MatchStart = 20, MatchLength = 6 }
                },
                MatchHighlightBrush = Brushes.Yellow,
                IsMatchHighlightingEnabled = true
            };

            var highlightedRuns = textBlock.Inlines
                .OfType<Run>()
                .Where(run => ReferenceEquals(run.Background, Brushes.Yellow))
                .Select(run => run.Text)
                .ToArray();

            Assert.Equal(["needle", "needle"], highlightedRuns);
        });
    }

    [Fact]
    public void SearchResultTextBlock_DisabledHighlighting_RendersPlainText()
    {
        WpfTestHost.Run(() =>
        {
            var textBlock = new SearchResultTextBlock
            {
                LineText = "needle",
                Matches = new[] { new SearchMatchSpan { MatchStart = 0, MatchLength = 6 } },
                MatchHighlightBrush = Brushes.Yellow,
                IsMatchHighlightingEnabled = false
            };

            var run = Assert.Single(textBlock.Inlines.OfType<Run>());
            Assert.Equal("needle", run.Text);
            Assert.Null(run.Background);
        });
    }

    [Fact]
    public void SearchResultTextBlock_ZeroWidthMatch_RendersPlainTextWithoutInvisibleHighlightRun()
    {
        WpfTestHost.Run(() =>
        {
            var textBlock = new SearchResultTextBlock
            {
                LineText = "error here",
                Matches = new[] { new SearchMatchSpan { MatchStart = 0, MatchLength = 0 } },
                MatchHighlightBrush = Brushes.Yellow,
                IsMatchHighlightingEnabled = true
            };

            var run = Assert.IsType<Run>(Assert.Single(textBlock.Inlines));
            Assert.Equal("error here", run.Text);
            Assert.Null(run.Background);
        });
    }

    [Fact]
    public void GetSelectedHits_ZeroWidthMatch_UsesCapturedLineText()
    {
        WpfTestHost.Run(() =>
        {
            var row = CreateHitRow(7, "error here", matchStart: 0, matchLength: 0);
            var listBox = CreateSearchResultsListBox(row);
            listBox.SelectedItem = row;

            var lines = SearchWorkspaceView.GetSelectedHits(listBox).Select(row => row.Hit.LineText);

            Assert.Equal(new[] { "error here" }, lines);
        });
    }

    [Fact]
    public void SearchResultTextBlock_ClampsAndMergesInvalidOverlappingSpans()
    {
        WpfTestHost.Run(() =>
        {
            var textBlock = new SearchResultTextBlock
            {
                LineText = "abcdef",
                Matches = new[]
                {
                    new SearchMatchSpan { MatchStart = -2, MatchLength = 4 },
                    new SearchMatchSpan { MatchStart = 1, MatchLength = 4 },
                    new SearchMatchSpan { MatchStart = 6, MatchLength = 2 }
                },
                MatchHighlightBrush = Brushes.Yellow,
                IsMatchHighlightingEnabled = true
            };

            var highlightedRun = Assert.Single(textBlock.Inlines
                .OfType<Run>(), run => ReferenceEquals(run.Background, Brushes.Yellow));
            Assert.Equal("abcde", highlightedRun.Text);
        });
    }

    [Fact]
    public void GetSelectedHits_ReturnsFullLineTextForLongSelectedHits()
    {
        WpfTestHost.Run(() =>
        {
            var fullLine = new string('x', 2_100) + " tail";
            var hit = CreateHitRow(10, fullLine);
            var listBox = CreateSearchHitsListBox(hit);
            listBox.SelectedItem = hit;

            var lines = SearchWorkspaceView.GetSelectedHits(listBox).Select(row => row.Hit.LineText);

            Assert.Equal(new[] { fullLine }, lines);
        });
    }

    [Fact]
    public void TryPrepareSelectionForContextMenu_SelectsOnlyClickedUnselectedHit()
    {
        WpfTestHost.Run(() =>
        {
            var first = CreateHitRow(10, "ten");
            var second = CreateHitRow(20, "twenty");
            var third = CreateHitRow(30, "thirty");
            var listBox = CreateSearchHitsListBox(first, second, third);
            listBox.SelectedItems.Add(first);
            listBox.SelectedItems.Add(third);

            var changed = SearchWorkspaceView.TryPrepareSelectionForContextMenu(
                listBox,
                second);

            Assert.True(changed);
            Assert.Single(listBox.SelectedItems);
            Assert.Same(second, listBox.SelectedItem);
        });
    }

    [Fact]
    public void TryPrepareSelectionForContextMenu_PreservesExistingMultiSelectionForSelectedHit()
    {
        WpfTestHost.Run(() =>
        {
            var first = CreateHitRow(10, "ten");
            var second = CreateHitRow(20, "twenty");
            var third = CreateHitRow(30, "thirty");
            var listBox = CreateSearchHitsListBox(first, second, third);
            listBox.SelectedItems.Add(first);
            listBox.SelectedItems.Add(third);

            var changed = SearchWorkspaceView.TryPrepareSelectionForContextMenu(
                listBox,
                third);

            Assert.False(changed);
            Assert.Equal(2, listBox.SelectedItems.Count);
            Assert.Contains(first, listBox.SelectedItems.Cast<SearchResultHitRowViewModel>());
            Assert.Contains(third, listBox.SelectedItems.Cast<SearchResultHitRowViewModel>());
        });
    }

    [Fact]
    public void GetNavigableSelectedHit_ReturnsSelectedItem()
    {
        WpfTestHost.Run(() =>
        {
            var first = CreateHitRow(10, "ten");
            var second = CreateHitRow(20, "twenty");
            var listBox = CreateSearchHitsListBox(first, second);
            listBox.SelectedItem = second;

            var hit = SearchWorkspaceView.GetNavigableSelectedHit(listBox);

            Assert.Same(second.Hit, hit);
        });
    }

    [Fact]
    public void CopySelectedHitsAsync_DoesNotStartWhenNothingIsSelected()
    {
        WpfTestHost.Run(() =>
        {
            var listBox = CreateSearchHitsListBox(CreateHitRow(10, "ten"));

            var copy = SearchWorkspaceView.CopySelectedHitsAsync(listBox);

            Assert.Null(copy);
        });
    }

    [Fact]
    public void TryCollapseCurrentResults_CollapsesSelectedHitOwner()
    {
        WpfTestHost.Run(() =>
        {
            var fileResult = CreateFileResult((10, "ten"), (20, "twenty"));
            fileResult.IsExpanded = true;
            var listBox = CreateSearchResultsListBox(fileResult.HeaderRow, fileResult.GetHitRow(0), fileResult.GetHitRow(1));
            listBox.SelectedItem = fileResult.GetHitRow(1);

            var collapsed = SearchWorkspaceView.TryCollapseCurrentResults(listBox);

            Assert.True(collapsed);
            Assert.False(fileResult.IsExpanded);
        });
    }

    [Fact]
    public void TryCollapseCurrentResults_CollapsesSelectedHeaderOwner()
    {
        WpfTestHost.Run(() =>
        {
            var fileResult = CreateFileResult((10, "ten"));
            fileResult.IsExpanded = true;
            var listBox = CreateSearchResultsListBox(fileResult.HeaderRow, fileResult.GetHitRow(0));
            listBox.SelectedItem = fileResult.HeaderRow;

            var collapsed = SearchWorkspaceView.TryCollapseCurrentResults(listBox);

            Assert.True(collapsed);
            Assert.False(fileResult.IsExpanded);
        });
    }

    [Fact]
    public void CollapseAllResults_CollapsesEveryExpandedGroup()
    {
        WpfTestHost.Run(() =>
        {
            var first = CreateFileResult((10, "ten"), (20, "twenty"));
            var second = CreateFileResult((30, "thirty"));
            first.IsExpanded = true;
            second.IsExpanded = true;
            var listBox = CreateSearchResultsListBox(
                first.HeaderRow,
                first.GetHitRow(0),
                first.GetHitRow(1),
                second.HeaderRow,
                second.GetHitRow(0));

            var collapsed = SearchWorkspaceView.CollapseAllResults(listBox);

            Assert.True(collapsed);
            Assert.False(first.IsExpanded);
            Assert.False(second.IsExpanded);
        });
    }

    [Fact]
    public void CollapseAllResults_DoesNotThrowWhenFlattenedRowsRefreshDuringCollapse()
    {
        WpfTestHost.Run(() =>
        {
            List<FileSearchResultViewModel> results = [];
            var visibleRows = new SearchResultsFlatCollection();
            void RefreshRows() => visibleRows.Refresh(results);

            var first = CreateDynamicFileResult(RefreshRows, (10, "ten"));
            var second = CreateDynamicFileResult(RefreshRows, (20, "twenty"));
            first.IsExpanded = true;
            second.IsExpanded = true;
            results = [first, second];
            RefreshRows();

            var listBox = new ListBox
            {
                ItemsSource = visibleRows,
                SelectionMode = SelectionMode.Extended,
                Width = 400,
                Height = 200
            };

            listBox.ApplyTemplate();
            listBox.Measure(new Size(400, 200));
            listBox.Arrange(new Rect(0, 0, 400, 200));
            listBox.UpdateLayout();

            var collapsed = SearchWorkspaceView.CollapseAllResults(listBox);

            Assert.True(collapsed);
            Assert.False(first.IsExpanded);
            Assert.False(second.IsExpanded);
        });
    }

    [Fact]
    public void SearchResultsFlatCollection_IndexesLargeExpandedResultSet()
    {
        WpfTestHost.Run(() =>
        {
            var results = Enumerable.Range(0, 1_000)
                .Select(index =>
                {
                    var result = CreateFileResult((index + 1, $"hit {index}"));
                    result.IsExpanded = true;
                    return result;
                })
                .ToList();
            var visibleRows = new SearchResultsFlatCollection();

            visibleRows.Refresh(results);

            var target = results[750];
            var headerIndex = visibleRows.IndexOf(target.HeaderRow);
            var hitRow = target.GetHitRow(0);
            var hitIndex = visibleRows.IndexOf(hitRow);

            Assert.Equal(1_500, headerIndex);
            Assert.Equal(1_501, hitIndex);
            Assert.Same(target.HeaderRow, visibleRows[headerIndex]);
            Assert.Same(hitRow, visibleRows[hitIndex]);
        });
    }

    [Fact]
    public void GetParentObject_ReturnsContentParentForRunSources()
    {
        WpfTestHost.Run(() =>
        {
            var textBlock = new TextBlock();
            var run = new Run("ten");
            textBlock.Inlines.Add(run);

            var parent = SearchWorkspaceView.GetParentObject(run);

            Assert.Same(textBlock, parent);
        });
    }

    private static SearchResultHitRowViewModel CreateHitRow(long lineNumber, string lineText)
    {
        var fileResult = CreateFileResult((lineNumber, lineText, 0, lineText.Length));
        return fileResult.GetHitRow(0);
    }

    private static SearchResultHitRowViewModel CreateHitRow(long lineNumber, string lineText, int matchStart, int matchLength)
    {
        var fileResult = CreateFileResult((lineNumber, lineText, matchStart, matchLength));
        return fileResult.GetHitRow(0);
    }

    private static ListBox CreateSearchHitsListBox(params SearchResultHitRowViewModel[] hits)
        => CreateSearchResultsListBox(hits);

    private static ListBox CreateSearchResultsListBox(params SearchResultsRowViewModel[] rows)
    {
        var listBox = new ListBox
        {
            ItemsSource = rows,
            SelectionMode = SelectionMode.Extended,
            Width = 400,
            Height = 200
        };

        listBox.ApplyTemplate();
        listBox.Measure(new Size(400, 200));
        listBox.Arrange(new Rect(0, 0, 400, 200));
        listBox.UpdateLayout();

        return listBox;
    }

    private static FileSearchResultViewModel CreateFileResult(params (long LineNumber, string LineText)[] hits)
        => CreateDynamicFileResult(
            null,
            hits.Select(hit => (hit.LineNumber, hit.LineText, MatchStart: 0, MatchLength: hit.LineText.Length)).ToArray());

    private static FileSearchResultViewModel CreateFileResult(params (long LineNumber, string LineText, int MatchStart, int MatchLength)[] hits)
        => CreateDynamicFileResult(null, hits);

    private static FileSearchResultViewModel CreateDynamicFileResult(Action? stateChanged, params (long LineNumber, string LineText)[] hits)
        => CreateDynamicFileResult(
            stateChanged,
            hits.Select(hit => (hit.LineNumber, hit.LineText, MatchStart: 0, MatchLength: hit.LineText.Length)).ToArray());

    private static FileSearchResultViewModel CreateDynamicFileResult(
        Action? stateChanged,
        params (long LineNumber, string LineText, int MatchStart, int MatchLength)[] hits)
    {
        return new FileSearchResultViewModel(
            new SearchResult
            {
                FilePath = $@"C:\logs\{Guid.NewGuid():N}.log",
                Hits = hits
                    .Select(hit => new SearchHit
                    {
                        LineNumber = hit.LineNumber,
                        LineText = hit.LineText,
                        MatchStart = hit.MatchStart,
                        MatchLength = hit.MatchLength
                    })
                    .ToList()
            },
            new WorkspaceContextStub(),
            stateChanged: stateChanged);
    }

    private sealed class WorkspaceContextStub : ILogWorkspaceContext
    {
        public string? ActiveScopeDashboardId => null;

        public bool IsDashboardLoading => false;

        public LogTabViewModel? SelectedTab => null;

        public IReadOnlyList<LogTabViewModel> GetAllTabs() => Array.Empty<LogTabViewModel>();

        public IReadOnlyList<LogTabViewModel> GetFilteredTabsSnapshot() => Array.Empty<LogTabViewModel>();

        public IReadOnlyList<string> GetSearchResultFileOrderSnapshot() => Array.Empty<string>();

        public IReadOnlyList<string> GetAllOpenTabsExecutionFileOrderSnapshot(string? scopeDashboardId)
            => Array.Empty<string>();

        public WorkspaceScopeSnapshot GetActiveScopeSnapshot()
            => new(WorkspaceScopeKey.FromDashboardId(null), Array.Empty<WorkspaceOpenTabSnapshot>(), Array.Empty<WorkspaceScopeMemberSnapshot>());

        public Task<FileEncoding> ResolveFilterFileEncodingAsync(string filePath, string? scopeDashboardId, CancellationToken ct = default)
            => Task.FromResult(FileEncoding.Utf8);

        public LogFilterSession.FilterSnapshot? GetApplicableCurrentTabFilterSnapshot(SearchDataMode sourceMode)
            => null;

        public LogFilterSession.FilterSnapshot? GetApplicableAllOpenTabsFilterSnapshot(string filePath, SearchDataMode sourceMode)
            => null;

        public IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot> GetApplicableAllOpenTabsFilterSnapshots(SearchDataMode sourceMode)
            => new Dictionary<string, LogFilterSession.FilterSnapshot>(StringComparer.OrdinalIgnoreCase);

        public void UpdateRecentTabFilterSnapshot(string filePath, string? scopeDashboardId, LogFilterSession.FilterSnapshot? snapshot)
        {
        }

        public Task RunViewActionAsync(Func<Task> operation, string failureCaption = "WeezTail Error")
            => operation();

        public Task NavigateToLineAsync(
            string filePath,
            long lineNumber,
            bool disableAutoScroll = false,
            bool suppressDuringDashboardLoad = false)
            => Task.CompletedTask;
    }
}
