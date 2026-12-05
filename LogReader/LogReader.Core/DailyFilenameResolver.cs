namespace LogReader.Core;

using System.Globalization;
using System.Text.RegularExpressions;
using LogReader.Core.Models;

public static class DailyFilenameResolver
{
    private const string DateGroup = "date";
    private static readonly char[] InvalidDateCharacters = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    private static readonly DateOnly[] FormatSamples = [new(2000, 2, 29), new(2026, 12, 31), new(2101, 1, 2)];

    public static string? ValidateRule(ReplacementPattern rule)
    {
        if (string.IsNullOrEmpty(rule.DailyFilenameDateFormat))
            return null;

        if (!rule.IsRegex)
            return "Daily filename format requires Regex.";

        if (!IsDailyDateFormat(rule.DailyFilenameDateFormat))
            return "Use a complete, filename-safe date format such as yyyyMMdd or yyyy-MM-dd.";

        try
        {
            return CreateRegex(rule.FindPattern).GroupNumberFromName(DateGroup) >= 0
                ? null
                : "Find must contain a named date capture, such as (?<date>[0-9]{8}).";
        }
        catch (ArgumentException)
        {
            return "Find must be a valid regular expression.";
        }
    }

    public static DailyFilename? Match(string path, ReplacementPattern rule)
    {
        if (string.IsNullOrEmpty(rule.DailyFilenameDateFormat) ||
            path.Length > ConfiguredLogLimits.DefaultMaxPhysicalPathCharacters ||
            ValidateRule(rule) != null)
            return null;

        var filenameStart = path.Length - Path.GetFileName(path).Length;
        try
        {
            DailyFilename? definition = null;
            var regex = CreateRegex(rule.FindPattern);
            for (var match = regex.Match(path); match.Success; match = match.NextMatch())
            {
                var captures = match.Groups[DateGroup].Captures;
                if (captures.Count == 0)
                    continue;

                if (definition != null || captures.Count != 1 || captures[0].Index < filenameStart)
                    return null;

                var capture = captures[0];
                if (!TryParseDate(capture.Value, rule.DailyFilenameDateFormat, out _))
                    return null;

                definition = new(capture.Index - filenameStart, capture.Length, rule.DailyFilenameDateFormat);
            }

            return definition;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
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

    private static Regex CreateRegex(string pattern)
        => new(pattern, DateRollingRegex.Options, RegexPatternFactory.MatchTimeout);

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
