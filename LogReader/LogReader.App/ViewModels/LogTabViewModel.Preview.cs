namespace LogReader.App.ViewModels;

using System.IO;
using LogReader.App.Services;
using LogReader.Core.Models;

public sealed record LogPreviewLineViewModel(string Text, bool IsTruncated)
{
    internal long ByteOffset { get; init; }
    internal long Revision { get; init; }
}

public partial class LogTabViewModel
{
    private bool _previewSelected;
    private bool _interactiveContent;
    private bool _restoringDashboardContent;
    private bool _waitForRestoredFilter;
    private CancellationTokenSource? _previewCts;
    private FileSessionLease? _encodingReloadPreviewLease;
    private RecentLogPreview? _preview;
    private long _previewRevision;
    private long? _previewAnchor;
    private FileGenerationToken _previewGeneration;
    private FileEncoding _previewEncoding;
    private int _previewAttempt;
    private readonly HashSet<long> _previewSelection = new();
    private string? _previewMessage;

    public IReadOnlyList<LogPreviewLineViewModel> PreviewLines { get; private set; } = Array.Empty<LogPreviewLineViewModel>();
    public bool HasPreview => _preview != null && _preview.IsAvailable && !_waitForRestoredFilter && !HasLoadError && !IsIndexReady;
    public bool IsIndexReady => !HasNoLineIndex && !IsLoading && !_restoringDashboardContent && _encodingReloadPreviewLease == null && !HasLoadError;
    public bool ShowIndexedContent => !_interactiveContent || IsIndexReady;
    private bool CanNavigateViewport => ShowViewportContent;
    public bool CanChangeEncoding => (UsesByteNavigation ? IsOpenReady : ShowIndexedContent) || (IsAdHocScope && HasLoadError && !IsLoading);

    private void NotifyNavigationCommandsChanged()
    {
        OnPropertyChanged(nameof(CanChangeEncoding));
        JumpToTopCommand.NotifyCanExecuteChanged();
        JumpToBottomCommand.NotifyCanExecuteChanged();
    }
    public bool IsWaitingForContent => UsesByteNavigation ? !IsViewportVisible && !HasLoadError :
        _interactiveContent && !IsIndexReady && !HasPreview && !HasLoadError;
    public string PreviewStatusText => UsesByteNavigation ? (_waitForRestoredFilter ? "Waiting for filtered content…" : string.Empty) :
        _waitForRestoredFilter ? "Waiting for indexed filtered content…"
        : _previewMessage ?? (HasPreview ? "Recent lines preview — indexing…" : "Preparing recent lines preview…");
    internal long? PreviewAnchor => _previewAnchor;
    internal IReadOnlySet<long> PreviewSelectedOffsets => _previewSelection;
    internal RecentTabState? UnrestoredRecentState { private get; set; }
    public string LoadingProgressText => HasLoadError ? DisplayStatusText : UsesByteNavigation
        ? _waitForRestoredFilter ? "Waiting for filtered content…" : "Opening log…" :
        _restoringDashboardContent && !HasNoLineIndex && !IsLoading
        ? "Restoring content…" : _session.IndexProgress is { TotalBytes: > 0 } progress && IsLoading
            ? $"Indexing {progress.ProcessedBytes / 1048576d:N1} MB of {progress.TotalBytes / 1048576d:N1} MB"
            : _session.LoadPhase == FileLoadPhase.Resolving ? "Resolving file encoding…"
            : _session.LoadPhase == FileLoadPhase.Indexing ? "Building index…" : "Waiting to index…";
    public double LoadingProgressValue => _session.IndexProgress.TotalBytes is > 0
        ? Math.Min(100, _session.IndexProgress.ProcessedBytes * 100d / _session.IndexProgress.TotalBytes) : 0;
    public bool ShowIndexLoadingProgress => !UsesByteNavigation;

