namespace LogReader.Infrastructure.Services;

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;

public partial class SearchService : ISearchService, IIncrementalDiskSearchService, IByteSearchService
{
    private const int BufferSize = 256 * 1024; // 256KB read buffer for search
    private const FileShare LogReadShare = FileShare.ReadWrite | FileShare.Delete;
    private const int GenerationStabilityAttemptCount = 2;
    internal const int MatcherSessionCapacity = 128;
    private readonly Func<string, SearchRequest, FileEncoding, CancellationToken, Task<SearchResult>>? _searchFileAsync;
    private readonly Func<string, bool, Regex> _regexFactory;
    private readonly Func<FileStream, FileGenerationToken>? _generationTokenProvider;
    private readonly object _matcherSessionsGate = new();
    private readonly Dictionary<CancellationToken, MatcherSessionEntry> _matcherSessions = new();
    private readonly LinkedList<CancellationToken> _matcherSessionOrder = new();

    internal int MatcherSessionCount
    {
        get
        {
            lock (_matcherSessionsGate)
                return _matcherSessions.Count;
        }
    }

    public SearchService()
    {
        _regexFactory = RegexPatternFactory.Create;
    }

    internal SearchService(Func<string, SearchRequest, FileEncoding, CancellationToken, Task<SearchResult>> searchFileAsync)
    {
        _searchFileAsync = searchFileAsync;
        _regexFactory = RegexPatternFactory.Create;
    }

    internal SearchService(
        Func<string, bool, Regex> regexFactory,
        Func<FileStream, FileGenerationToken>? generationTokenProvider = null)
    {
        _regexFactory = regexFactory;
        _generationTokenProvider = generationTokenProvider;
    }

    public Task<SearchResult> SearchFileAsync(string filePath, SearchRequest request, FileEncoding encoding, CancellationToken ct = default)
        => SearchFileAsync(filePath, request, encoding, preparedMatcher: null, ct);

    public Task<FilterResult> FilterFileAsync(string filePath, SearchRequest request, FileEncoding encoding, CancellationToken ct = default)
        => Task.Run(() => FilterFileCoreAsync(filePath, request, encoding, preparedMatcher: null, ct));

    private async Task<FilterResult> FilterFileCoreAsync(
        string filePath,
        SearchRequest request,
        FileEncoding encoding,
        PreparedMatcher? preparedMatcher,
        CancellationToken ct)
    {
        var result = new FilterResult { FilePath = filePath };
        var isTimeOnlyFilterApply = IsTimeOnlyFilterApply(request);

        if (string.IsNullOrEmpty(request.Query) && !isTimeOnlyFilterApply)
            return result;

        if (!TimestampParser.TryBuildRange(request.FromTimestamp, request.ToTimestamp, out var timestampRange, out var rangeError))
        {
            result.Error = rangeError;
            return result;
        }

        PreparedMatcher? matcher = null;
        LineScopeMatcher? lineScope = null;
        try
        {
            matcher = isTimeOnlyFilterApply ? null : preparedMatcher ?? PrepareMatcher(request);
            if (matcher?.Error is { } matcherError)
            {
                result.Error = matcherError;
                return result;
            }

            lineScope = GetLineScope(filePath, request);
            if (!request.UseByteLocations && lineScope is { IsEmptyIncludeScope: true })
                return result;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }

        if (!string.IsNullOrWhiteSpace(result.Error) || ct.IsCancellationRequested)
            return result;

        for (var attempt = 0; attempt < GenerationStabilityAttemptCount; attempt++)
        {
            result = new FilterResult { FilePath = filePath };
            try
            {
                var isUnstable = await ScanFilterFileAsync(
                    result,
                    filePath,
                    request,
                    encoding,
                    timestampRange,
                    lineScope,
                    matcher,
                    ct).ConfigureAwait(false);
                if (!isUnstable)
                    return result;
            }
            catch (OperationCanceledException)
            {
                return result;
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                return result;
            }
        }

        return new FilterResult
        {
            FilePath = filePath,
            Error = "The file changed repeatedly while it was being filtered."
        };
    }

    private async Task<bool> ScanFilterFileAsync(
        FilterResult result,
        string filePath,
        SearchRequest request,
        FileEncoding encoding,
        TimestampRange timestampRange,
        LineScopeMatcher? lineScope,
        PreparedMatcher? matcher,
        CancellationToken ct)
    {
        if (request.UseByteLocations)
        {
            await ScanByteFilterFileAsync(result, filePath, request, encoding, timestampRange, lineScope, matcher, ct)
                .ConfigureAwait(false);
            return false;
        }

        // The indexed reader skips a UTF-8 preamble even when UTF-8 was selected manually.
        var diagnostics = BaselineIoDiagnostics.Current;
        using var work = diagnostics?.StartWork("filterScan");
        diagnostics?.Record("filterScanAttempt", filePath);
        var enc = EncodingHelper.GetEncoding(encoding == FileEncoding.Utf8 ? FileEncoding.Utf8Bom : encoding);
        await using var stream = OpenSearchStream(filePath);
        var initialSnapshot = CaptureHandleSnapshot(stream, encoding);
        using var snapshotStream = new SnapshotReadStream(stream, initialSnapshot.Length, "filterScan");
        using var reader = new StreamReader(snapshotStream, enc, detectEncodingFromByteOrderMarks: false, bufferSize: BufferSize);

        if (matcher is { IsLiteral: true } && !timestampRange.HasBounds)
        {
            var evaluated = 0;
            await ReadLiteralLinesAsync(reader, request.EndLineNumber, Evaluate, ct).ConfigureAwait(false);
            result.EvaluatedThroughLine = evaluated;

            bool Evaluate(long number, ReadOnlySpan<char> text, string? _)
            {
                evaluated = checked((int)number);
                return !InScope(request, lineScope, number) || matcher.FindLiteral(text) < 0 ||
                    TryAddFilterHit(result, request, evaluated);
            }
        }
        else
        {
            await ScanFilterLinesAsync(reader, result, request, matcher, timestampRange, lineScope, ct).ConfigureAwait(false);
        }
        var finalSnapshot = CaptureHandleSnapshot(stream);
        if (IsUnstableScan(initialSnapshot, finalSnapshot))
            return true;

        result.GenerationEvidence = AccountForTimestampOnlyScanDrift(
            CorrelateWithCurrentPath(
                filePath,
                ResolveStableSnapshot(initialSnapshot, finalSnapshot)),
            initialSnapshot,
            finalSnapshot);
        diagnostics?.Record("filterScanCompleted", filePath);
        return false;
    }

