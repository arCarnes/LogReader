namespace LogReader.App.Services;

using LogReader.Core.Models;

internal sealed partial class LogTailCoordinator
{
    private PendingIndexNotification? _pendingIndexNotification;

    private Task NotifyContentAdvancedAsync(int previousTotalLines, int updatedLineCount, CancellationToken ct)
        => NotifyClientsOnSessionContextAsync(client => client.HandleSessionContentAdvancedAsync(previousTotalLines, updatedLineCount, ct));

    private void RecordCommittedIndexUpdate(int? previousTotalLines, LineIndexUpdateResult? updateResult)
    {
        if (updateResult is not { } committed)
            return;
        lock (_pendingUpdateGate)
        {
            if (_pendingIndexNotification is { } pending)
            {
                committed = new(pending.UpdateResult.PreviousLineCount, committed.UpdatedLineCount,
                    pending.UpdateResult.IsGenerationReset || committed.IsGenerationReset);
                previousTotalLines = pending.PreviousTotalLines;
            }
            _pendingIndexNotification = new(previousTotalLines, committed);
        }
    }

    private async Task NotifyCommittedIndexUpdateAsync(int? previousTotalLines, LineIndexUpdateResult? updateResult)
    {
        // The hint was consumed by the successful update, even if publication later fails.
        lock (_pendingUpdateGate)
            _pausedChangeHint = FileChangeHint.None;
        RecordCommittedIndexUpdate(previousTotalLines, updateResult);
        PendingIndexNotification? pending;
        lock (_pendingUpdateGate)
            pending = _pendingIndexNotification;
        await NotifyIndexUpdateAsync(pending?.PreviousTotalLines, pending?.UpdateResult).ConfigureAwait(false);
        lock (_pendingUpdateGate)
            _pendingIndexNotification = null;
    }

    private async Task NotifyIndexUpdateAsync(int? previousTotalLines, LineIndexUpdateResult? updateResult, CancellationToken ct = default)
    {
        if (updateResult == null || _owner.IsShutdownOrDisposed)
            return;

        if (updateResult.Value.IsGenerationReset)
        {
            await NotifyReloadedAsync(ct).ConfigureAwait(false);
            return;
        }

        if (TryGetContentAdvance(previousTotalLines, updateResult.Value.UpdatedLineCount, out var previousTotal, out var updatedTotal))
            await NotifyContentAdvancedAsync(previousTotal, updatedTotal, ct).ConfigureAwait(false);
    }

    private static bool TryGetContentAdvance(int? previousTotalLines, int? updatedLineCount, out int previousTotal, out int updatedTotal)
    {
        previousTotal = previousTotalLines ?? 0;
        updatedTotal = updatedLineCount ?? 0;
        return previousTotalLines != null && updatedLineCount != null && updatedTotal > previousTotal;
    }

    private Task NotifyReloadedAsync(CancellationToken ct)
        => NotifyClientsOnSessionContextAsync(client => client.HandleSessionReloadedAsync(ct));

    private async Task<int> ReadPublishedTotalLinesAsync()
    {
        var totalLines = 0;
        await _owner.InvokeOnSessionContextAsync(() => totalLines = _owner.TotalLines).ConfigureAwait(false);
        return totalLines;
    }
    private readonly record struct PendingIndexNotification(
        int? PreviousTotalLines,
        LineIndexUpdateResult UpdateResult);
}
