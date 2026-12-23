namespace LogReader.App.ViewModels;

using System.IO;
using CommunityToolkit.Mvvm.Input;
using LogReader.App.Services;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

public partial class SearchPanelViewModel
{
    private const int CopyBatchMaxLines = 64;
    private const int CopyBatchMaxCharacters = 512 * 1024;
    private bool _copyingResults;
    private Task _copyTask = Task.CompletedTask;
    private CancellationTokenSource? _copyCancellation;

    private bool CanCopy => AreResultsInteractionEnabled && _shutdownStarted == 0 && _copyCancellation == null;

    private bool CanCopyAllResults() => CanCopy && TotalHits > 0;

    [RelayCommand(CanExecute = nameof(CanCopyAllResults))]
    private Task CopyAllResultsAsync()
        => CopyResultLinesAsync(Results.Where(file => file.HitCount > 0)
            .Select(file => (file, file.CaptureHitsForCopy())));

    private bool IsCurrentResult(FileSearchResultViewModel file)
        => _resultsByFilePath.TryGetValue(file.FilePath, out var current) && ReferenceEquals(current, file);

    private bool CanCopyCurrentResultSet(FileSearchResultViewModel? file)
        => CanCopy && file is { HitCount: > 0 } && IsCurrentResult(file);

    [RelayCommand(CanExecute = nameof(CanCopyCurrentResultSet))]
    private Task CopyCurrentResultSetAsync(FileSearchResultViewModel? file)
        => file != null && CanCopyCurrentResultSet(file)
            ? CopyResultLinesAsync([(file, file.CaptureHitsForCopy())])
            : Task.CompletedTask;

    internal Task CopySelectedResultsAsync(IEnumerable<SearchResultHitRowViewModel> rows)
        => CopyResultLinesAsync(rows.GroupBy(row => row.FileResult)
            .Select(group => (group.Key, group.Select(row => group.Key.GetHitForCopy(row.Hit)).ToArray())));

    private Task CopyResultLinesAsync(IEnumerable<(FileSearchResultViewModel File, SearchHit[] Hits)> groups)
    {
        AssertUiThread();
        if (!CanCopy)
            return Task.CompletedTask;

        // Register the operation before a modal warning can reenter shutdown.
        var registration = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var copy = _copyTask = registration.Task.Unwrap();
        try
        {
            registration.SetResult(_mainVm.RunViewActionAsync(() => CopyCapturedResultsAsync(groups), "Copy Search Results Failed"));
        }
        catch (Exception ex)
        {
            registration.SetException(ex);
        }
        return copy;
    }

