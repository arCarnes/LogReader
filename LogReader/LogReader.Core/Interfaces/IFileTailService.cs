namespace LogReader.Core.Interfaces;

using LogReader.Core.Models;

/// <summary>
/// Monitors log files for new content and rotation events via polling.
/// </summary>
public interface IFileTailService : IDisposable
{
    /// <summary>Raised when new lines are appended to a tailed file.</summary>
    event EventHandler<TailEventArgs>? LinesAppended;

    /// <summary>Raised when a file is rotated (truncated, deleted and recreated, or replaced).</summary>
    event EventHandler<FileRotatedEventArgs>? FileRotated;

    /// <summary>Raised after a file remains missing beyond the rollover grace period and when it returns.</summary>
    event EventHandler<FileAvailabilityChangedEventArgs>? FileAvailabilityChanged;

    /// <summary>Raised when tailing stops unexpectedly due to an internal error.</summary>
    event EventHandler<TailErrorEventArgs>? TailError;

    /// <summary>Begins polling the file for changes.</summary>
    void StartTailing(string filePath, FileEncoding encoding, int pollingIntervalMs = 250);

    /// <summary>Stops polling a specific file.</summary>
    void StopTailing(string filePath);

    /// <summary>Stops polling all files.</summary>
    void StopAll();
}

public class TailEventArgs : EventArgs
{
    public string FilePath { get; init; } = string.Empty;
    internal long? ObservedLength { get; init; }
}

public class FileRotatedEventArgs : EventArgs
{
    public string FilePath { get; init; } = string.Empty;
    internal long? ObservedLength { get; init; }
    public FileChangeHint ChangeHint { get; init; } = FileChangeHint.UnspecifiedReplacement;
}

public class FileAvailabilityChangedEventArgs : EventArgs
{
    public string FilePath { get; init; } = string.Empty;
    public bool IsAvailable { get; init; }
    public long Sequence { get; init; }
}

public class TailErrorEventArgs : EventArgs
{
    public string FilePath { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
}
