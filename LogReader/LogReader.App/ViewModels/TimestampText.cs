namespace LogReader.App.ViewModels;

using System.Globalization;
using LogReader.Core;

internal static class TimestampText
{
    public static string ChangeDateMode(string text, bool includeDate, DateTime today, string? previous)
    {
        if (!TimestampParser.TryParseInput(text, out var parsed) || parsed.IsTimeOnly != includeDate)
            return text;
        if (!includeDate)
            return Edit(text, null, parsed.TimeOfDay);

        // Toggling dates off and back on should not move an archived or overnight range to today.
        if (previous != null && TimestampParser.TryParseInput(previous, out var saved) && !saved.IsTimeOnly)
        {
            var source = saved.SourceText;
            if (source.Contains('T'))
                return source[..11] + Edit(text, null, parsed.TimeOfDay) + GetOffset(source);
            today = saved.Value.Date;
        }

        return Edit(text, today, parsed.TimeOfDay);
    }

    private static string GetOffset(string iso)
    {
        var index = iso.IndexOfAny(['+', '-', 'Z'], 11);
        return index < 0 ? string.Empty : iso[index..];
    }

    public static string Edit(string text, DateTime? date, TimeSpan time)
    {
        // The picker edits whole seconds. Keep pasted fractions and explicit ISO offsets verbatim.
        var source = TimestampParser.TryParseInput(text, out var parsed) ? parsed.SourceText : string.Empty;
        var iso = source.Contains('T');
        var offset = iso ? GetOffset(source) : string.Empty;
        var fractionIndex = source.IndexOf('.');
        var fraction = fractionIndex < 0 ? string.Empty : source[fractionIndex..(source.Length - offset.Length)];
        var clock = time.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture) + fraction;
        if (date == null)
            return clock;

        return date.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + (iso ? "T" : " ") + clock + offset;
    }
}