    private async Task CopyCapturedResultsAsync(IEnumerable<(FileSearchResultViewModel File, SearchHit[] Hits)> groups)
    {
        using var cancellation = new CancellationTokenSource();
        _copyCancellation = cancellation;
        try
        {
            NotifyCopyCommands();
            cancellation.Token.ThrowIfCancellationRequested();
            var files = groups.Select(group => CaptureCopySource(group.File, group.Hits)).ToArray();
            if (files.Length == 0)
                return;

            var warning = GetCopyWarning(files.SelectMany(file => file.Hits));
            if (warning != null)
            {
                if (!_confirmWarning(warning, cancellation.Token))
                    return;

                cancellation.Token.ThrowIfCancellationRequested();
                foreach (var file in files)
                    VerifyCopySource(file);
            }

            _copyingResults = true;
            RefreshVisibleStatusText();
            var text = await Task.Run(() => BuildClipboardTextAsync(files, cancellation.Token), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            foreach (var file in files)
                VerifyCopySource(file);

            _clipboard.SetText(text);
        }
        finally
        {
            _copyCancellation = null;
            _copyingResults = false;
            RefreshVisibleStatusText();
            NotifyCopyCommands();
        }
    }

    internal static SearchWarning? GetCopyWarning(IEnumerable<SearchHit> hits)
    {
        long count = 0;
        long chars = 0;
        foreach (var hit in hits)
        {
            if (count++ > 0)
                chars += Environment.NewLine.Length;
            chars += hit.FullLineLength ?? hit.LineText.Length;
        }

        // The CLR limits the number of UTF-16 code units in one string.
        const int maxStringLength = 0x3FFFFFDF;
        if (chars > maxStringLength)
            throw new InvalidOperationException("These results are too large to copy at once. Select fewer lines and try again.");

        var bytes = chars * sizeof(char);
        if (bytes < 25_000_000)
            return null;

        var detail = bytes >= 100_000_000
            ? "This may take considerable time and use a large amount of memory. WeezTail may temporarily become unresponsive."
            : "This may take some time, especially when reading files over the network.";
        return new SearchWarning("Copy large amount of text?",
            $"Copy {count:N0} result(s) totaling approximately {bytes / 1_000_000d:N1} MB to the clipboard?\n\n{detail}",
            "Cancel", "Copy anyway");
    }

    private void NotifyCopyCommands()
    {
        CopyAllResultsCommand.NotifyCanExecuteChanged();
        CopyCurrentResultSetCommand.NotifyCanExecuteChanged();
    }

    private CopySource CaptureCopySource(FileSearchResultViewModel file, SearchHit[] hits)
    {
        FileSession? session = null;
        if (hits.Any(hit => hit.LineTextTruncated))
        {
            if (!_resultGenerationTrackers.TryGetValue(file.FilePath, out var tracker) ||
                !ReferenceEquals(tracker.Result, file) || !tracker.TryGetTab(out var tab))
                throw CopySourceUnavailable();

            session = tab.ActiveSession;
        }

        var source = new CopySource(file, hits, session, file.GenerationEvidence.Token, file.CorrelatedEncoding,
            file.CorrelatedSearchContentVersion);
        VerifyCopySource(source);
        return source;
    }

    private void VerifyCopySource(CopySource source)
    {
        var file = source.File;
        if (!IsCurrentResult(file))
            throw CopySourceUnavailable();

        // Complete captured lines remain safe to copy even when the file has rotated.
        if (source.Session is not { } session)
            return;

        if (file.IsGenerationStale || !_resultGenerationTrackers.TryGetValue(file.FilePath, out var tracker) ||
            !tracker.TryGetTab(out var tab) || tab.IsShutdownOrDisposed || !ReferenceEquals(tab.ActiveSession, session) ||
            session.SearchContentVersion != source.SearchContentVersion || session.EffectiveEncoding != source.Encoding ||
            source.Generation.IsKnown && session.CurrentGenerationToken.IsKnown && session.CurrentGenerationToken != source.Generation)
        {
            throw CopySourceUnavailable();
        }
    }

    private static async Task<string> BuildClipboardTextAsync(CopySource[] files, CancellationToken ct)
    {
        var lines = new string[files.Sum(file => file.Hits.Length)];
        var offset = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < file.Hits.Length; i++)
                lines[offset + i] = file.Hits[i].LineText;

            if (file.Session is { } session)
            {
                if (session.UsesByteNavigation)
                    await RestoreFullByteLinesAsync(file, session, lines, offset, ct).ConfigureAwait(false);
                else
                {
                    if (session.HasNoLineIndex)
                        await session.WaitForInteractiveLoadAsync(ct).ConfigureAwait(false);
                    await RestoreFullLinesAsync(file, session, lines, offset, ct).ConfigureAwait(false);
                }
            }
            offset += file.Hits.Length;
        }

