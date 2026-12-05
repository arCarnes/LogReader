namespace LogReader.Core;

using System.Text;
using System.Text.RegularExpressions;
using LogReader.Core.Models;

public static class DateRollingRegex
{
    internal const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string InvalidPattern = "Find must be a valid regular expression.";
    private const string PathTooLong = "A configured date rolling pattern produced a path that is too long.";

    public static string? Validate(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return "Find is required for a regular expression.";

        try
        {
            _ = new Regex(pattern, Options, RegexPatternFactory.MatchTimeout);
            return null;
        }
        catch (ArgumentException)
        {
            return InvalidPattern;
        }
    }

    public static bool TryReplace(
        string path,
        string pattern,
        string replacement,
        out string transformed,
        out string? error)
    {
        transformed = string.Empty;
        error = null;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = "Find is required for a regular expression.";
            return false;
        }

        try
        {
            const int maxLength = ConfiguredLogLimits.DefaultMaxPhysicalPathCharacters;
            StringBuilder? result = null;
            var previousEnd = 0;
            foreach (var match in Regex.EnumerateMatches(path, pattern, Options, RegexPatternFactory.MatchTimeout))
            {
                result ??= new StringBuilder();
                var unchangedLength = match.Index - previousEnd;
                if ((long)result.Length + unchangedLength + replacement.Length > maxLength)
                {
                    error = PathTooLong;
                    return false;
                }

                result.Append(path, previousEnd, unchangedLength);
                result.Append(replacement);
                previousEnd = match.Index + match.Length;
            }

            if (result == null)
                return false;

            var remainingLength = path.Length - previousEnd;
            if ((long)result.Length + remainingLength > maxLength)
            {
                error = PathTooLong;
                return false;
            }

            transformed = result.Append(path, previousEnd, remainingLength).ToString();
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            error = "A configured date rolling regular expression timed out.";
            return false;
        }
        catch (ArgumentException)
        {
            error = InvalidPattern;
            return false;
        }
    }
}
