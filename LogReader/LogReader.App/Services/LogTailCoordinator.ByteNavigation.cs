namespace LogReader.App.Services;

using LogReader.Core.Models;

internal sealed partial class LogTailCoordinator
{
    private ByteSnapshotAdvance? _pendingByteNotification;

    private async Task ResumeByteTailAsync(int pollingIntervalMs, bool reopen)
    {
        try
        {
            StopTailRequest();
            await StartTailRequestAsync(pollingIntervalMs).ConfigureAwait(false);
            await UpdateByteTailAsync(FileChangeHint.None, _recoveryLifetime.Token, reopen).ConfigureAwait(false);
            await PublishSuspendedStateAsync(false).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            await PauseForAutomaticReloadAsync(CreateRecoveryFailure(ex), FileChangeHint.None).ConfigureAwait(false);
        }
    }

    private async Task UpdateByteTailAsync(FileChangeHint hint, CancellationToken ct, bool reopen = false)
    {
        RecordCommittedByteUpdate(await _owner.AdvanceByteSourceAsync(hint, ct, reopen).ConfigureAwait(false));
        await NotifyPendingByteTailAsync(ct).ConfigureAwait(false);
    }

    private void RecordCommittedByteUpdate(ByteSnapshotAdvance? update)
    {
        if (update is not { } current)
            return;
        lock (_pendingUpdateGate)
        {
            if (_owner.IsShutdownOrDisposed)
                return;
            if (_pendingByteNotification is { } pending)
                current = current with { Previous = pending.Previous, IsGenerationReset = pending.IsGenerationReset || current.IsGenerationReset };
            _pendingByteNotification = current;
        }
    }

    private async Task NotifyPendingByteTailAsync(CancellationToken ct)
    {
        ByteSnapshotAdvance? pending;
        lock (_pendingUpdateGate)
            pending = _pendingByteNotification;
        if (pending is not { } update || _owner.IsShutdownOrDisposed)
            return;

        await _owner.PublishByteTailAsync(update, () =>
            NotifyClientsAsync(client => client.HandleSessionByteContentChangedAsync(update, ct))).ConfigureAwait(false);
        lock (_pendingUpdateGate)
            _pendingByteNotification = null;
    }
}