    internal void SetDashboardContentRestoring(bool restoring, bool waitForFilter = false)
    {
        _restoringDashboardContent = restoring;
        if (restoring) _interactiveContent = true;
        SetFilterRestoreWait(waitForFilter);
        if (UsesByteNavigation)
        {
            NotifyByteViewportChanged();
            OnPropertyChanged(nameof(LoadingProgressText));
            OnPropertyChanged(nameof(PreviewStatusText));
            return;
        }
        OnPropertyChanged(nameof(IsIndexReady));
        OnPropertyChanged(nameof(IsOpenReady));
        NotifyIndexedViewportVisibilityChanged();
        OnPropertyChanged(nameof(ShowIndexedContent));
        OnPropertyChanged(nameof(IsWaitingForContent));
        OnPropertyChanged(nameof(LoadingProgressText));
        OnPropertyChanged(nameof(HasPreview));
        NotifyNavigationCommandsChanged();
    }

    private void NotifyIndexedViewportVisibilityChanged()
    {
        OnPropertyChanged(nameof(ShowViewportContent));
        OnPropertyChanged(nameof(IsViewportVisible));
    }

    private void SetFilterRestoreWait(bool waiting)
    {
        if (_waitForRestoredFilter == waiting)
            return;
        _waitForRestoredFilter = waiting;
        if (UsesByteNavigation)
            OnPropertyChanged(nameof(IsAwaitingByteFilter));
    }

    internal void SetViewportSelected(bool selected)
    {
        if (UsesByteNavigation)
            SetByteViewportSelected(selected);
        else
            SetIndexedPreviewSelected(selected);
    }

    private void SetIndexedPreviewSelected(bool selected)
    {
        _previewSelected = selected;
        _previewCts?.Cancel();
        _previewCts = null;
        if (!selected)
        {
            _preview = null;
            PreviewLines = Array.Empty<LogPreviewLineViewModel>();
            _previewRevision++;
            PublishPreviewChanged();
            return;
        }
        // Ad Hoc starts its index immediately, so its preview can use the same encoding decision.
        if ((IsAdHocScope && (!_interactiveContent || !IsLoading)) || IsIndexReady || _waitForRestoredFilter || IsShutdownOrDisposed)
            return;
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        ObserveBackgroundTask(LoadPreviewAsync(cts));
    }

