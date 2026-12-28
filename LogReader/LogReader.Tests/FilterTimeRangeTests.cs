namespace LogReader.Tests;

using LogReader.App.ViewModels;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

public class FilterTimeRangeTests
{
    private sealed class Clock(DateTimeOffset now, TimeZoneInfo zone) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => zone;
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(FilterTimeRange.LastFiveMinutes, 5)]
    [InlineData(FilterTimeRange.LastFifteenMinutes, 15)]
    [InlineData(FilterTimeRange.LastThirtyMinutes, 30)]
    [InlineData(FilterTimeRange.LastHour, 60)]
    [InlineData(FilterTimeRange.LastFourHours, 240)]
    [InlineData(FilterTimeRange.Today, 600)]
    public async Task PresetMatchesTypedBoundsOnMixedLog(FilterTimeRange choice, int minutes)
    {
        var now = new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);
        var start = now.AddMinutes(-minutes);
        var bounds = FilterTimeBounds.Resolve(choice, "ignored", "ignored", new Clock(now, TimeZoneInfo.Utc));
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllLinesAsync(file,
            [
                $"{start.AddTicks(-1):O} before",
                $"{start:O} first",
                "09:59:00 no date",
                $"{now:O} last",
                $"{now.AddTicks(1):O} after"
            ]);

            var service = new SearchService();
            async Task<IReadOnlyList<int>> Filter(string from, string to)
            {
                var request = SearchRequest.Create("", false, false, [file], SearchRequestSourceMode.SnapshotAndTail,
                    SearchRequestUsage.FilterApply, from, to);
                var result = await service.FilterFileAsync(file, request, FileEncoding.Utf8);
                Assert.Null(result.Error);
                return result.MatchingLineNumbers;
            }

            var manual = await Filter($"{start:yyyy-MM-ddTHH:mm:ss}Z", "2026-12-27T10:00:00Z");
            Assert.Equal([2, 4], manual);
            Assert.Equal(manual, await Filter(bounds.From, bounds.To));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Theory]
    [InlineData(3, 8, 7, "2026-03-08T01:45:00-05:00", "2026-03-08T00:00:00-05:00")]
    [InlineData(11, 1, 6, "2026-11-01T01:45:00-04:00", "2026-11-01T00:00:00-04:00")]
    public void DurationsUseElapsedTimeAndTodayUsesLocalMidnight(int month, int day, int hour, string from, string midnight)
    {
        var clock = new Clock(new DateTimeOffset(2026, month, day, hour, 0, 0, TimeSpan.Zero),
            TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));
        var last = FilterTimeBounds.Resolve(FilterTimeRange.LastFifteenMinutes, "", "", clock);
        var today = FilterTimeBounds.Resolve(FilterTimeRange.Today, "", "", clock);
        Assert.True(TimestampParser.TryBuildRange(last.From, last.To, out var range, out _));
        Assert.True(range.From!.Value.Value.EqualsExact(DateTimeOffset.Parse(from)));
        Assert.Equal(clock.Now, range.To!.Value.Value);
        Assert.True(DateTimeOffset.Parse(today.From).EqualsExact(DateTimeOffset.Parse(midnight)));
    }

    [Fact]
    public Task ApplyFreezesBoundsUntilReappliedAndCustomCopiesExactInterval()
        => WpfTestHost.RunAsync(async () =>
        {
            var root = Directory.CreateTempSubdirectory("WeezTail-Range-");
            try
            {
                using var paths = AppPaths.BeginTestScope(rootPath: root.FullName);
                var search = new StubSearchService();
                using var vm = TestMainViewModelFactory.Create(new StubLogFileRepository(), new StubLogGroupRepository(),
                    new StubSettingsRepository(), new StubLogReaderService(), search, new StubFileTailService(), new StubEncodingDetectionService());
                await vm.InitializeAsync();
                await vm.OpenFilePathAsync(@"C:\test\preset.log");
                var clock = new Clock(new DateTimeOffset(2026, 12, 27, 0, 5, 0, TimeSpan.Zero).AddTicks(1234), TimeZoneInfo.Utc);
                using var panel = new FilterPanelViewModel(search, vm, clock: clock);
                var tab = Assert.IsType<LogTabViewModel>(vm.SelectedTab);
                Assert.Equal(FilterTimeRange.AllTime, panel.TimeRange);
                panel.TimeRange = FilterTimeRange.LastFifteenMinutes;
                await panel.ApplyFilterCommand.ExecuteAsync(null);
                var frozen = tab.CaptureActiveFilterSnapshot()!.FilterRequest!;
                Assert.Equal("2026-12-26 23:50:00 – 2026-12-27 00:05:00", panel.AppliedTimeRangeText);
                clock.Now = clock.Now.AddMinutes(10);
                panel.TimeRange = FilterTimeRange.Custom;
                Assert.Equal(frozen.FromTimestamp, panel.FromTimestamp);
                Assert.Equal(frozen.ToTimestamp, panel.ToTimestamp);
                Assert.Equal("2026-12-27T00:05:00.0001234+00:00", panel.ToTimestamp);
                await panel.ApplyFilterCommand.ExecuteAsync(null);
                Assert.Equal(frozen.FromTimestamp, tab.CaptureActiveFilterSnapshot()!.FilterRequest!.FromTimestamp);

                panel.TimeRange = FilterTimeRange.LastFifteenMinutes;
                await panel.ApplyFilterCommand.ExecuteAsync(null);
                Assert.Equal("00:00:00 – 00:15:00", panel.AppliedTimeRangeText);
                panel.Query = "ERROR";
                panel.TimeRange = FilterTimeRange.AllTime;
                await panel.ApplyFilterCommand.ExecuteAsync(null);
                var textOnly = tab.CaptureActiveFilterSnapshot()!.FilterRequest!;
                Assert.Equal("ERROR", textOnly.Query);
                Assert.Null(textOnly.FromTimestamp);
                Assert.Null(textOnly.ToTimestamp);
            }
            finally
            {
                root.Delete(recursive: true);
            }
        });
}
