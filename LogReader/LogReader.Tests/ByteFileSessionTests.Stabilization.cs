namespace LogReader.Tests;

using System.IO;
using System.Text;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

public sealed partial class ByteFileSessionTests
{
    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 0)]
    [InlineData(false, false, 24)]
    [InlineData(true, false, 47)]
    [InlineData(false, true, 24)]
    [InlineData(true, true, 47)]
    public Task ResultCommandDisplaysOversizedMatch(bool filtered, bool utf16, int page)
    {
        const string before = "visible before\n";
        const string match = "unique-destination";
        Encoding encoding = utf16 ? new UnicodeEncoding(false, true) : new UTF8Encoding(true);
        var width = utf16 ? 2 : 1;
        var lead = "visible é🙂 ";
        var prefix = encoding.GetPreamble().Length + encoding.GetByteCount(before + lead);
        var padding = page == 0 ? 0 : (page * ByteWindowReader.PageBytes - prefix) / width - 2;
        var row = lead + new string('x', padding) + match + new string('x', (3 * 1024 * 1024 / width) - padding);
        return WithByteTabAsync(before + row + "\nhidden after\nvisible after\n", async (vm, tab, ct) =>
        {
            if (filtered)
                await ApplyFilterAsync(vm, "visible", inverse: false, ct);

            vm.SearchPanel.Query = match;
            vm.SearchPanel.TargetMode = SearchFilterTargetMode.CurrentTab;
            vm.SearchPanel.SearchDataMode = SearchDataMode.DiskSnapshot;
            await vm.SearchPanel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
            var result = Assert.Single(vm.SearchPanel.Results);
            var hit = Assert.Single(result.Hits);
            Assert.Equal(lead.Length + padding, hit.OriginalMatchStart ?? hit.MatchStart);
            await result.NavigateToHitCommand.ExecuteAsync(hit).WaitAsync(TimeSpan.FromSeconds(5), ct);

            var fragment = Assert.Single(tab.VisibleLines, row => row.SourceFragment != null);
            Assert.Contains(match, fragment.Text);
            Assert.True(tab.IsByteRowSelected(fragment));

            tab.UpdateViewportLineCount(1);
            await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var resized = Assert.Single(tab.VisibleLines);
            Assert.Equal(fragment.SourceFragment, resized.SourceFragment);
            Assert.True(tab.IsByteRowSelected(resized));
            string? copied = null;
            await tab.CopySelectedLinesAsync(text => copied = text, ct);
            Assert.Equal(row, copied);
        }, fileEncoding: encoding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PendingOversizedHitCannotReplaceNewerSelection(bool supersedeNavigation)
    {
        var row = new string('x', 3 * 1024 * 1024) + " hit-destination";
        return WithByteTabAsync("first\nsecond\n" + row + "\nlast\n", async (vm, tab, ct) =>
        {
            vm.SearchPanel.Query = "hit-destination";
            vm.SearchPanel.TargetMode = SearchFilterTargetMode.CurrentTab;
            await vm.SearchPanel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
            var result = Assert.Single(vm.SearchPanel.Results);
            var hit = Assert.Single(result.Hits);

            var gate = tab.ActiveSession.DebugLineIndexLock;
            Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Task pending = Task.CompletedTask, resize = Task.CompletedTask;
            try
            {
                pending = result.NavigateToHitCommand.ExecuteAsync(hit);
                Assert.False(pending.IsCompleted);
                Assert.True(tab.SelectByteRow(tab.VisibleLines[1], extend: false, toggle: false));
                if (supersedeNavigation)
                {
                    tab.UpdateViewportLineCount(2);
                    resize = tab.SynchronizeViewportCapacityAsync();
                    Assert.False(resize.IsCompleted);
                }
            }
            finally
            {
                gate.Release();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(pending, resize));
            }

            string? copied = null;
            await tab.CopySelectedLinesAsync(text => copied = text, ct);
            Assert.Equal("second", copied);
        });
    }

    [Theory]
    [InlineData("dense", false)]
    [InlineData("dense", true)]
    [InlineData("sparse", false)]
    public Task FilteredSelectionProjectsAppliedRanksAcrossBlocks(string query, bool inverse)
    {
        static string Row(int n) => $"row {n:D5} {(n % 4 != 0 ? "dense" : "other")} {(n % 400 == 0 ? "sparse" : "other")}";
        bool Included(int n) => Row(n).Contains(query, StringComparison.Ordinal) != inverse;
        var rows = Enumerable.Range(1, 9_000).Where(Included).ToArray();
        var tail = new StubFileTailService();
        return WithByteTabAsync(string.Concat(Enumerable.Range(1, 9_000).Select(n => Row(n) + "\n")), async (vm, tab, ct) =>
        {
            await ApplyFilterAsync(vm, query, inverse, ct);
            var saved = tab.CaptureActiveFilterSnapshot()!;
            tab.UpdateViewportLineCount(5);
            await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            var first = Array.FindLastIndex(rows, n => n < 4_096);
            await tab.NavigateToLineAsync(rows[first - 2]).WaitAsync(TimeSpan.FromSeconds(5), ct);

            var old = tab.VisibleLines[0];
            Assert.Equal(first - 2L, old.FilteredRank);
            Assert.True(tab.SelectByteRow(old, extend: false, toggle: false));
            Assert.True(tab.SelectByteRow(tab.VisibleLines[2], extend: false, toggle: true));
            await tab.RequestScrollBy(1).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.True(tab.SelectByteRow(tab.VisibleLines[3], extend: true, toggle: true));
            var expected = new[] { rows[first - 2] }.Concat(rows.Skip(first).Take(3)).ToArray();
            await AssertCopyAsync(expected);

            tab.UpdateViewportLineCount(3);
            await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(tab.IsByteRowSelected(old));
            Assert.Equal(new long?[] { first - 1, first, first + 1 }, tab.VisibleLines.Select(row => row.FilteredRank));
            Assert.Equal(new[] { rows[first], rows[first + 1] },
                tab.VisibleLines.Where(tab.IsByteRowSelected).Select(row => (int)row.DisplayLineNumber!.Value));
            await AssertCopyAsync(expected);

            var append = Row(9_001) + "\n";
            var size = tab.FileSizeBytes + append.Length;
            await File.AppendAllTextAsync(tab.FilePath, append, ct);
            tail.RaiseLinesAppended(tab.FilePath);
            await WaitForStateAsync(tab, () => tab.ActiveByteFilterMap?.EvaluatedEnd == size, ct);
            await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(tab.HasCopyableSelection);
            Assert.Equal(rows.Length + (Included(9_001) ? 1 : 0), tab.DisplayLineCount);
            await tab.ClearFilterAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.All(tab.VisibleLines, row => Assert.Null(row.FilteredRank));
            Assert.True(await tab.RestoreFilterSnapshotAsync(saved, ct));
            Assert.False(tab.HasCopyableSelection);
            Assert.Equal(rows.Length + (Included(9_001) ? 1 : 0), tab.DisplayLineCount);
            Assert.All(tab.VisibleLines, row => Assert.NotNull(row.FilteredRank));

            async Task AssertCopyAsync(int[] expectedRows)
            {
                string? copied = null;
                await tab.CopySelectedLinesAsync(text => copied = text, ct);
                Assert.Equal(string.Join(Environment.NewLine, expectedRows.Select(Row)), copied);
            }
        }, tailService: tail);
    }

    [Fact]
    public Task MonitoringSplitCrlfDoesNotDuplicateTheCompletedRowOrInsertAnEmptyRow()
    {
        var tail = new StubFileTailService();
        return WithByteTabAsync("match-before\nmatch-completed\r", async (vm, tab, ct) =>
        {
            var panel = vm.SearchPanel;
            panel.Query = "^";
            panel.IsRegex = true;
            panel.SearchDataMode = SearchDataMode.DiskSnapshot;
            panel.TargetMode = SearchFilterTargetMode.CurrentTab;
            await panel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
            var result = Assert.Single(panel.Results);
            Assert.Equal(2, result.HitCount);
            panel.StartMonitoringNewMatchesCommand.Execute(null);
            Assert.True(panel.IsMonitorNewMatchesChecked);
            await File.AppendAllTextAsync(tab.FilePath, "\nmatch-next\n", ct);
            tail.RaiseLinesAppended(tab.FilePath);
            await WaitForStateAsync(panel, () => result.Hits.Any(hit => hit.LineText == "match-next"), ct);
            Assert.Equal(new[] { "match-before", "match-completed", "match-next" }, result.Hits.Select(hit => hit.LineText));
            Assert.Equal(new long[] { 1, 2, 3 }, result.Hits.Select(hit => hit.LineNumber));
        }, tailService: tail);
    }

    [Theory]
    [InlineData("truncate")]
    [InlineData("encoding")]
    [InlineData("merged-start")]
    public Task CapturedByteResultRejectsChangedSourceAndPreservesClipboard(string change)
    {
        const string first = "earlier";
        var row = "captured target " + new string('x', 8192);
        var tail = new StubFileTailService();
        var messages = new StubMessageBoxService();
        return WithByteTabAsync(first + "\n" + row, async (vm, tab, ct) =>
        {
            var clipboard = new RecordingClipboard();
            clipboard.SetText("previous clipboard");
            using var panel = new SearchPanelViewModel(new SearchService(), vm, uiDispatcher: WpfUiDispatcher.Instance,
                clipboard: clipboard)
            {
                Query = "captured target",
                TargetMode = SearchFilterTargetMode.CurrentTab,
                SearchDataMode = SearchDataMode.DiskSnapshot
            };
            try
            {
                await panel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                var result = Assert.Single(panel.Results);
                var hit = Assert.Single(result.Hits);
                Assert.True(result.GetHitForCopy(hit).LineTextTruncated);

                if (change == "encoding")
                {
                    tab.Encoding = FileEncoding.Ansi;
                    await WaitForStateAsync(tab, () => tab.ActiveSession.ReadableSnapshot?.Encoding == FileEncoding.Ansi &&
                        tab.ShowViewportContent, ct);
                }
                else
                {
                    await using (var writer = new FileStream(tab.FilePath, FileMode.Open, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (change == "truncate")
                            writer.SetLength(first.Length + 1 + 128);
                        else
                        {
                            writer.Position = first.Length;
                            writer.WriteByte((byte)' ');
                        }
                    }
                    if (change == "truncate")
                    {
                        tail.RaiseLinesAppended(tab.FilePath);
                        await WaitForStateAsync(tab, () => tab.FileSizeBytes == first.Length + 1 + 128 &&
                            tab.ShowViewportContent, ct);
                    }
                }

                await result.NavigateToHitCommand.ExecuteAsync(hit).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("Search Result Navigation Failed", messages.LastCaption);
                Assert.False(tab.HasCopyableSelection);
                await panel.CopyAllResultsCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("previous clipboard", clipboard.Text);
            }
            finally
            {
                panel.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(panel.ShutdownTask);
            }
        }, messages, tail);
    }

    [Theory]
    [InlineData(false, 0, "", "\n", true)]
    [InlineData(true, 0, "", "\r\n", true)]
    [InlineData(false, 8_192, "\r", "\n", true)]
    [InlineData(true, 3 * 1024 * 1024, "\r", "\n", true)]
    [InlineData(false, 3 * 1024 * 1024, "", "\r\n", true)]
    [InlineData(true, 0, "", "-changed\n", false)]
    [InlineData(false, 8192, "", "-changed\n", false)]
    public Task ResultCommandValidatesEofTerminatorChanges(bool filtered, int padding, string originalEnding, string append,
        bool shouldNavigate)
    {
        var row = "match-eof " + new string('x', padding);
        var initial = "match-before\n" + row + originalEnding;
        var tail = new StubFileTailService();
        var messages = new StubMessageBoxService();
        return WithByteTabAsync(initial, async (vm, tab, ct) =>
        {
            if (filtered)
                await ApplyFilterAsync(vm, "match-", inverse: false, ct);
            var clipboard = new RecordingClipboard();
            using var panel = new SearchPanelViewModel(new SearchService(), vm, uiDispatcher: WpfUiDispatcher.Instance,
                clipboard: clipboard)
            {
                Query = "match-eof",
                TargetMode = SearchFilterTargetMode.CurrentTab,
                SearchDataMode = SearchDataMode.DiskSnapshot
            };
            try
            {
                await panel.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                var result = Assert.Single(panel.Results);
                var hit = Assert.Single(result.Hits);
                var before = tab.ActiveSession.ReadableSnapshot!.Value;
                await File.AppendAllTextAsync(tab.FilePath, append, ct);
                tail.RaiseLinesAppended(tab.FilePath);
                await WaitForStateAsync(tab, () => tab.FileSizeBytes == before.RawLength + append.Length, ct);
                if (filtered)
                    await WaitForStateAsync(tab, () => tab.ActiveByteFilterMap?.EvaluatedEnd == before.RawLength + append.Length, ct);
                await WaitForStateAsync(tab, () => tab.ShowViewportContent, ct);
                await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);

                await result.NavigateToHitCommand.ExecuteAsync(hit).WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (!shouldNavigate)
                {
                    Assert.Equal("Search Result Navigation Failed", messages.LastCaption);
                    Assert.False(tab.HasCopyableSelection);
                    if (padding > 0)
                    {
                        clipboard.SetText("previous clipboard");
                        await panel.CopyAllResultsCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                        Assert.Equal("previous clipboard", clipboard.Text);
                    }
                    return;
                }

                Assert.True(tab.HasCopyableSelection);
                string? copied = null;
                await tab.CopySelectedLinesAsync(text => copied = text, ct);
                Assert.Equal(row, copied);
                await panel.CopyAllResultsCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(row, clipboard.Text);
                Assert.Single(result.Hits);
                if (filtered)
                    Assert.Equal(2, tab.DisplayLineCount);
            }
            finally
            {
                panel.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(panel.ShutdownTask);
            }
        }, messages, tail);
    }
}
