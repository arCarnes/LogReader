namespace LogReader.App.Services;

using System.IO;
using LogReader.App.ViewModels;
using LogReader.Core.Models;

internal sealed record DashboardOpenTarget(string FilePath, LogFileEntry? CatalogEntry = null);

internal sealed partial class DashboardOpenCoordinator
{
    private const int ProgressPublicationIntervalMs = 150;

    private readonly IDashboardWorkspaceHost _host;
    private readonly Func<LogGroupViewModel, Task<IReadOnlyList<DashboardOpenTarget>>> _resolveOpenTargetsAsync;
    private readonly Func<string, CancellationToken, Task<DashboardFileProbeResult>> _probeFileAsync;

    public DashboardOpenCoordinator(
        IDashboardWorkspaceHost host,
        Func<LogGroupViewModel, Task<IReadOnlyList<DashboardOpenTarget>>> resolveOpenTargetsAsync,
        Func<string, CancellationToken, Task<DashboardFileProbeResult>>? probeFileAsync = null)
    {
        _host = host;
        _resolveOpenTargetsAsync = resolveOpenTargetsAsync;
        _probeFileAsync = probeFileAsync ?? DashboardFileProbe.ProbeOffUiAsync;
    }

    public void CancelDashboardLoad() => CancelInteractiveLoads();

    public void LeaveActiveDashboardScope()
    {
        _host.ActiveDashboardId = null;
        foreach (var group in _host.Groups)
            group.IsSelected = false;
    }

    public Task OpenGroupFilesAsync(LogGroupViewModel group, string? requestedFileId)
        => OpenInteractiveDashboardAsync(group, requestedFileId);

    public Task? TryReopenClosedMember(string dashboardId, string filePath)
        => _interactiveLoads.GetValueOrDefault(dashboardId)?.ReopenClosedPath?.Invoke(Path.GetFullPath(filePath));

    public void PrioritizeDashboardMember(string dashboardId, string fileId)
    {
        if (_interactiveLoads.TryGetValue(dashboardId, out var cycle))
            RequestInteractiveMember(cycle, fileId);
    }

    private static void RequestInteractiveMember(InteractiveDashboardCycle cycle, string fileId)
    {
        cycle.RequestedFileId = fileId;
        if (cycle.StartRequestedPath is { } start && GetRequestedPath(cycle, fileId) is { } path)
            start(path);
    }

    private static string? GetRequestedPath(InteractiveDashboardCycle cycle, string? fileId)
        => fileId != null && cycle.Group.MemberFiles
            .FirstOrDefault(member => member.FileId == fileId && !member.HasPathResolutionError)?.FilePath is { Length: > 0 } path
            ? Path.GetFullPath(path) : null;
}