        ct.ThrowIfCancellationRequested();
        return string.Join(Environment.NewLine, lines);
    }

    private static async Task RestoreFullByteLinesAsync(CopySource file, FileSession session, string[] lines, int offset, CancellationToken ct)
    {
        for (var i = 0; i < file.Hits.Length;)
        {
            var hit = file.Hits[i];
            if (!hit.LineTextTruncated)
            {
                i++;
                continue;
            }
            if (!file.Generation.IsKnown || hit.SourceBounds is not { } bounds)
                throw CopySourceUnavailable();

            var count = 1;
            var characters = GetCapturedLineLength(hit);
            var end = bounds.NextStart;
            while (count < CopyBatchMaxLines && i + count < file.Hits.Length &&
                file.Hits[i + count] is { LineTextTruncated: true, SourceBounds: { IsTerminated: true } next } nextHit && next.Start == end)
            {
                var length = checked(GetCapturedLineLength(nextHit) + Environment.NewLine.Length);
                if (length > CopyBatchMaxCharacters - characters)
                    break;
                characters += length;
                end = next.NextStart;
                count++;
            }

            var restored = await session.ReadByteSourceAsync(async (source, token) =>
            {
                if (source.Snapshot.Generation != file.Generation || source.Snapshot.Encoding != file.Encoding ||
                    session.SearchContentVersion != file.SearchContentVersion)
                    throw CopySourceUnavailable();
                if (count == 1)
                {
                    var line = await ByteLogContentReader.ReadCapturedSearchLineAsync(source, bounds, characters, token)
                        .ConfigureAwait(false);
                    return new[] { line.Text };
                }

                var text = await ByteLogContentReader.ReadSelectionAsync(source, [(bounds.Start, end)], characters, token)
                    .ConfigureAwait(false);
                return text.Split(Environment.NewLine, StringSplitOptions.None);
            }, ct).ConfigureAwait(false);
            if (restored.Length != count)
                throw CopySourceUnavailable();
            for (var j = 0; j < count; j++)
            {
                if (!LogViewportService.MatchesSearchHit(restored[j], file.Hits[i + j]))
                    throw CopySourceUnavailable();
                lines[offset + i + j] = restored[j];
            }
            i += count;
        }
    }

    private static async Task RestoreFullLinesAsync(CopySource file, FileSession session,
        string[] lines, int offset, CancellationToken ct)
    {
        FileGenerationToken? generation = file.Generation.IsKnown ? file.Generation : null;

        for (var i = 0; i < file.Hits.Length;)
        {
            var hit = file.Hits[i];
            if (!hit.LineTextTruncated)
            {
                i++;
                continue;
            }

            ct.ThrowIfCancellationRequested();
            var count = 1;
            var characters = GetCapturedLineLength(hit);
            while (count < CopyBatchMaxLines && i + count < file.Hits.Length &&
                file.Hits[i + count].LineTextTruncated && file.Hits[i + count].LineNumber == hit.LineNumber + count)
            {
                var next = file.Hits[i + count];
                var length = GetCapturedLineLength(next);
                if (length > CopyBatchMaxCharacters - characters)
                    break;

                characters += length;
                count++;
            }

            // Let tail updates acquire the write lock between indexed reads.
            var full = await session.WithLineIndexLeaseAsync((index, encoding, token) =>
            {
                generation ??= index.GenerationToken;
                if (encoding != file.Encoding || index.GenerationToken != generation ||
                    session.SearchContentVersion != file.SearchContentVersion)
                    throw CopySourceUnavailable();

                if (hit.LineNumber < 1 || hit.LineNumber > index.LineCount - count + 1L)
                    throw CopySourceUnavailable();

                var startLine = (int)(hit.LineNumber - 1);
                var maximumBytesPerCodeUnit = EncodingHelper.GetEncoding(encoding).GetMaxByteCount(1);
                for (var j = 0; j < count; j++)
                {
                    var line = startLine + j;
                    var endOffset = line + 1 < index.LineCount ? index.LineOffsets[line + 1] : index.FileSize;
                    var byteCount = endOffset - index.LineOffsets[line];
                    // The indexed range includes any CR/LF terminator.
                    var maximumBytes = (GetCapturedLineLength(file.Hits[i + j]) + 2L) * maximumBytesPerCodeUnit;
                    if (byteCount <= 0 || byteCount > maximumBytes)
                        throw CopySourceUnavailable();
                }

                return session.ReadLinesOffUiAsync(index, startLine, count, encoding, token);
            }, ct).ConfigureAwait(false);
            if (full == null || full.Count != count)
                throw CopySourceUnavailable();

            for (var j = 0; j < count; j++)
            {
                var captured = file.Hits[i + j];
                if (full[j].Length != captured.FullLineLength ||
                    captured.FullLineHashCode is { } hash && full[j].GetHashCode(StringComparison.Ordinal) != hash)
                    throw CopySourceUnavailable();
                lines[offset + i + j] = full[j];
            }
            i += count;
        }
    }

    private static int GetCapturedLineLength(SearchHit hit)
        => hit.FullLineLength is { } length && length > 0 ? length : throw CopySourceUnavailable();

    private static IOException CopySourceUnavailable()
        => new("The original search results or full lines are no longer available. Rerun the search. The clipboard was left unchanged.");

    private sealed record CopySource(FileSearchResultViewModel File, SearchHit[] Hits, FileSession? Session,
        FileGenerationToken Generation, FileEncoding Encoding, int SearchContentVersion);
}
