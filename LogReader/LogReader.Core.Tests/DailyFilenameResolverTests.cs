namespace LogReader.Core.Tests;

using LogReader.Core.Models;

public class DailyFilenameResolverTests
{
    private static readonly DateOnly Today = new(2026, 12, 3);

    [Theory]
    [InlineData("yyyyMMdd", "20261202", "20261203", "[0-9]{8}")]
    [InlineData("yyyy-MM-dd", "2026-12-02", "2026-12-03", "[0-9]{4}-[0-9]{2}-[0-9]{2}")]
    [InlineData("yyyy-MMM-dd", "2026-dec-02", "2026-Dec-03", "[0-9]{4}-[a-z]{3}-[0-9]{2}")]
    public void Resolve_ReplacesOnlyCapturedFilenameDate(string format, string seed, string expected, string regex)
    {
        var path = Path.Combine("logs", seed, $"file.{seed}.log");
        var rule = CreateRule($@"(?<=\.)(?<date>{regex})(?=\.log$)", format);
        var definition = Assert.IsType<DailyFilename>(DailyFilenameResolver.Match(path, rule));

        Assert.True(DailyFilenameResolver.TryResolve(path, definition, Today, out var result));
        Assert.Equal(Path.Combine("logs", seed, $"file.{expected}.log"), result);
    }

    [Theory]
    [InlineData("file.20260230.log", "(?<date>[0-9]{8})", "yyyyMMdd")]
    [InlineData("file.20261202.20261203.log", "(?<date>[0-9]{8})", "yyyyMMdd")]
    [InlineData("file.2026120220261203.log", "(?<date>[0-9]{8}){2}", "yyyyMMdd")]
    [InlineData("file.1202.log", "(?<date>[0-9]{4})", "MMdd")]
    [InlineData("file.20261202.log", "[0-9]{8}", "yyyyMMdd")]
    public void Match_RejectsInvalidOrAmbiguousDates(string filename, string regex, string format)
        => Assert.Null(DailyFilenameResolver.Match(filename, CreateRule(regex, format)));

    [Theory]
    [InlineData("2026-feb-30", "yyyy-MMM-dd")]
    [InlineData("2026-dec-02", "yyyy-MMMM-dd")]
    public void IsValid_RejectsInvalidDatesAndIncompatibleFormats(string seed, string format)
        => Assert.False(DailyFilenameResolver.IsValid($"file.{seed}.log", new(5, seed.Length, format)));

    [Fact]
    public void Match_RejectsDirectoryDate()
        => Assert.Null(DailyFilenameResolver.Match(
            Path.Combine("logs", "20261202", "file.log"), CreateRule("(?<date>[0-9]{8})", "yyyyMMdd")));

    [Fact]
    public void ConfiguredSelection_UsesSameDateForFollowedAndOrdinaryFiles()
    {
        var dailyPath = Path.GetFullPath(Path.Combine("logs", "file.20261202.log"));
        var ordinaryPath = Path.GetFullPath(Path.Combine("logs", "service.log"));
        var files = new[] { new ConfiguredLogFile("daily", dailyPath), new ConfiguredLogFile("ordinary", ordinaryPath) };
        var groups = new[] { new ConfiguredLogGroup("dashboard", "Dashboard", 0, null, LogGroupKind.Dashboard, ["daily", "ordinary"]) };
        var archiveRules = new[] { new ConfiguredDatePathPattern("archive", "Archive", "service.log", "service.log.{yyyyMMdd}") };
        var original = new ConfiguredLogCatalogSnapshot(1, groups, files, archiveRules);
        files[0] = files[0] with { DailyFilename = new(5, 8, "yyyyMMdd") };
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

    private static ReplacementPattern CreateRule(string find, string format)
        => new() { IsRegex = true, FindPattern = find, DailyFilenameDateFormat = format };
}