    private async Task LoadPreviewAsync(CancellationTokenSource cts)
    {
        try
        {
            var preview = await _session.ReadRecentPreviewAsync(cts.Token).ConfigureAwait(false);
            await InvokeOnUiAsync(() =>
            {
                if (cts.IsCancellationRequested || !_previewSelected || IsShutdownOrDisposed || IsIndexReady || _waitForRestoredFilter)
                    return;
                if (_previewGeneration.IsKnown && (preview?.Generation != _previewGeneration || preview?.Encoding != _previewEncoding))
                {
                    _previewAnchor = null;
                    _previewSelection.Clear();
                }
                _preview = preview;
                _previewGeneration = preview?.Generation ?? FileGenerationToken.Unknown;
                _previewEncoding = preview?.Encoding ?? EffectiveEncoding;
                _previewAttempt = Math.Max(1, _session.IndexProgress.Attempt);
                _previewMessage = preview?.UnavailableReason;
                _previewRevision++;
                PreviewLines = preview?.Lines.Select(line => new LogPreviewLineViewModel(line.Text, line.IsTruncated)
                    { ByteOffset = line.ByteOffset, Revision = _previewRevision }).ToArray() ?? Array.Empty<LogPreviewLineViewModel>();
                PublishPreviewChanged();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await InvokeOnUiAsync(() =>
            {
                if (!cts.IsCancellationRequested && !IsShutdownOrDisposed)
                {
                    _previewMessage = $"Recent lines preview unavailable: {ex.Message}";
                    PublishPreviewChanged();
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            await InvokeOnUiAsync(() =>
            {
                if (ReferenceEquals(_previewCts, cts)) _previewCts = null;
                cts.Dispose();
            }).ConfigureAwait(false);
        }
    }

    internal void InvalidatePreviewIfBuildChanged()
    {
        if (!_previewGeneration.IsKnown || _previewEncoding == EffectiveEncoding && _session.IndexProgress.Attempt <= _previewAttempt)
            return;
        _preview = null;
        _previewGeneration = FileGenerationToken.Unknown;
        _previewAnchor = null;
        _previewSelection.Clear();
        PreviewLines = Array.Empty<LogPreviewLineViewModel>();
        PublishPreviewChanged();
        if (_previewSelected) SetIndexedPreviewSelected(true);
    }

    internal void RememberPreviewPosition(long? anchor, IEnumerable<long> selection)
    {
        _previewAnchor = anchor;
        _previewSelection.Clear();
        _previewSelection.UnionWith(selection);
    }

    internal string GetPreviewCopyText(IEnumerable<LogPreviewLineViewModel> selected)
    {
        var rows = selected.ToArray();
        if (!HasPreview || rows.Any(row => row.Revision != _previewRevision || !PreviewLines.Contains(row)))
            throw new IOException("The recent lines preview changed before Copy completed.");
        return string.Join(Environment.NewLine, rows.OrderBy(row => row.ByteOffset)
            .Select(row => row.Text + (row.IsTruncated ? " …" : string.Empty)));
    }

    private void BeginEncodingReloadPreview(FileSessionLease lease)
    {
        _encodingReloadPreviewLease = lease;
        _previewCts?.Cancel();
        _previewCts = null;
        _preview = null;
        _previewGeneration = FileGenerationToken.Unknown;
        _previewAnchor = null;
        _previewSelection.Clear();
        _previewMessage = null;
        PreviewLines = Array.Empty<LogPreviewLineViewModel>();
        _previewRevision++;
        PublishPreviewChanged();
        OnPropertyChanged(nameof(IsIndexReady));
        NotifyNavigationCommandsChanged();
    }

    internal async Task CompletePreviewTransitionAsync(FileSessionLease? encodingReload = null)
    {
        if (!ReferenceEquals(_encodingReloadPreviewLease, encodingReload))
            return;
        var lease = _sessionLease;
        bool IsCurrent() => !IsShutdownOrDisposed && ReferenceEquals(_sessionLease, lease);
        if (!IsCurrent())
            return;

        _previewCts?.Cancel();
        var anchor = AutoScrollEnabled ? null : _previewAnchor;
        if ((anchor.HasValue || _previewSelection.Count > 0) && _previewGeneration.IsKnown &&
            _previewGeneration == CurrentGenerationToken && _previewEncoding == EffectiveEncoding && !IsFilterActive)
        {
            var selection = _previewSelection.ToArray();
            await _session.WithLineIndexLeaseAsync(async (index, _, ct) =>
            {
                int? FindLine(long offset)
                {
                    var low = 0;
                    var high = index.LineCount - 1;
                    while (low <= high)
                    {
                        var middle = low + (high - low) / 2;
                        var value = index.LineOffsets[middle];
                        if (value == offset) return middle;
                        if (value < offset) low = middle + 1; else high = middle - 1;
                    }
                    return null;
                }
                if (anchor.HasValue && FindLine(anchor.Value) is { } start)
                    await InvokeOnUiAsync(() => IsCurrent() ? LoadOrDeferDashboardViewportAsync(start, ct) : Task.CompletedTask)
                        .ConfigureAwait(false);
                if (selection.Length != 0)
                {
                    var selected = selection.Select(FindLine).OfType<int>().Select(line => line + 1).ToArray();
                    await InvokeOnUiAsync(() =>
                    {
                        if (!IsCurrent())
                            return;
                        ResetSelection();
                        ApplyUserSelectionChanges(selected, Array.Empty<int>());
                    }).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        await InvokeOnUiAsync(() =>
        {
            if (!IsCurrent())
                return;
            _encodingReloadPreviewLease = null;
            _preview = null;
            PreviewLines = Array.Empty<LogPreviewLineViewModel>();
            _previewRevision++;
            SetDashboardContentRestoring(false);
            OnPropertyChanged(nameof(PreviewLines));
            OnPropertyChanged(nameof(PreviewStatusText));
        }).ConfigureAwait(false);
    }

    private void PublishPreviewChanged()
    {
        OnPropertyChanged(nameof(PreviewLines));
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(PreviewStatusText));
        OnPropertyChanged(nameof(IsWaitingForContent));
        OnPropertyChanged(nameof(ShowIndexedContent));
    }

    internal Task SetDashboardLoadFailureAsync(string message, CancellationToken ct = default)
        => InvokeOnUiAsync(async () =>
        {
            if (IsShutdownOrDisposed || ct.IsCancellationRequested)
                return;
            await _session.SetDashboardLoadFailureAsync(message);
            if (!IsShutdownOrDisposed && !ct.IsCancellationRequested)
                SetDashboardContentRestoring(false);
        });
}
