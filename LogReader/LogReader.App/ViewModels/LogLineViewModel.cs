namespace LogReader.App.ViewModels;

using LogReader.Core.Models;

public class LogLineViewModel
{
    public int LineNumber { get; init; }
    public long? DisplayLineNumber => PhysicalLineNumber ?? (LineNumber > 0 ? LineNumber : null);
    public string Text { get; init; } = string.Empty;
    public string? HighlightColor { get; init; }
    public string? TextColor { get; init; }
    internal long? PhysicalLineNumber { get; init; }
    internal long? FilteredRank { get; init; }
    internal ByteLineBounds? SourceBounds { get; init; }
    internal ByteWindowFragment? SourceFragment { get; init; }
}
