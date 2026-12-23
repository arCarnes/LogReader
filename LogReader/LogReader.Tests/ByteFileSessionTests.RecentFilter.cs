namespace LogReader.Tests;

using System.IO;
using LogReader.App.ViewModels;

public sealed partial class ByteFileSessionTests
{
    [Theory]
    [InlineData("unchanged", false, "match 071")]
    [InlineData("append", false, "match 071")]
    [InlineData("replacement", false, "match replacement 001")]
    [InlineData("missing", false, "match 001")]
    [InlineData("changed", false, "match 001")]
    [InlineData("append", true, "match 112")]
    public Task FilteredRecentTabRestoresACompatibleFirstRow(string change, bool follow, string expected)
    {
        var rows = string.Concat(Enumerable.Range(1, 160).Select(i => $"match {i:D3}\nhidden\n"));
        var finalMatch = change is "missing" or "changed";
        return WithByteTabAsync(finalMatch ? rows + "match 161" : rows, async (vm, tab, ct) =>
        {
            await ApplyFilterAsync(vm, "^match .*\\d$", inverse: false, ct, regex: true);
            if (finalMatch)
            {
                tab.UpdateViewportLineCount(1);
                await tab.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                await tab.RequestScrollBy(160).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("match 161", tab.VisibleLines[0].Text);
            }
            else
            {
                await tab.RequestScrollBy(70).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("match 071", tab.VisibleLines[0].Text);
            }
            var file = tab.FilePath;
            await vm.CloseTabCommand.ExecuteAsync(tab).WaitAsync(TimeSpan.FromSeconds(5), ct);
            switch (change)
            {
                case "append":
                    await File.AppendAllTextAsync(file, "match 161\n", ct);
                    break;
                case "replacement":
                    var replacement = file + ".new";
                    await File.WriteAllTextAsync(replacement, rows.Replace("match ", "match replacement "), ct);
                    File.Move(file, file + ".old");
                    File.Move(replacement, file);
                    break;
                case "missing":
                    await File.AppendAllTextAsync(file, " dropped\n", ct);
                    break;
                case "changed":
                    await File.AppendAllTextAsync(file, " edited 2\n", ct);
                    break;
            }

            vm.GlobalAutoScrollEnabled = follow;
            var sawUnfiltered = false;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(vm.SelectedTab) || vm.SelectedTab is not { } selected)
                    return;
                selected.PropertyChanged += (_, _) =>
                    sawUnfiltered |= selected.ShowViewportContent && selected.VisibleLines.Any(row => row.Text == "hidden");
                sawUnfiltered |= selected.ShowViewportContent && selected.VisibleLines.Any(row => row.Text == "hidden");
            };
            await vm.OpenFilePathAsync(file, ct: ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
            var reopened = Assert.IsType<LogTabViewModel>(vm.SelectedTab);
            Assert.NotSame(tab, reopened);
            await WaitForStateAsync(reopened, () => reopened.ShowViewportContent, ct);
            Assert.True(reopened.IsFilterActive);
            Assert.Equal(expected, reopened.VisibleLines[0].Text);
            Assert.False(sawUnfiltered);
        });
    }
}
