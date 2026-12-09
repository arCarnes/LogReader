namespace LogReader.Core.Tests;

using LogReader.Core.Models;

public class DailyFilenameResolverTests
{
    private static readonly DateOnly Today = new(2026, 12, 3);

    [Theory]
    [InlineData("yyyyMMdd", "20261202", "20261203")]
    [InlineData("yyyy-MM-dd", "2026-12-02", "2026-12-03")]
    [InlineData("yyyy_MM_dd", "2026_12_02", "2026_12_03")]
    [InlineData("yyyy.MM.dd", "2024.02.29", "2026.12.03")]
    public void DetectAndResolve_ReplacesOnlyTheFilenameDate(string format, string seed, string expected)
    {
        var path = Path.Combine("logs", seed, $"file.log.{seed}");
        var definition = Assert.Single(DailyFilenameResolver.Detect(path));
        Assert.Equal(new DailyFilename(9, seed.Length, format), definition);

        Assert.True(DailyFilenameResolver.TryResolve(path, definition, Today, out var result));
        Assert.Equal(Path.Combine("logs", seed, $"file.log.{expected}"), result);
    }

    [Theory]
    [InlineData("file.20260230.log")]
    [InlineData("file.2025-02-29.log")]
    [InlineData("file.2026120220261203.log")]
    [InlineData("file.12026-12-02.log")]
    [InlineData("file.2026-12-021.log")]
    [InlineData("file.2026-12_02.log")]
    [InlineData("file.02-12-2026.log")]
    [InlineData("file.２０２６１２０２.log")]
    public void Detect_RejectsInvalidAndUnsupportedDates(string filename)
        => Assert.Empty(DailyFilenameResolver.Detect(filename));

    [Fact]
    public void Detect_ReturnsDistinctPositionsInFilenameOrder()
    {
        const string path = "file.20261202.2026-12-01.20261202.log";
        var candidates = DailyFilenameResolver.Detect(path);

        Assert.Equal([new DailyFilename(5, 8, "yyyyMMdd"), new(14, 10, "yyyy-MM-dd"), new(25, 8, "yyyyMMdd")], candidates);
        Assert.True(DailyFilenameResolver.TryResolve(path, candidates[2], new(2027, 1, 1), out var resolved));
        Assert.Equal("file.20261202.2026-12-01.20270101.log", resolved);
    }

    [Theory]
    [InlineData("2026-feb-30", "yyyy-MMM-dd")]
    [InlineData("2026-dec-02", "yyyy-MMMM-dd")]
    [InlineData("1202", "MMdd")]
    [InlineData("2026|12|02", "yyyy'|'MM'|'dd")]
    public void IsValid_RejectsInvalidDatesAndIncompatibleFormats(string seed, string format)
        => Assert.False(DailyFilenameResolver.IsValid($"file.{seed}.log", new(5, seed.Length, format)));

    [Fact]
    public void Detect_RejectsDirectoryDate()
        => Assert.Empty(DailyFilenameResolver.Detect(Path.Combine("logs", "20261202", "file.log")));

    [Fact]
    public void ConfiguredSelection_UsesSameDateForFollowedAndOrdinaryFiles()
    {
        var dailyPath = Path.GetFullPath(Path.Combine("logs", "file.20261202.log"));
        var ordinaryPath = Path.GetFullPath(Path.Combine("logs", "service.log"));
        var files = new[] { new ConfiguredLogFile("daily", dailyPath), new ConfiguredLogFile("ordinary", ordinaryPath) };
        var groups = new[] { new ConfiguredLogGroup("dashboard", "Dashboard", 0, null, LogGroupKind.Dashboard, ["daily", "ordinary"]) };
        var archiveRules = new[] { new ConfiguredDatePathPattern("archive", "Archive", "service.log", "service.log.{yyyyMMdd}") };
        var original = new ConfiguredLogCatalogSnapshot(1, groups, files, archiveRules);
        files[0] = files[0] with { DailyFilename = Assert.Single(DailyFilenameResolver.Detect(dailyPath)) };
        var snapshot = new ConfiguredLogCatalogSnapshot(1, groups, files, archiveRules);
        var resolver = new DashboardSelectionResolver();
        var dashboard = new ConfiguredLogTarget(ConfiguredLogTargetKind.Dashboard, "dashboard");
        var file = new ConfiguredLogTarget(ConfiguredLogTargetKind.LogFile, "daily");

        var current = resolver.Resolve(snapshot, new([dashboard], Today));
        var prior = resolver.Resolve(snapshot, new([dashboard], Today, dateOffsetDays: 1));
        var direct = resolver.Resolve(snapshot, new([file], Today));
        var currentDailyPath = Path.Combine(Path.GetDirectoryName(dailyPath)!, "file.20261203.log");

        Assert.NotEqual(original.Revision, snapshot.Revision);
        Assert.Equal([currentDailyPath, ordinaryPath], current.Files.Select(result => result.PhysicalPath));
        Assert.Equal([dailyPath, ordinaryPath + ".20261202"], prior.Files.Select(result => result.PhysicalPath));
        Assert.Equal(currentDailyPath, Assert.Single(direct.Files).PhysicalPath);
    }
}
