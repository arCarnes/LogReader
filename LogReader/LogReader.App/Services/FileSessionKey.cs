namespace LogReader.App.Services;

using System.IO;
using LogReader.Core.Models;

internal readonly struct FileSessionKey : IEquatable<FileSessionKey>
{
    public FileSessionKey(string filePath, FileEncoding requestedEncoding, string? scopeDashboardId = null)
    {
        FilePath = Path.GetFullPath(filePath ?? string.Empty);
        RequestedEncoding = requestedEncoding;
        ScopeDashboardId = scopeDashboardId ?? string.Empty;
    }

    public string FilePath { get; }

    public FileEncoding RequestedEncoding { get; }

    public string ScopeDashboardId { get; }

    public bool Equals(FileSessionKey other)
        => RequestedEncoding == other.RequestedEncoding &&
           StringComparer.Ordinal.Equals(ScopeDashboardId, other.ScopeDashboardId) &&
           StringComparer.OrdinalIgnoreCase.Equals(FilePath, other.FilePath);

    public override bool Equals(object? obj)
        => obj is FileSessionKey other && Equals(other);

    public override int GetHashCode()
        => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(FilePath), RequestedEncoding,
            StringComparer.Ordinal.GetHashCode(ScopeDashboardId));
}
