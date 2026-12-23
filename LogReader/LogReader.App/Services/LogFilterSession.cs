namespace LogReader.App.Services;

using System.Collections.Immutable;
using LogReader.Core;
using LogReader.Core.Models;

internal sealed partial class LogFilterSession
{
    internal const string TailRegexTimeoutStatusText =
        "Filter paused: regex timed out while evaluating appended lines. Reapply or edit the filter to resume.";

    private readonly object _stateSync = new();
    private List<int>? _snapshotFilteredLineNumbers;
    private ByteFilterMap? _byteMap;
    private bool _byteFilterHasParseableTimestamp;
    // Share one immutable copy across readers until the next membership change under _stateSync.
    private IReadOnlyList<int>? _publishedLineNumbers;

    private IReadOnlyList<int> PublishLineNumbersLocked()
        => _publishedLineNumbers ??= _snapshotFilteredLineNumbers!.ToImmutableArray();

    private string? _activeFilterStatusText;
    private SearchRequest? _activeFilterRequest;
    private ActiveTailFilterState? _activeTailFilterState;
    private bool _isTailEvaluationPaused;
    private FilterLineSetMode _lineSetMode;
    private int _totalLinesAtSnapshot;
    private FileScanGenerationEvidence _generationEvidence = FileScanGenerationEvidence.Unknown;
    private string? _correlatedTabInstanceId;
    private int _correlatedSearchContentVersion;
    private FileEncoding _evaluatedEncoding = FileEncoding.Auto;

    public bool IsActive
    {
        get
        {
            lock (_stateSync)
                return _byteMap != null || _snapshotFilteredLineNumbers != null;
        }
    }

    public int FilteredLineCount
    {
        get
        {
            lock (_stateSync)
            {
                if (_byteMap is not { } bytes)
                    return _snapshotFilteredLineNumbers?.Count ?? 0;
                var matches = _lineSetMode == FilterLineSetMode.ExcludeMatching ? bytes.PhysicalRows - bytes.VisibleRows : bytes.VisibleRows;
                return (int)Math.Min(int.MaxValue, matches);
            }
        }
    }

    public int DisplayLineCount
    {
        get
        {
            lock (_stateSync)
            {
                return _byteMap is { } bytes ? (int)Math.Min(int.MaxValue, bytes.VisibleRows) : _snapshotFilteredLineNumbers == null
                    ? 0
                    : GetDisplayLineCount(_snapshotFilteredLineNumbers, _lineSetMode, _totalLinesAtSnapshot);
            }
        }
    }

    internal ByteFilterMap? ByteMap
    {
        get { lock (_stateSync) return _byteMap; }
    }

    internal bool ReplaceByteMap(ByteFilterMap expected, ByteFilterMap next, bool hasParseableTimestamp)
    {
        lock (_stateSync)
        {
            if (!ReferenceEquals(_byteMap, expected))
                return false;
            _byteMap = next;
            _byteFilterHasParseableTimestamp |= hasParseableTimestamp;
            _activeFilterStatusText = $"Filter active: {next.VisibleRows:N0} matching lines.";
            return true;
        }
    }

    internal bool PauseByteMap(ByteFilterMap expected, string status)
    {
        lock (_stateSync)
        {
            if (!ReferenceEquals(_byteMap, expected))
                return false;
            _isTailEvaluationPaused = true;
            _activeFilterStatusText = status;
            return true;
        }
    }

    public FilterLineSetMode LineSetMode
    {
        get
        {
            lock (_stateSync)
                return _lineSetMode;
        }
    }

    public string? ActiveFilterStatusText
    {
        get
        {
            lock (_stateSync)
                return _activeFilterStatusText;
        }
    }

    public IReadOnlyList<int>? SnapshotFilteredLineNumbers
    {
        get
        {
            lock (_stateSync)
                return _snapshotFilteredLineNumbers == null ? null : PublishLineNumbersLocked();
        }
    }

    internal sealed class FilterSnapshot
    {
        internal bool HasSortedLineNumbers { get; init; }
        internal ByteFilterMap? ByteMap { get; init; }

        public IReadOnlyList<int> MatchingLineNumbers { get; init; } = Array.Empty<int>();

