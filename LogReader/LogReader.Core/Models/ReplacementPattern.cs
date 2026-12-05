namespace LogReader.Core.Models;

public class ReplacementPattern
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public string FindPattern { get; set; } = string.Empty;
    public bool IsRegex { get; set; }
    public string? DailyFilenameDateFormat { get; set; }
    public string ReplacePattern { get; set; } = string.Empty;
}
