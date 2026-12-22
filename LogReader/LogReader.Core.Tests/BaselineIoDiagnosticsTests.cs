namespace LogReader.Core.Tests;

using LogReader.Core.Models;

public sealed class BaselineIoDiagnosticsTests
{
    [Fact]
    public async Task IntervalsKeepSourceRangesAndReportWorkThatCrossesMilestones()
    {
        const long start = 5L * 1024 * 1024 * 1024;
        var path = Path.GetFullPath("fixture.log");
        using var diagnostics = new BaselineIoDiagnostics([path]);
        var work = diagnostics.StartWork("index");
        try
        {
            await Task.Run(() =>
            {
                Assert.Same(diagnostics, BaselineIoDiagnostics.Current);
                diagnostics.Read("scan", path, start + 10, 10);
                diagnostics.Read("scan", path, start, 12);
                diagnostics.Read("scan", path, start, 2);
                diagnostics.Read("scan", path, start + 20, 0);
                diagnostics.Read("separate-probe", path, 0, 4);
                diagnostics.ChangeMappedStorage(0, 80);
            });

            var firstFrame = diagnostics.TakeInterval("first-frame", 0);
            var scan = Assert.Single(firstFrame.Reads, read => read.Operation == "scan");
            Assert.Equal(0, scan.Source);
            Assert.Equal(4, scan.Calls);
            Assert.Equal(24, scan.Bytes);
            Assert.Equal(4, scan.RepeatBytes);
            Assert.Equal(new BaselineIoDiagnostics.ByteRange(start, start + 20), Assert.Single(scan.Ranges));
            Assert.Equal(new BaselineIoDiagnostics.WorkSummary("index", 1, 0, 1, 1), Assert.Single(firstFrame.Work));
            Assert.Equal(80, firstFrame.Cache.MappedBytes);
        }
        finally
        {
            diagnostics.ChangeMappedStorage(80, 0);
            work.Dispose();
        }

        var afterFrame = diagnostics.TakeInterval("drained", 0);
        Assert.Empty(afterFrame.Reads);
        Assert.Equal(new BaselineIoDiagnostics.WorkSummary("index", 0, 1, 0, 1), Assert.Single(afterFrame.Work));
        Assert.Equal(new BaselineIoDiagnostics.CacheSummary(0, 0, 80, 0, 0, 1), afterFrame.Cache);
    }
}
