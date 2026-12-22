namespace LogReader.App.ViewModels;

using System.ComponentModel;
using System.Threading.Channels;
using LogReader.App.Services;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;

public partial class SearchPanelViewModel
{
    private const int SnapshotPublicationBatchSize = 8;

    private static Task<ByteSearchAdmission> WaitForByteSearchAdmissionAsync(SearchTarget target, CancellationToken ct)
    {
        var tab = target.Tab!;
        return tab.InvokeOnUiAsync<Task<ByteSearchAdmission>>(WaitOnUiAsync).Unwrap();

        async Task<ByteSearchAdmission> WaitOnUiAsync()
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool Settled() => tab.IsOpenReady || tab.HasLoadError || tab.IsShutdownOrDisposed;
            void OnStateChanged(object? sender, PropertyChangedEventArgs args)
            {
                if (Settled())
                    ready.TrySetResult();
            }

            tab.PropertyChanged += OnStateChanged;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (!Settled())
                    await ready.Task.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (!tab.IsOpenReady || tab.IsShutdownOrDisposed)
                    return new(tab.EffectiveEncoding, tab.ActiveSession.LastErrorMessage ?? "This log could not be opened for search.");

                target.Encoding = tab.EffectiveEncoding;
                target.SearchContentVersion = tab.SearchContentVersion;
                return new(target.Encoding);
            }
            finally
            {
                tab.PropertyChanged -= OnStateChanged;
            }
        }
    }

    private async Task<IReadOnlyList<SearchResult>> RunIncrementalSnapshotSearchAsync(
        IIncrementalDiskSearchService searchService,
        SearchRequest request,
        IDictionary<string, FileEncoding> encodings,
        IReadOnlyList<SearchTarget> targets,
        IReadOnlyDictionary<string, LogFilterSession.FilterSnapshot> filters,
        SearchSessionContext context,
        SearchTailMonitoringSession session,
        CancellationToken ct)
    {
        // Each submitted file can publish once. The queue holds references to those scan results.
        var completed = Channel.CreateUnbounded<SearchResult>(new UnboundedChannelOptions { SingleReader = true });
        var targetsByPath = targets.ToDictionary(target => target.FilePath, StringComparer.OrdinalIgnoreCase);
        var query = context.Query.Length > 80 ? context.Query[..80] + "…" : context.Query;
        var targetLabel = context.TargetMode == SearchFilterTargetMode.CurrentTab ? "current tab" : "open tabs";
        var publish = Task.Run(PublishAsync, ct);
        var scan = ScanAsync();
        await Task.WhenAll(scan, publish).ConfigureAwait(false);
        var results = await scan.ConfigureAwait(false);
        return RejectResultsWithIncompatibleFilterScopes(results, targets, filters);

        async Task<IReadOnlyList<SearchResult>> ScanAsync()
        {
            try
            {
                return await searchService.SearchFilesIncrementallyAsync(request, encodings,
                    result => completed.Writer.TryWrite(result), ct).ConfigureAwait(false);
            }
            finally
            {
                completed.Writer.TryComplete();
            }
        }

        async Task PublishAsync()
        {
            var scanned = 0;
            var showedFirstMatch = false;
            while (await completed.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                var batch = new List<FileSearchResultViewModel>(SnapshotPublicationBatchSize);
                var timestampPaths = new List<string>();
                var capped = false;
                for (var i = 0; i < SnapshotPublicationBatchSize && completed.Reader.TryRead(out var next); i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var result = RejectIncompatibleFilterScope(next, targetsByPath, filters);
                    scanned++;
                    capped |= result.HitLimitExceeded;
                    if (result.HasParseableTimestamps)
                        timestampPaths.Add(result.FilePath);
                    if (result.Hits.Count == 0 && string.IsNullOrWhiteSpace(result.Error))
                        continue;
                    var expand = !showedFirstMatch && result.Hits.Count > 0;
                    batch.Add(CreateFileResultViewModel(result, expand));
                    showedFirstMatch |= expand;
                }

                var coverage = $"{scanned:N0} of {targets.Count:N0} files searched";
                await RunSessionUiMutationAsync(session, ct, () =>
                {
                    BeginResultPresentationUpdate();
                    try
                    {
                        _hasCappedResults |= capped;
                        _filesWithParseableTimestamps.UnionWith(timestampPaths);
                        foreach (var file in batch)
                        {
                            targetsByPath.TryGetValue(file.FilePath, out var target);
                            CorrelateAndTrackResult(file, target);
                            _resultsByFilePath[file.FilePath] = file;
                            TotalHits += file.HitCount;
                            InsertResultInCanonicalOrder(file, incremental: true);
                        }
                        _snapshotCoverage = coverage;
                        // Completion publishes the final count. Avoid laying out a second status for the last batch.
                        if (scanned < targets.Count)
                            SetBaseStatusText($"Searching {targetLabel} for “{query}”. {coverage}.", SearchStatusPresentation.Both);
                    }
                    finally { EndResultPresentationUpdate(false); }
                }, afterRender: true).ConfigureAwait(false);
            }
        }
    }
}