        public FilterLineSetMode LineSetMode { get; init; }

        public int? TotalLinesAtSnapshot { get; init; }

        public string? StatusText { get; init; }

        public SearchRequest? FilterRequest { get; init; }

        public bool HasSeenParseableTimestamp { get; init; }

        public int? LastEvaluatedLine { get; init; }

        public bool IsTailEvaluationPaused { get; init; }

        public FileScanGenerationEvidence GenerationEvidence { get; init; } = FileScanGenerationEvidence.Unknown;

        public string? CorrelatedTabInstanceId { get; init; }

        public int CorrelatedSearchContentVersion { get; init; }

        public FileEncoding EvaluatedEncoding { get; init; } = FileEncoding.Auto;
    }

    public void ApplyFilter(
        IReadOnlyList<int> matchingLineNumbers,
        string statusText,
        SearchRequest? filterRequest,
        bool hasParseableTimestamps,
        int totalLines,
        FilterLineSetMode lineSetMode = FilterLineSetMode.IncludeMatching,
        FileScanGenerationEvidence generationEvidence = default,
        int? evaluatedThroughLine = null,
        string? correlatedTabInstanceId = null,
        int correlatedSearchContentVersion = 0,
        FileEncoding evaluatedEncoding = FileEncoding.Auto)
    {
        lock (_stateSync)
        {
            _publishedLineNumbers = null;
            _byteMap = null;
            _snapshotFilteredLineNumbers = NormalizeAppliedLineNumbers(matchingLineNumbers);
            _lineSetMode = lineSetMode;
            _totalLinesAtSnapshot = Math.Max(0, totalLines);
            _activeFilterStatusText = statusText;
            _activeFilterRequest = CloneSearchRequest(filterRequest);
            _activeTailFilterState = CreateTailFilterState(
                filterRequest,
                hasParseableTimestamps,
                evaluatedThroughLine ?? totalLines);
            _isTailEvaluationPaused = false;
            _generationEvidence = generationEvidence;
            _correlatedTabInstanceId = correlatedTabInstanceId;
            _correlatedSearchContentVersion = correlatedSearchContentVersion;
            _evaluatedEncoding = evaluatedEncoding;
        }
    }

    internal FilterSnapshot? CaptureSnapshot()
    {
        lock (_stateSync)
        {
            if (_byteMap == null && _snapshotFilteredLineNumbers == null)
                return null;

            return new FilterSnapshot
            {
                MatchingLineNumbers = _byteMap == null ? PublishLineNumbersLocked() : Array.Empty<int>(),
                ByteMap = _byteMap,
                HasSortedLineNumbers = true,
                LineSetMode = _lineSetMode,
                TotalLinesAtSnapshot = _totalLinesAtSnapshot,
                StatusText = _activeFilterStatusText,
                FilterRequest = CloneSearchRequest(_activeFilterRequest),
                HasSeenParseableTimestamp = _byteMap != null ? _byteFilterHasParseableTimestamp :
                    _activeTailFilterState?.HasSeenParseableTimestamp ?? false,
                LastEvaluatedLine = _activeTailFilterState?.LastEvaluatedLine,
                IsTailEvaluationPaused = _isTailEvaluationPaused,
                GenerationEvidence = _generationEvidence,
                CorrelatedTabInstanceId = _correlatedTabInstanceId,
                CorrelatedSearchContentVersion = _correlatedSearchContentVersion,
                EvaluatedEncoding = _evaluatedEncoding
            };
        }
    }