    private static async Task ScanFilterLinesAsync(
        StreamReader reader, FilterResult result, SearchRequest request, PreparedMatcher? matcher,
        TimestampRange timestampRange, LineScopeMatcher? lineScope, CancellationToken ct)
    {
        var lineNumber = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (lineNumber >= request.EndLineNumber)
                break;

            lineNumber++;
            if (!InScope(request, lineScope, lineNumber))
                continue;

            if (timestampRange.HasBounds)
            {
                if (!TimestampParser.TryParseFromLogLine(line, out var lineTimestamp))
                    continue;

                result.HasParseableTimestamps = true;
                if (!timestampRange.Contains(lineTimestamp))
                    continue;
            }

            if (matcher != null && !matcher.IsMatch(line))
                continue;

            if (!TryAddFilterHit(result, request, lineNumber))
                break;
        }
        result.EvaluatedThroughLine = lineNumber;
    }

    private static bool TryAddFilterHit(FilterResult result, SearchRequest request, int lineNumber)
    {
        if (request.MaxHitsPerFile is { } limit && result.MatchingLineNumbers.Count >= limit)
        {
            result.HitLimitExceeded = true;
            return false;
        }

        result.MatchingLineNumbers.Add(lineNumber);
        return true;
    }

    private static bool InScope(SearchRequest request, LineScopeMatcher? scope, long number)
        => number >= request.StartLineNumber.GetValueOrDefault() && (scope == null || scope.Includes((int)number));

    private async Task<SearchResult> SearchFileAsync(
        string filePath,
        SearchRequest request,
        FileEncoding encoding,
        PreparedMatcher? preparedMatcher,
        CancellationToken ct)
    {
        var result = new SearchResult { FilePath = filePath };
        var isTimeOnlyFilterApply = IsTimeOnlyFilterApply(request);

        if (string.IsNullOrEmpty(request.Query) && !isTimeOnlyFilterApply)
            return result;

        if (!TimestampParser.TryBuildRange(request.FromTimestamp, request.ToTimestamp, out var timestampRange, out var rangeError))
        {
            result.Error = rangeError;
            return result;
        }

        PreparedMatcher? matcher = null;
        LineScopeMatcher? lineScope = null;
        try
        {
            matcher = isTimeOnlyFilterApply ? null : preparedMatcher ?? GetPreparedMatcher(request, ct);
            if (matcher?.Error is { } matcherError)
            {
                result.Error = matcherError;
                return result;
            }

            lineScope = GetLineScope(filePath, request);
            if (lineScope is { IsEmptyIncludeScope: true })
            {
                result.IsEvaluationComplete = true;
                return result;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }

        if (!string.IsNullOrWhiteSpace(result.Error) || ct.IsCancellationRequested)
        {
            result.WasCancelled = ct.IsCancellationRequested;
            return result;
        }

        for (var attempt = 0; attempt < GenerationStabilityAttemptCount; attempt++)
        {
            result = new SearchResult { FilePath = filePath };
            try
            {
                var isUnstable = await ScanSearchFileAsync(
                    result,
                    filePath,
                    request,
                    encoding,
                    timestampRange,
                    lineScope,
                    matcher,
                    ct).ConfigureAwait(false);
                if (request.ResultCheckpoint is { } checkpoint)
                {
                    await checkpoint.ReportAsync(filePath, isUnstable ? 0 : result.Hits.Count).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
                if (!isUnstable)
                    return result;
            }
            catch (OperationCanceledException)
            {
                result.WasCancelled = true;
                return result;
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                return result;
            }
        }

        return new SearchResult
        {
            FilePath = filePath,
            Error = "The file changed repeatedly while it was being searched."
        };
    }

    public Task<SearchResult> SearchFileRangeAsync(
        string filePath,
        SearchRequest request,
        FileEncoding encoding,
        Func<int, int, FileEncoding, CancellationToken, Task<IReadOnlyList<string>>> readLinesAsync,
        CancellationToken ct = default)
        => SearchFileRangeAsync(
            filePath,
            request,
            encoding,
            readLinesAsync,
            preparedMatcher: null,
            ct);

    private async Task<SearchResult> SearchFileRangeAsync(
        string filePath,
        SearchRequest request,
        FileEncoding encoding,
        Func<int, int, FileEncoding, CancellationToken, Task<IReadOnlyList<string>>> readLinesAsync,
        PreparedMatcher? preparedMatcher,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(readLinesAsync);

        var result = new SearchResult { FilePath = filePath };
        var isTimeOnlyFilterApply = IsTimeOnlyFilterApply(request);

        if (string.IsNullOrEmpty(request.Query) && !isTimeOnlyFilterApply)
            return result;

        if (!TimestampParser.TryBuildRange(request.FromTimestamp, request.ToTimestamp, out var timestampRange, out var rangeError))
        {
            result.Error = rangeError;
            return result;
        }

        try
        {
            var matcher = isTimeOnlyFilterApply ? null : preparedMatcher ?? GetPreparedMatcher(request, ct);
            if (matcher?.Error is { } matcherError)
            {
                result.Error = matcherError;
                return result;
            }

            if (!request.StartLineNumber.HasValue || !request.EndLineNumber.HasValue)
                return await SearchFileAsync(filePath, request, encoding, matcher, ct).ConfigureAwait(false);

            if (request.EndLineNumber.Value < request.StartLineNumber.Value)
                return result;

            var lineScope = GetLineScope(filePath, request);

            var startLineNumber = checked((int)Math.Max(1, request.StartLineNumber.Value));
            var endLineNumber = checked((int)Math.Max(0, request.EndLineNumber.Value));
            var lineCount = checked(endLineNumber - startLineNumber + 1);
            if (lineCount <= 0)
                return result;

            if (lineScope is { IsEmptyIncludeScope: true })
            {
                result.EvaluatedThroughLine = endLineNumber;
                result.IsEvaluationComplete = true;
                return result;
            }

            var lines = await readLinesAsync(startLineNumber - 1, lineCount, encoding, ct).ConfigureAwait(false);
            var evaluatedThroughLine = (long)startLineNumber - 1;
            var returnedLineCount = Math.Min(lines.Count, lineCount);
            for (var offset = 0; offset < returnedLineCount; offset++)
            {
                ct.ThrowIfCancellationRequested();

                var lineNumber = startLineNumber + offset;
                evaluatedThroughLine = lineNumber;
                result.EvaluatedThroughLine = evaluatedThroughLine;
                if (lineScope != null && !lineScope.Includes(lineNumber))
                    continue;

                EvaluateSearchLine(result, request, matcher, timestampRange, lineNumber, lines[offset]);

                if (result.HitLimitExceeded && !request.ContinueEvaluatingAfterHitLimit)
                    break;
            }

            result.EvaluatedThroughLine = evaluatedThroughLine;
            result.IsEvaluationComplete =
                (!result.HitLimitExceeded || request.ContinueEvaluatingAfterHitLimit) &&
                (returnedLineCount >= lineCount || lines.Count < lineCount);
        }
        catch (OperationCanceledException)
        {
            result.WasCancelled = true;
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }

        return result;
    }

    private async Task<bool> ScanSearchFileAsync(
        SearchResult result,
        string filePath,
        SearchRequest request,
        FileEncoding encoding,
        TimestampRange timestampRange,
        LineScopeMatcher? lineScope,
        PreparedMatcher? matcher,
        CancellationToken ct)
    {
        if (request.UseByteLocations)
        {
            await ScanByteSearchFileAsync(result, filePath, request, encoding, timestampRange, lineScope, matcher, ct)
                .ConfigureAwait(false);
            return false;
        }

        var diagnostics = BaselineIoDiagnostics.Current;
        using var work = diagnostics?.StartWork("searchScan");
        diagnostics?.Record("searchScanAttempt", filePath);
        var enc = EncodingHelper.GetEncoding(encoding == FileEncoding.Utf8 ? FileEncoding.Utf8Bom : encoding);
        await using var stream = OpenSearchStream(filePath);
        var initialSnapshot = CaptureHandleSnapshot(stream, encoding);
        using var snapshotStream = new SnapshotReadStream(stream, initialSnapshot.Length, "searchScan");
        using var reader = new StreamReader(snapshotStream, enc, detectEncodingFromByteOrderMarks: false, bufferSize: BufferSize);

        var progress = request.ResultCheckpoint is { } checkpoint ? new ScanProgress(checkpoint, result) : null;
        if (matcher is { IsLiteral: true } && !timestampRange.HasBounds && request.TimestampAggregation == null)
        {
            result.EvaluatedThroughLine = 0;
            await ReadLiteralLinesAsync(reader, request.EndLineNumber, Evaluate, ct, progress).ConfigureAwait(false);

            bool Evaluate(long number, ReadOnlySpan<char> text, string? line)
            {
                result.EvaluatedThroughLine = number;
                if (!InScope(request, lineScope, number))
                    return true;

                var first = matcher.FindLiteral(text);
                if (first < 0)
                    return true;

                AddLiteralHits(result, request, matcher, number, line ?? text.ToString(), first, null);
                return !result.HitLimitExceeded || request.ContinueEvaluatingAfterHitLimit;
            }
        }
        else
        {
            await ScanLinesAsync(reader, result, request, matcher, timestampRange, lineScope, progress, ct).ConfigureAwait(false);
        }

        result.IsEvaluationComplete = !result.HitLimitExceeded || request.ContinueEvaluatingAfterHitLimit;

        var finalSnapshot = CaptureHandleSnapshot(stream);
        if (IsUnstableScan(initialSnapshot, finalSnapshot))
            return true;

        result.ScannedFileSize = initialSnapshot.Length;
        result.ScannedLastWriteTimeUtc = initialSnapshot.LastWriteTimeUtc;
        var generationEvidence = CorrelateWithCurrentPath(
            filePath,
            ResolveStableSnapshot(initialSnapshot, finalSnapshot),
            out var changedAfterScan);
        result.FileChangedDuringOrAfterScan = initialSnapshot.Length != finalSnapshot.Length || changedAfterScan;
        result.GenerationEvidence = AccountForTimestampOnlyScanDrift(
            generationEvidence,
            initialSnapshot,
            finalSnapshot);
        if (result.IsEvaluationComplete && !result.FileChangedDuringOrAfterScan &&
            generationEvidence.Correlation != FileGenerationCorrelation.Stale)
            diagnostics?.Record("searchScanCompleted", filePath);
        return false;
    }

    private sealed class ScanProgress(SearchResultCheckpoint checkpoint, SearchResult result)
    {
        private const int BatchSize = 1_000;
        private int _next = BatchSize;
        private bool _approved;

        public bool Due => !_approved && (result.Hits.Count >= _next || checkpoint.HasDecision);

        public async Task ReportAsync(CancellationToken ct)
        {
            _next = result.Hits.Count + BatchSize;
            // Only skip future checks if we know this report joined the shared decision.
            _approved = checkpoint.HasDecision;
            await checkpoint.ReportAsync(result.FilePath, result.Hits.Count).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }

    private static async Task ScanLinesAsync(
        StreamReader reader, SearchResult result, SearchRequest request, PreparedMatcher? matcher,
        TimestampRange timestampRange, LineScopeMatcher? lineScope, ScanProgress? progress, CancellationToken ct)
    {
        long lineNumber = 0;
        long evaluatedThroughLine = 0;
        while (true)
        {
            // A decision from another file also pauses reads of excluded lines.
            if (progress?.Due == true)
                await progress.ReportAsync(ct).ConfigureAwait(false);

            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line == null)
                break;

            ct.ThrowIfCancellationRequested();
            lineNumber++;

            if (request.EndLineNumber.HasValue && lineNumber > request.EndLineNumber.Value)
                break;

            evaluatedThroughLine = lineNumber;
            result.EvaluatedThroughLine = evaluatedThroughLine;
            if (request.StartLineNumber.HasValue && lineNumber < request.StartLineNumber.Value)
                continue;
            if (lineScope != null && !lineScope.Includes((int)lineNumber))
                continue;

            EvaluateSearchLine(result, request, matcher, timestampRange, lineNumber, line);

            if (result.HitLimitExceeded && !request.ContinueEvaluatingAfterHitLimit)
                break;
        }

        result.EvaluatedThroughLine = evaluatedThroughLine;
    }

    private delegate bool LiteralLineHandler(long number, ReadOnlySpan<char> text, string? existingLine);

    // Search directly in decoded text so a literal miss needs neither a line string nor a match object.
    private static async Task ReadLiteralLinesAsync(
        StreamReader reader, long? endLine, LiteralLineHandler evaluate, CancellationToken ct, ScanProgress? progress = null)
    {
        var buffer = new char[32 * 1024];
        var skipLf = false;
        long lineNumber = 0;
        var pending = 0;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(pending), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (read == 0)
            {
                if (pending > 0)
                    evaluate(++lineNumber, buffer.AsSpan(0, pending), null);
                return;
            }

            var available = pending + read;
            var offset = 0;
            while (offset < available)
            {
                if (!ScanBlock(buffer.AsSpan(offset, available - offset), ref offset))
                    return;
                if (offset < available)
                    await progress!.ReportAsync(ct).ConfigureAwait(false);
            }
            if (progress?.Due == true)
                await progress.ReportAsync(ct).ConfigureAwait(false);
            if (pending == buffer.Length)
            {
                // Only exceptionally long lines need a separate string before matching.
                var remainder = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var line = string.Concat(buffer.AsSpan(), remainder.AsSpan());
                if (!evaluate(++lineNumber, line.AsSpan(), line))
                    return;
                pending = 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        bool ScanBlock(ReadOnlySpan<char> text, ref int offset)
        {
            offset += text.Length;
            if (skipLf && text[0] == '\n')
                text = text[1..];
            skipLf = false;
            while (!text.IsEmpty)
            {
                ct.ThrowIfCancellationRequested();
                if (lineNumber >= endLine)
                    return false;

                var length = text.IndexOfAny('\r', '\n');
                if (length < 0)
                    break;
                if (!evaluate(++lineNumber, text[..length], null))
                    return false;

                var cr = text[length] == '\r';
                text = text[(length + 1)..];
                if (cr)
                {
                    if (text.IsEmpty)
                        skipLf = true;
                    else if (text[0] == '\n')
                        text = text[1..];
                }
                if (progress?.Due == true && !text.IsEmpty)
                {
                    // Resume in the same decoded buffer after the asynchronous decision.
                    offset -= text.Length;
                    return true;
                }
            }

            // Carry the unfinished line across reads, including split CRLF and surrogate pairs.
            pending = text.Length;
            text.CopyTo(buffer);
            return true;
        }
    }

    public Task<IReadOnlyList<SearchResult>> SearchFilesAsync(
        SearchRequest request,
        IDictionary<string, FileEncoding> fileEncodings,
        CancellationToken ct = default)
        => SearchFilesCoreAsync(request, fileEncodings, fileCompleted: null, ct);

    Task<IReadOnlyList<SearchResult>> IIncrementalDiskSearchService.SearchFilesIncrementallyAsync(
        SearchRequest request,
        IDictionary<string, FileEncoding> fileEncodings,
        Action<SearchResult> fileCompleted,
        CancellationToken ct)
        => SearchFilesCoreAsync(request, fileEncodings, fileCompleted, ct);

    private async Task<IReadOnlyList<SearchResult>> SearchFilesCoreAsync(
        SearchRequest request,
        IDictionary<string, FileEncoding> fileEncodings,
        Action<SearchResult>? fileCompleted,
        CancellationToken ct)
    {
        var plan = AdaptiveParallelismPolicy.CreatePlan(
            ToParallelismOperation(request.Usage),
            request.FilePaths);
        AdaptiveParallelismDiagnostics.WritePlan(plan);

        if (plan.TargetCount == 0)
            return Array.Empty<SearchResult>();

        var results = new SearchResult?[plan.TargetCount];
        var preparedMatcher = _searchFileAsync == null && !IsTimeOnlyFilterApply(request)
            ? PrepareMatcher(request)
            : null;
        var workOrder = AdaptiveParallelismScheduler.BuildInterleavedWorkOrder(plan);
        var nextIndex = -1;
        var workerCount = Math.Min(plan.GlobalLimit, plan.TargetCount);
        using var gates = AdaptiveParallelismGateSet.Create(plan);
        var workers = request.UseByteLocations && request.WaitForByteSearchAdmission is { } waitForAdmission
            // Opening placeholders wait outside the scan gates. A stalled share leaves slots for ready targets.
            ? workOrder.Select(index => Task.Run(() => RunReadyTargetAsync(index, waitForAdmission), ct)).ToArray()
            : Enumerable.Range(0, workerCount)
                // A synchronous SMB open must leave other interactive workers free to start.
                .Select(_ => fileCompleted == null ? RunWorkerAsync() : Task.Run(RunWorkerAsync, ct))
                .ToArray();

        await Task.WhenAll(workers).ConfigureAwait(false);
        return results
            .Select(result => result!)
            .ToArray();

        async Task RunWorkerAsync()
        {
            while (true)
            {
                var workOrderIndex = Interlocked.Increment(ref nextIndex);
                if (workOrderIndex >= workOrder.Count)
                    return;

                await SearchAndPublishAsync(workOrder[workOrderIndex]).ConfigureAwait(false);
            }
        }

        async Task RunReadyTargetAsync(int targetIndex, Func<string, CancellationToken, Task<ByteSearchAdmission>> wait)
        {
            var path = request.FilePaths[targetIndex];
            var admission = await wait(path, ct).ConfigureAwait(false);
            if (admission.Error is { } error)
                Publish(targetIndex, new SearchResult { FilePath = path, Error = error });
            else
                await SearchAndPublishAsync(targetIndex, admission.Encoding).ConfigureAwait(false);
        }

        async Task SearchAndPublishAsync(int targetIndex, FileEncoding? readyEncoding = null)
        {
            SearchResult result;
            using (await gates.AcquireAsync(plan.Targets[targetIndex], ct).ConfigureAwait(false))
                result = await SearchTargetAsync(targetIndex, readyEncoding).ConfigureAwait(false);
            Publish(targetIndex, result);
        }

        void Publish(int targetIndex, SearchResult result)
        {
            results[targetIndex] = result;
            if (!result.WasCancelled && !ct.IsCancellationRequested)
                fileCompleted?.Invoke(result);
        }

        async Task<SearchResult> SearchTargetAsync(int targetIndex, FileEncoding? readyEncoding)
        {
            var filePath = request.FilePaths[targetIndex];
            var encoding = readyEncoding ?? (fileEncodings.TryGetValue(filePath, out var enc) ? enc : FileEncoding.Utf8);
            if (_searchFileAsync != null)
                return await _searchFileAsync(filePath, request, encoding, ct).ConfigureAwait(false);

            return await SearchFileAsync(filePath, request, encoding, preparedMatcher, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<SearchResult>> SearchFilesBoundedAsync(
        SearchRequest request,
        IDictionary<string, FileEncoding> fileEncodings,
        int maximumConcurrency,
        Func<string, CancellationToken, ValueTask<IDisposable>> acquireOperationAsync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(fileEncodings);
        ArgumentNullException.ThrowIfNull(acquireOperationAsync);
        if (maximumConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrency));
        if (request.FilePaths.Count == 0)
            return Array.Empty<SearchResult>();

        var preparedMatcher = _searchFileAsync == null && !IsTimeOnlyFilterApply(request)
            ? PrepareMatcher(request)
            : null;
        return await BoundedSearchBatchRunner.RunAsync(
            request.FilePaths, workOrder: null, maximumConcurrency, acquireOperationAsync,
            (filePath, token) =>
            {
                var encoding = fileEncodings.TryGetValue(filePath, out var configured) ? configured : FileEncoding.Utf8;
                return _searchFileAsync != null
                    ? _searchFileAsync(filePath, request, encoding, token)
                    : SearchFileAsync(filePath, request, encoding, preparedMatcher, token);
            }, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SearchResult>> SearchFilesBoundedWithEncodingAsync(
        SearchRequest request,
        int maximumConcurrency,
        Func<string, FileEncoding> resolveEncoding,
        Func<string, CancellationToken, ValueTask<IDisposable>> acquireOperationAsync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resolveEncoding);
        ArgumentNullException.ThrowIfNull(acquireOperationAsync);
        if (maximumConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrency));
        if (request.FilePaths.Count == 0)
            return Array.Empty<SearchResult>();

        var plan = AdaptiveParallelismPolicy.CreatePlan(AdaptiveParallelismOperation.DiskSearch, request.FilePaths);
        AdaptiveParallelismDiagnostics.WritePlan(plan);
        var workOrder = AdaptiveParallelismScheduler.BuildInterleavedWorkOrder(plan);
        var preparedMatcher = _searchFileAsync == null && !IsTimeOnlyFilterApply(request)
            ? PrepareMatcher(request)
            : null;
        return await BoundedSearchBatchRunner.RunAsync(
            request.FilePaths, workOrder, maximumConcurrency, acquireOperationAsync,
            async (filePath, token) =>
            {
                var encoding = resolveEncoding(filePath);
                var result = _searchFileAsync != null
                    ? await _searchFileAsync(filePath, request, encoding, token).ConfigureAwait(false)
                    : await SearchFileAsync(filePath, request, encoding, preparedMatcher, token).ConfigureAwait(false);
                result.ResolvedEncoding = encoding;
                return result;
            }, ct).ConfigureAwait(false);
    }

    public async Task<BoundedSearchBatchResult> SearchFilesBoundedWithEncodingPartialAsync(
        SearchRequest request,
        int maximumConcurrency,
        Func<string, FileEncoding> resolveEncoding,
        Func<string, CancellationToken, ValueTask<IDisposable>> acquireOperationAsync,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resolveEncoding);
        ArgumentNullException.ThrowIfNull(acquireOperationAsync);
        if (maximumConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumConcurrency));
        if (request.FilePaths.Count == 0)
            return new BoundedSearchBatchResult([], WasCancelled: false);

        var plan = AdaptiveParallelismPolicy.CreatePlan(AdaptiveParallelismOperation.DiskSearch, request.FilePaths);
        AdaptiveParallelismDiagnostics.WritePlan(plan);
        var workOrder = AdaptiveParallelismScheduler.BuildInterleavedWorkOrder(plan);
        var preparedMatcher = _searchFileAsync == null && !IsTimeOnlyFilterApply(request)
            ? PrepareMatcher(request)
            : null;
        return await BoundedSearchBatchRunner.RunPartialAsync(
            request.FilePaths, workOrder, maximumConcurrency, acquireOperationAsync,
            async (filePath, token) =>
            {
                var encoding = resolveEncoding(filePath);
                var result = _searchFileAsync != null
                    ? await _searchFileAsync(filePath, request, encoding, token).ConfigureAwait(false)
                    : await SearchFileAsync(filePath, request, encoding, preparedMatcher, token).ConfigureAwait(false);
                result.ResolvedEncoding = encoding;
                return result;
            }, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<FilterResult>> FilterFilesAsync(
        SearchRequest request,
        IDictionary<string, FileEncoding> fileEncodings,
        CancellationToken ct = default)
        => Task.Run(() => FilterFilesCoreAsync(request, fileEncodings, ct));

    private async Task<IReadOnlyList<FilterResult>> FilterFilesCoreAsync(
        SearchRequest request,
        IDictionary<string, FileEncoding> fileEncodings,
        CancellationToken ct)
    {
        var plan = AdaptiveParallelismPolicy.CreatePlan(
            AdaptiveParallelismOperation.FilterApply,
            request.FilePaths);
        AdaptiveParallelismDiagnostics.WritePlan(plan);

        if (plan.TargetCount == 0)
            return Array.Empty<FilterResult>();

        ct.ThrowIfCancellationRequested();

        var results = new FilterResult?[plan.TargetCount];
        var preparedMatcher = !IsTimeOnlyFilterApply(request)
            ? PrepareMatcher(request)
            : null;
        var workOrder = AdaptiveParallelismScheduler.BuildInterleavedWorkOrder(plan);
        var nextIndex = -1;
        var workerCount = Math.Min(plan.GlobalLimit, plan.TargetCount);
        using var gates = AdaptiveParallelismGateSet.Create(plan);
        var workers = Enumerable.Range(0, workerCount)
            .Select(_ => RunWorkerAsync())
            .ToArray();

        await Task.WhenAll(workers).ConfigureAwait(false);
        return results.Select(result => result!).ToArray();

        async Task RunWorkerAsync()
        {
            while (true)
            {
                var workOrderIndex = Interlocked.Increment(ref nextIndex);
                if (workOrderIndex >= workOrder.Count)
                    return;

                var targetIndex = workOrder[workOrderIndex];
                using (await gates.AcquireAsync(plan.Targets[targetIndex], ct).ConfigureAwait(false))
                {
                    var filePath = request.FilePaths[targetIndex];
                    var encoding = fileEncodings.TryGetValue(filePath, out var enc) ? enc : FileEncoding.Utf8;
                    results[targetIndex] = await FilterFileCoreAsync(
                        filePath,
                        request,
                        encoding,
                        preparedMatcher,
                        ct).ConfigureAwait(false);
                }
            }
        }
    }

    private static AdaptiveParallelismOperation ToParallelismOperation(SearchRequestUsage usage)
        => usage switch
        {
            SearchRequestUsage.FilterApply => AdaptiveParallelismOperation.FilterApply,
            _ => AdaptiveParallelismOperation.DiskSearch
        };

    private static bool IsTimeOnlyFilterApply(SearchRequest request)
        => request.Usage == SearchRequestUsage.FilterApply &&
           string.IsNullOrEmpty(request.Query) &&
           HasTimestampRange(request);

    private static bool HasTimestampRange(SearchRequest request)
        => !string.IsNullOrWhiteSpace(request.FromTimestamp) ||
           !string.IsNullOrWhiteSpace(request.ToTimestamp);

    private PreparedMatcher GetPreparedMatcher(SearchRequest request, CancellationToken ct)
    {
        if (!request.IsRegex || !ct.CanBeCanceled || ct.IsCancellationRequested)
            return PrepareMatcher(request);

        var signature = new MatcherSignature(request.Query, request.IsRegex, request.CaseSensitive);
        MatcherSessionEntry? replacedEntry = null;
        MatcherSessionEntry? evictedEntry = null;
        PreparedMatcher matcher;
        lock (_matcherSessionsGate)
        {
            if (_matcherSessions.TryGetValue(ct, out var existing) && existing.Signature == signature)
                return existing.Matcher;

            if (existing != null)
            {
                RemoveMatcherSessionLocked(ct, existing);
                replacedEntry = existing;
            }

            var entry = new MatcherSessionEntry(signature, PrepareMatcher(request));
            entry.OrderNode = _matcherSessionOrder.AddLast(ct);
            _matcherSessions[ct] = entry;
            entry.CancellationRegistration = ct.Register(() => RemoveMatcherSession(ct, entry));
            matcher = entry.Matcher;

            if (_matcherSessions.Count > MatcherSessionCapacity &&
                _matcherSessionOrder.First is { } oldestNode &&
                _matcherSessions.TryGetValue(oldestNode.Value, out var oldestEntry))
            {
                RemoveMatcherSessionLocked(oldestNode.Value, oldestEntry);
                evictedEntry = oldestEntry;
            }
        }

        replacedEntry?.CancellationRegistration.Dispose();
        evictedEntry?.CancellationRegistration.Dispose();
        return matcher;
    }

    private void RemoveMatcherSession(CancellationToken ct, MatcherSessionEntry entry)
    {
        lock (_matcherSessionsGate)
        {
            if (_matcherSessions.TryGetValue(ct, out var current) && ReferenceEquals(current, entry))
                RemoveMatcherSessionLocked(ct, entry);
        }
    }

    private void RemoveMatcherSessionLocked(CancellationToken ct, MatcherSessionEntry entry)
    {
        _matcherSessions.Remove(ct);
        if (entry.OrderNode?.List != null)
            _matcherSessionOrder.Remove(entry.OrderNode);
    }

    private PreparedMatcher PrepareMatcher(SearchRequest request)
    {
        try
        {
            var regex = request.IsRegex ? _regexFactory(request.Query, request.CaseSensitive) : null;
            return new PreparedMatcher(request.Query, request.CaseSensitive, regex, error: null);
        }
        catch (Exception ex)
        {
            return new PreparedMatcher(request.Query, request.CaseSensitive, regex: null, ex.Message);
        }
    }

    private sealed class PreparedMatcher(string query, bool caseSensitive, Regex? regex, string? error)
    {
        private readonly StringComparison _comparison = caseSensitive
            ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        public string? Error { get; } = error;
        public bool IsLiteral => regex == null;
        public int LiteralLength => query.Length;

        public int FindLiteral(string line, int start = 0) => line.IndexOf(query, start, _comparison);

        public int FindLiteral(ReadOnlySpan<char> line) => line.IndexOf(query, _comparison);

        public bool IsMatch(string line) => regex?.IsMatch(line) ?? FindLiteral(line) >= 0;
        public bool IsMatch(ReadOnlySpan<char> line) => regex != null ? regex.IsMatch(line) : FindLiteral(line) >= 0;

        public LineMatchState GetRegexMatches(string line) => new(line, query, caseSensitive, regex);
    }

    private sealed class MatcherSessionEntry
    {
        public MatcherSessionEntry(MatcherSignature signature, PreparedMatcher matcher)
        {
            Signature = signature;
            Matcher = matcher;
        }

        public MatcherSignature Signature { get; }

        public PreparedMatcher Matcher { get; }

        public CancellationTokenRegistration CancellationRegistration { get; set; }

        public LinkedListNode<CancellationToken>? OrderNode { get; set; }
    }

    private readonly record struct MatcherSignature(string Query, bool IsRegex, bool CaseSensitive);

    private static LineScopeMatcher? GetLineScope(string filePath, SearchRequest request)
    {
        var lineScope = GetLineScopeDefinition(filePath, request);
        return lineScope == null ? null : new LineScopeMatcher(lineScope);
    }

    private static SearchLineScope? GetLineScopeDefinition(string filePath, SearchRequest request)
    {
        if (request.LineScopesByFilePath.TryGetValue(filePath, out var lineScope))
            return lineScope;

        if (!request.AllowedLineNumbersByFilePath.TryGetValue(filePath, out var allowedLines))
            return null;

        return new SearchLineScope
        {
            Mode = SearchLineScopeMode.IncludeOnly,
            LineNumbers = allowedLines
        };
    }

    private FileStream OpenSearchStream(string filePath)
        => new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            LogReadShare,
            BufferSize,
            FileOptions.SequentialScan | FileOptions.Asynchronous);

    private static long GetSnapshotLength(long fileLength, FileEncoding encoding)
        => encoding is FileEncoding.Utf16 or FileEncoding.Utf16Be
            ? fileLength & ~1L
            : fileLength;

    private FileHandleSnapshot CaptureHandleSnapshot(FileStream stream, FileEncoding? scanEncoding = null)
    {
        BaselineIoDiagnostics.Current?.Record("searchMetadataProbe", stream.Name);
        if (_generationTokenProvider == null && FileGenerationTokenProvider.TryCaptureSnapshot(stream) is { } snapshot)
        {
            return scanEncoding.HasValue
                ? snapshot with { Length = GetSnapshotLength(snapshot.Length, scanEncoding.Value) }
                : snapshot;
        }

        // Bound the scan before calling an injected provider. Later checks need the raw length.
        long? extent = scanEncoding.HasValue ? GetSnapshotLength(stream.Length, scanEncoding.Value) : null;
        return new FileHandleSnapshot(
            GetGenerationTokenOrUnknown(stream),
            extent ?? stream.Length,
            GetLastWriteTimeUtcOrDefault(stream));
    }

    private FileGenerationToken GetGenerationTokenOrUnknown(FileStream stream)
    {
        try
        {
            return _generationTokenProvider?.Invoke(stream) ?? FileGenerationTokenProvider.Capture(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return FileGenerationToken.Unknown;
        }
    }

    private static DateTime GetLastWriteTimeUtcOrDefault(FileStream stream)
    {
        try
        {
            return ChunkedLogReaderService.GetLastWriteTimeUtc(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return default;
        }
    }

    private static bool IsUnstableScan(FileHandleSnapshot initial, FileHandleSnapshot final)
    {
        if (initial.GenerationToken.IsKnown &&
            final.GenerationToken.IsKnown &&
            initial.GenerationToken != final.GenerationToken)
        {
            return true;
        }

        if (final.Length < initial.Length)
            return true;

        return false;
    }

    private static FileGenerationToken ResolveStableToken(FileHandleSnapshot initial, FileHandleSnapshot final)
    {
        if (initial.GenerationToken.IsKnown && final.GenerationToken.IsKnown)
        {
            return initial.GenerationToken == final.GenerationToken
                ? final.GenerationToken
                : FileGenerationToken.Unknown;
        }

        return initial.GenerationToken.IsKnown
            ? initial.GenerationToken
            : final.GenerationToken;
    }

    private static FileScanGenerationEvidence AccountForTimestampOnlyScanDrift(
        FileScanGenerationEvidence evidence,
        FileHandleSnapshot initial,
        FileHandleSnapshot final)
    {
        if (evidence.Correlation == FileGenerationCorrelation.Stale ||
            initial.Length != final.Length ||
            initial.LastWriteTimeUtc == default ||
            final.LastWriteTimeUtc == default ||
            initial.LastWriteTimeUtc == final.LastWriteTimeUtc)
        {
            return evidence;
        }

        return evidence with { Correlation = FileGenerationCorrelation.Unknown };
    }

    private static FileHandleSnapshot ResolveStableSnapshot(FileHandleSnapshot initial, FileHandleSnapshot final)
        => final with
        {
            GenerationToken = ResolveStableToken(initial, final),
            LastWriteTimeUtc = final.LastWriteTimeUtc != default
                ? final.LastWriteTimeUtc
                : initial.LastWriteTimeUtc
        };

    private FileScanGenerationEvidence CorrelateWithCurrentPath(
        string filePath,
        FileHandleSnapshot scannedSnapshot)
        => CorrelateWithCurrentPath(filePath, scannedSnapshot, out _);

    private FileScanGenerationEvidence CorrelateWithCurrentPath(
        string filePath,
        FileHandleSnapshot scannedSnapshot,
        out bool changed)
    {
        changed = false;
        var scannedToken = scannedSnapshot.GenerationToken;
        if (!scannedToken.IsKnown)
            return FileScanGenerationEvidence.Unknown;

        try
        {
            using var currentStream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                LogReadShare,
                bufferSize: 1,
                FileOptions.RandomAccess);
            var currentSnapshot = CaptureHandleSnapshot(currentStream);
            var currentToken = currentSnapshot.GenerationToken;
            changed = currentSnapshot.Length != scannedSnapshot.Length ||
                      scannedSnapshot.LastWriteTimeUtc != default &&
                      currentSnapshot.LastWriteTimeUtc != default &&
                      currentSnapshot.LastWriteTimeUtc != scannedSnapshot.LastWriteTimeUtc;
            if (currentSnapshot.Length < scannedSnapshot.Length)
                return new FileScanGenerationEvidence(scannedToken, FileGenerationCorrelation.Stale);

            if (!currentToken.IsKnown)
                return new FileScanGenerationEvidence(scannedToken, FileGenerationCorrelation.Unknown);

            if (currentToken != scannedToken)
                return new FileScanGenerationEvidence(scannedToken, FileGenerationCorrelation.Stale);

            var hasTimestampOnlyDrift = currentSnapshot.Length == scannedSnapshot.Length &&
                                        scannedSnapshot.LastWriteTimeUtc != default &&
                                        currentSnapshot.LastWriteTimeUtc != default &&
                                        currentSnapshot.LastWriteTimeUtc != scannedSnapshot.LastWriteTimeUtc;
            if (hasTimestampOnlyDrift)
                return new FileScanGenerationEvidence(scannedToken, FileGenerationCorrelation.Unknown);

            return new FileScanGenerationEvidence(
                scannedToken,
                FileGenerationCorrelation.Current);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            changed = true;
            return new FileScanGenerationEvidence(scannedToken, FileGenerationCorrelation.Stale);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new FileScanGenerationEvidence(scannedToken, FileGenerationCorrelation.Unknown);
        }
    }

    private static void EvaluateSearchLine(
        SearchResult result,
        SearchRequest request,
        PreparedMatcher? matcher,
        in TimestampRange timestampRange,
        long lineNumber,
        string line)
    {
        ParsedTimestamp? lineTimestamp = null;
        var firstStart = -1;
        if (timestampRange.HasBounds || request.TimestampAggregation != null)
        {
            // Timestamp availability is scoped to this scan attempt, even if every
            // parseable line misses the query or lies outside the requested range.
            if (result.HasParseableTimestamps && request.TimestampAggregation == null && matcher is { IsLiteral: true })
            {
                firstStart = matcher.FindLiteral(line);
                if (firstStart < 0)
                    return;
            }

            if (!TimestampParser.TryParseFromLogLine(line, out var parsedTimestamp))
                return;

            lineTimestamp = parsedTimestamp;
            result.HasParseableTimestamps = true;
            if (!timestampRange.Contains(parsedTimestamp))
                return;
        }

        if (matcher == null)
        {
            AddTimeOnlyFilterHit(result, request, lineNumber, lineTimestamp);
            return;
        }

        if (matcher.IsLiteral)
        {
            if (firstStart < 0)
                firstStart = matcher.FindLiteral(line);
            if (firstStart >= 0)
                AddLiteralHits(result, request, matcher, lineNumber, line, firstStart, lineTimestamp);
            return;
        }

        AddRegexHits(result, request, matcher, lineNumber, line, lineTimestamp);
    }

    private static void AddRegexHits(
        SearchResult result, SearchRequest request, PreparedMatcher matcher,
        long lineNumber, string line, ParsedTimestamp? lineTimestamp)
    {
        var matches = matcher.GetRegexMatches(line);
        if (!matches.TryNext(out var span))
            return;

        var (start, length) = span;
        SearchResultHelpers.RetainedLineText? retained = null;
        var hit = request.MaxHitsPerFile is { } limit && result.Hits.Count >= limit
            ? null : CreateLineHit(request, lineNumber, line, start, length, out retained);
        do
        {
            if (hit != null)
                AddSpan(hit, retained, span.start, span.length);
        } while (matches.TryNext(out span));

        // A timeout partway through the line must not publish partial counts or spans.
        SearchResultHelpers.AccountMatchingLine(result, request, matches.Occurrences, lineTimestamp);
        if (hit == null)
        {
            result.HitLimitExceeded = true;
            result.FirstOmittedMatchingLine ??= lineNumber;
            return;
        }

        if (hit.Matches.Count == 0)
            hit.Matches.Add(CreateOriginalMatchSpan(start, length));
        result.Hits.Add(hit);
    }

    private static void AddLiteralHits(
        SearchResult result, SearchRequest request, PreparedMatcher matcher,
        long lineNumber, string line, int firstStart, ParsedTimestamp? lineTimestamp)
    {
        var length = matcher.LiteralLength;
        SearchResultHelpers.RetainedLineText? retained = null;
        var hit = AtHitLimit(result, request, lineNumber)
            ? null : CreateLineHit(request, lineNumber, line, firstStart, length, out retained);

        var occurrences = 0;
        for (var start = firstStart; start >= 0; start = matcher.FindLiteral(line, start + length))
        {
            occurrences++;
            if (hit != null)
                AddSpan(hit, retained, start, length);
        }

        SearchResultHelpers.AccountMatchingLine(result, request, occurrences, lineTimestamp);
        if (hit != null)
            result.Hits.Add(hit);
    }

    private static bool AtHitLimit(SearchResult result, SearchRequest request, long lineNumber)
    {
        if (request.MaxHitsPerFile is not { } limit || result.Hits.Count < limit)
            return false;

        result.HitLimitExceeded = true;
        result.FirstOmittedMatchingLine ??= lineNumber;
        return true;
    }

    private static SearchHit CreateLineHit(
        SearchRequest request, long lineNumber, string line, int start, int length,
        out SearchResultHelpers.RetainedLineText? retained)
    {
        retained = request.Usage == SearchRequestUsage.FilterApply
            ? null : SearchResultHelpers.RetainLineText(line, start, length, request.MaxRetainedLineTextLength);
        var truncated = retained != null && (retained.WindowStart > 0 || retained.WindowEnd < line.Length);
        return new SearchHit
        {
            LineNumber = lineNumber,
            LineText = retained?.Text ?? string.Empty,
            MatchStart = start,
            MatchLength = length,
            OriginalMatchStart = start,
            OriginalMatchLength = length,
            LineTextTruncated = truncated,
            FullLineLength = truncated ? line.Length : null,
            FullLineHashCode = truncated ? line.GetHashCode(StringComparison.Ordinal) : null
        };
    }

    private static void AddSpan(SearchHit hit, SearchResultHelpers.RetainedLineText? retained, int start, int length)
    {
        var span = retained == null ? CreateOriginalMatchSpan(start, length) : CreateRetainedMatchSpan(start, length, retained);
        if (span == null)
            return;

        if (hit.Matches.Count == 0)
        {
            hit.MatchStart = span.MatchStart;
            hit.MatchLength = span.MatchLength;
            hit.OriginalMatchStart = span.OriginalMatchStart;
            hit.OriginalMatchLength = span.OriginalMatchLength;
        }
        hit.Matches.Add(span);
    }

    private static void AddTimeOnlyFilterHit(
        SearchResult result,
        SearchRequest request,
        long lineNumber,
        ParsedTimestamp? lineTimestamp = null)
    {
        SearchResultHelpers.AccountMatchingLine(result, request, 1, lineTimestamp);
        if (AtHitLimit(result, request, lineNumber))
            return;

        result.Hits.Add(new SearchHit
        {
            LineNumber = lineNumber,
            LineText = string.Empty
        });
    }

    private static SearchMatchSpan CreateOriginalMatchSpan(int start, int length)
        => new()
        {
            MatchStart = start,
            MatchLength = length,
            OriginalMatchStart = start,
            OriginalMatchLength = length
        };

    private static SearchMatchSpan? CreateRetainedMatchSpan(int start, int length, SearchResultHelpers.RetainedLineText retainedLine)
    {
        var end = start + length;
        var visibleStart = Math.Max(start, retainedLine.WindowStart);
        var visibleEnd = Math.Min(end, retainedLine.WindowEnd);
        if (visibleEnd <= visibleStart)
            return null;

        return new SearchMatchSpan
        {
            MatchStart = retainedLine.PrefixLength + visibleStart - retainedLine.WindowStart,
            MatchLength = visibleEnd - visibleStart,
            OriginalMatchStart = start,
            OriginalMatchLength = length
        };
    }

    private sealed class LineScopeMatcher
    {
        private readonly IReadOnlyList<int> _lineNumbers;
        private readonly HashSet<int>? _fallbackSet;
        private readonly SearchLineScopeMode _mode;

        private int _position;
        private int _lastLineNumber;

        public LineScopeMatcher(SearchLineScope scope)
        {
            _mode = scope.Mode;
            _lineNumbers = scope.LineNumbers;
            if (scope.HasSortedLineNumbers)
                return;

            for (var i = 1; i < _lineNumbers.Count; i++)
            {
                if (_lineNumbers[i] >= _lineNumbers[i - 1])
                    continue;

                _fallbackSet = _lineNumbers
                    .Where(line => line > 0)
                    .ToHashSet();
                break;
            }
        }

        public bool IsEmptyIncludeScope => _mode == SearchLineScopeMode.IncludeOnly && _lineNumbers.Count == 0;

        public bool Includes(int lineNumber)
        {
            var contains = Contains(lineNumber);
            return _mode == SearchLineScopeMode.Exclude
                ? !contains
                : contains;
        }

        private bool Contains(int lineNumber)
        {
            if (lineNumber <= 0)
                return false;
            if (_fallbackSet != null)
                return _fallbackSet.Contains(lineNumber);

            // A range can start near the end of the list, and a scan retry can go backward.
            if (_lastLineNumber == 0 || lineNumber < _lastLineNumber)
                _position = FindFirstAtOrAfter(lineNumber);
            else
            {
                while (_position < _lineNumbers.Count && _lineNumbers[_position] < lineNumber)
                    _position++;
            }

            _lastLineNumber = lineNumber;
            return _position < _lineNumbers.Count && _lineNumbers[_position] == lineNumber;
        }

        private int FindFirstAtOrAfter(int lineNumber)
        {
            var low = 0;
            var high = _lineNumbers.Count;
            while (low < high)
            {
                var mid = low + (high - low) / 2;
                if (_lineNumbers[mid] < lineNumber)
                    low = mid + 1;
                else
                    high = mid;
            }

            return low;
        }
    }
}
