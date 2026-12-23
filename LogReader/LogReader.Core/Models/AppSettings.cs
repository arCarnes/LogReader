namespace LogReader.Core.Models;

public class AppSettings
{
    public const int DefaultMaxSearchResultsPerFile = 10_000;

    public int MaxSearchResultsPerFile
    {
        get;
        set => field = value < 0 ? DefaultMaxSearchResultsPerFile : value;
    } = DefaultMaxSearchResultsPerFile;

    public McpContinuationLimits? McpContinuationLimits { get; set; }
    public string? DefaultOpenDirectory { get; set; }
    public string LogFontFamily { get; set; } = "Consolas";
    public int LogFontSize { get; set; } = 12;
    // Retained for settings file compatibility with earlier versions.
    public bool ShowLineNumbers { get; set; } = true;
    public int DashboardFontSize { get; set; } = 12;
    public bool IsDarkMode { get; set; }
    public AppTheme? Theme { get; set; }
    public bool ShowFullPathsInDashboard { get; set; }
    public bool EnableSearchMatchHighlighting { get; set; } = true;
    public string SearchMatchHighlightColor { get; set; } = "#FFF59D";
    public List<LineHighlightRule> HighlightRules { get; set; } = new();
    public List<string> ColorPickerCustomColors { get; set; } = new();
    public List<ReplacementPattern> DateRollingPatterns { get; set; } = new();

    public AppTheme GetEffectiveTheme()
        => Theme is { } theme && Enum.IsDefined(theme)
            ? theme
            : IsDarkMode ? AppTheme.Dark : AppTheme.Default;
}