    internal static FilterSnapshot CloneSnapshot(FilterSnapshot snapshot, ByteFilterMap? advancedMap = null, bool hasParseableTimestamps = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var map = advancedMap ?? snapshot.ByteMap;
        return new FilterSnapshot
        {
            HasSortedLineNumbers = snapshot.HasSortedLineNumbers,
            ByteMap = map,
            MatchingLineNumbers = map != null ? Array.Empty<int>() : snapshot.MatchingLineNumbers is ImmutableArray<int>
                ? snapshot.MatchingLineNumbers : snapshot.MatchingLineNumbers.ToImmutableArray(),
            LineSetMode = snapshot.LineSetMode,
            TotalLinesAtSnapshot = snapshot.TotalLinesAtSnapshot,
            StatusText = advancedMap == null ? snapshot.StatusText : $"Filter active: {advancedMap.VisibleRows:N0} matching lines.",
            FilterRequest = CloneSearchRequest(snapshot.FilterRequest),
            HasSeenParseableTimestamp = snapshot.HasSeenParseableTimestamp || hasParseableTimestamps,
            LastEvaluatedLine = snapshot.LastEvaluatedLine,
            IsTailEvaluationPaused = snapshot.IsTailEvaluationPaused,
            GenerationEvidence = snapshot.GenerationEvidence,
            CorrelatedTabInstanceId = snapshot.CorrelatedTabInstanceId,
            CorrelatedSearchContentVersion = snapshot.CorrelatedSearchContentVersion,
            EvaluatedEncoding = snapshot.EvaluatedEncoding
        };
    }

    internal void RestoreSnapshot(FilterSnapshot snapshot, int totalLines)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        lock (_stateSync)
        {
            _publishedLineNumbers = null;
            _byteMap = snapshot.ByteMap;
            _byteFilterHasParseableTimestamp = snapshot.ByteMap != null && snapshot.HasSeenParseableTimestamp;
            _snapshotFilteredLineNumbers = _byteMap != null ? null : snapshot.MatchingLineNumbers
                .Where(line => line > 0 && line <= totalLines)
                .Distinct()
                .OrderBy(line => line)
                .ToList();
            _lineSetMode = snapshot.LineSetMode;
            var snapshotTotalLines = snapshot.TotalLinesAtSnapshot ??
                                     snapshot.LastEvaluatedLine ??
                                     totalLines;
            _totalLinesAtSnapshot = Math.Min(
                Math.Max(0, snapshotTotalLines),
                Math.Max(0, totalLines));

            var canReuseStatusText = !string.IsNullOrWhiteSpace(snapshot.StatusText) && (_byteMap != null ||
                snapshot.LineSetMode == FilterLineSetMode.IncludeMatching && _snapshotFilteredLineNumbers!.Count == snapshot.MatchingLineNumbers.Count);
            _isTailEvaluationPaused = snapshot.IsTailEvaluationPaused;
            _generationEvidence = snapshot.GenerationEvidence;
            _correlatedTabInstanceId = snapshot.CorrelatedTabInstanceId;
            _correlatedSearchContentVersion = snapshot.CorrelatedSearchContentVersion;
            _evaluatedEncoding = snapshot.EvaluatedEncoding;
            _activeFilterStatusText = _isTailEvaluationPaused && _byteMap == null
                ? TailRegexTimeoutStatusText
                : canReuseStatusText
                    ? snapshot.StatusText
                    : BuildStatusText(isTailing: false);
            _activeFilterRequest = CloneSearchRequest(snapshot.FilterRequest);

            _activeTailFilterState = snapshot.ByteMap != null ? null : CreateTailFilterState(
                snapshot.FilterRequest,
                snapshot.HasSeenParseableTimestamp,
                snapshot.LastEvaluatedLine ??
                snapshot.TotalLinesAtSnapshot ??
                totalLines);
            if (_activeTailFilterState != null)
                _activeTailFilterState.HasSeenParseableTimestamp = snapshot.HasSeenParseableTimestamp;
        }
    }

    public void Clear()
    {
        lock (_stateSync)
        {
            _publishedLineNumbers = null;
            _byteMap = null;
            _snapshotFilteredLineNumbers = null;
            _lineSetMode = FilterLineSetMode.IncludeMatching;
            _totalLinesAtSnapshot = 0;
            _activeFilterStatusText = null;
            _activeFilterRequest = null;
            _activeTailFilterState = null;
            _isTailEvaluationPaused = false;
            _generationEvidence = FileScanGenerationEvidence.Unknown;
            _correlatedTabInstanceId = null;
            _correlatedSearchContentVersion = 0;
            _evaluatedEncoding = FileEncoding.Auto;
        }
    }

    public void ResetForRotation()
    {
        Clear();
    }

    private static SearchRequest? CloneSearchRequest(SearchRequest? request)
    {
        if (request == null)
            return null;

        return request.Clone();
    }

}
