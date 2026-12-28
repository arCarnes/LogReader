namespace LogReader.App.ViewModels;

using System.Globalization;

public enum FilterTimeRange
{
    AllTime,
    LastFiveMinutes,
    LastFifteenMinutes,
    LastThirtyMinutes,
    LastHour,
    LastFourHours,
    Today,
    Custom
}

internal sealed record FilterTimeBounds(FilterTimeRange Range, string From, string To, string Display = "")
{
    public static FilterTimeBounds Resolve(FilterTimeRange range, string from, string to, TimeProvider clock)
    {
        if (range == FilterTimeRange.AllTime)
            return new(range, string.Empty, string.Empty);
        if (range == FilterTimeRange.Custom)
            return new(range, from, to);

        var zone = clock.LocalTimeZone;
        var now = clock.GetUtcNow();
        var end = TimeZoneInfo.ConvertTime(now, zone);
        var start = range == FilterTimeRange.Today
            ? StartOfDay(end.Date, zone)
            : TimeZoneInfo.ConvertTime(now.AddMinutes(range switch
            {
                FilterTimeRange.LastFiveMinutes => -5,
                FilterTimeRange.LastFifteenMinutes => -15,
                FilterTimeRange.LastThirtyMinutes => -30,
                FilterTimeRange.LastHour => -60,
                FilterTimeRange.LastFourHours => -240,
                _ => throw new ArgumentOutOfRangeException(nameof(range))
            }), zone);

        var format = start.Date == end.Date ? "HH:mm:ss" : "yyyy-MM-dd HH:mm:ss";
        if (start.Offset != end.Offset)
            format += " zzz";

        // Keep full precision and the offset for replay, including repeated local hours.
        return new(range,
            start.ToString("O", CultureInfo.InvariantCulture),
            end.ToString("O", CultureInfo.InvariantCulture),
            $"{start.ToString(format, CultureInfo.InvariantCulture)} – {end.ToString(format, CultureInfo.InvariantCulture)}");
    }

    private static DateTimeOffset StartOfDay(DateTime date, TimeZoneInfo zone)
    {
        // In some zones midnight is skipped or occurs twice.
        while (zone.IsInvalidTime(date))
            date = date.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(date) ? zone.GetAmbiguousTimeOffsets(date).Max() : zone.GetUtcOffset(date);
        return new DateTimeOffset(date, offset);
    }
}
