namespace LogReader.App.Services;

internal enum DashboardLoadPhase
{
    Idle, Resolving, Queued, Working, Ready, ReadyWithErrors, Failed, Canceled
}

internal sealed record DashboardLoadProgress(long Revision, DashboardLoadPhase Phase, int Total, int Ready, int Settled, int Failed)
{
    public bool IsLoading => Phase is DashboardLoadPhase.Resolving or DashboardLoadPhase.Queued or DashboardLoadPhase.Working;
    public string Status => Phase == DashboardLoadPhase.Canceled ? "Loading canceled"
        : IsLoading ? $"{Ready}/{Total} files ready; {Settled} finished"
        : $"{Ready}/{Total} files ready; {Failed} failed";
}
