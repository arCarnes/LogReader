namespace LogReader.Core;

using System.Globalization;
using System.Text.RegularExpressions;
using LogReader.Core.Models;

public static partial class DailyFilenameResolver
{
    private static readonly char[] InvalidDateCharacters = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    private static readonly DateOnly[] FormatSamples = [new(2000, 2, 29), new(2026, 12, 31), new(2101, 1, 2)];

    public static IReadOnlyList<DailyFilename> Detect(string path)
    {
        if (path.Length > ConfiguredLogLimits.DefaultMaxPhysicalPathCharacters)
            return [];

        var filename = Path.GetFileName(path);
        var candidates = new List<DailyFilename>();
        foreach (var match in FilenameDates().EnumerateMatches(filename))
        {
            var format = filename[match.Index + 4] switch
            {
                '-' => "yyyy-MM-dd",
                '_' => "yyyy_MM_dd",
                '.' => "yyyy.MM.dd",
                _ => "yyyyMMdd"
            };
            if (TryParseDate(filename.Substring(match.Index, match.Length), format, out _))
                candidates.Add(new(match.Index, match.Length, format));
        }

        return candidates;
    }

    public static bool IsValid(string path, DailyFilename definition)
    {
        var filename = Path.GetFileName(path);
        return definition.DateStart >= 0 &&
               definition.DateLength > 0 &&
               definition.DateStart <= filename.Length - definition.DateLength &&
               IsDailyDateFormat(definition.DateFormat) &&
               TryParseDate(filename.Substring(definition.DateStart, definition.DateLength), definition.DateFormat, out _);
    }

    public static bool TryResolve(string path, DailyFilename definition, DateOnly date, out string effectivePath)
    {
        effectivePath = string.Empty;
        if (!IsValid(path, definition) || !TryFormatDate(date, definition.DateFormat, out var dateText))
            return false;

        var start = path.Length - Path.GetFileName(path).Length + definition.DateStart;
        if ((long)path.Length - definition.DateLength + dateText.Length > ConfiguredLogLimits.DefaultMaxPhysicalPathCharacters)
            return false;

        effectivePath = string.Concat(path.AsSpan(0, start), dateText, path.AsSpan(start + definition.DateLength));
        return true;
    }

    [GeneratedRegex(@"(?<![0-9])[0-9]{4}(?<separator>[-_.]?)[0-9]{2}\k<separator>[0-9]{2}(?![0-9])")]
    private static partial Regex FilenameDates();

    private static bool IsDailyDateFormat(string? format)
        => !string.IsNullOrWhiteSpace(format) && FormatSamples.All(date => TryFormatDate(date, format, out _));

    private static bool TryFormatDate(DateOnly date, string format, out string text)
    {
        try
        {
            text = date.ToString(format, CultureInfo.InvariantCulture);
            return IsSafeDateText(text) && TryParseDate(text, format, out var roundTripped) && roundTripped == date;
        }
        catch (FormatException)
        {
            text = string.Empty;
            return false;
        }
    }

    private static bool TryParseDate(string text, string format, out DateOnly date)
        => DateOnly.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out date) &&
           string.Equals(text, date.ToString(format, CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);

    private static bool IsSafeDateText(string text)
        => text.Length > 0 && text.IndexOfAny(InvalidDateCharacters) < 0 && !text.Any(char.IsControl);
}
