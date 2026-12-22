namespace LogReader.App.ViewModels;

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LogReader.App.Services;
using LogReader.Core.Models;

internal sealed record FileSearchResultState(
    string FilePath,
    IReadOnlyList<SearchHit> Hits,
    string? Error,
    bool IsExpanded,
    FileScanGenerationEvidence GenerationEvidence,
    string? CorrelatedTabInstanceId,
    int CorrelatedSearchContentVersion,
    FileEncoding CorrelatedEncoding);

public partial class FileSearchResultViewModel : ObservableObject
{
    private readonly ILogWorkspaceContext _mainVm;
    private readonly Action? _stateChanged;
    private readonly List<SearchHitEntry> _orderedHits = new();
    private readonly Dictionary<SearchHitKey, SearchHitEntry> _hitEntriesByKey = new();
    private readonly Dictionary<SearchHitKey, SearchResultHitRowViewModel> _hitRowsByKey = new();
    private BulkObservableCollection<SearchHitViewModel>? _materializedHits;
    private bool _isInitializing;

    public string FilePath { get; }
    public string FileName => System.IO.Path.GetFileName(FilePath);
    public bool IsGenerationStale => GenerationEvidence.Correlation == FileGenerationCorrelation.Stale;
    public string GenerationStatusToolTip => IsGenerationStale
        ? "This result was captured before the file changed. Copy uses captured text and cannot recover shortened lines from a changed file. Navigation uses the previous line number and may open unrelated content."
        : string.Empty;
    public string HeaderAccessibleName => IsGenerationStale
        ? $"{FileName}, {HitCount} results, stale because the file changed"
        : $"{FileName}, {HitCount} results";
    public ObservableCollection<SearchHitViewModel> Hits => GetOrCreateMaterializedHits();
    internal SearchResultFileHeaderRowViewModel HeaderRow { get; }
    internal bool HasMaterializedHits => _materializedHits != null;
    internal FileScanGenerationEvidence GenerationEvidence { get; private set; }
    internal string? CorrelatedTabInstanceId { get; private set; }
    internal int CorrelatedSearchContentVersion { get; private set; }
    internal FileEncoding CorrelatedEncoding { get; private set; }

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private int _hitCount;

    [ObservableProperty]
    private string? _error;

    internal FileSearchResultViewModel(
        SearchResult result,
        ILogWorkspaceContext mainVm,
        Action? stateChanged = null,
        bool isExpanded = false)
    {
        _mainVm = mainVm;
        _stateChanged = stateChanged;
        _isExpanded = isExpanded;
        FilePath = result.FilePath;
        Error = result.Error;
        GenerationEvidence = result.GenerationEvidence;
        HeaderRow = new SearchResultFileHeaderRowViewModel(this);
        _isInitializing = true;
        AddHits(result.Hits);
        _isInitializing = false;
    }

    public bool AddHits(IEnumerable<SearchHit> hits)
    {
        var changedAny = false;
        var addedEntries = new List<SearchHitEntry>();
        var lastExistingHit = _orderedHits.Count > 0 ? _orderedHits[^1].Hit : null;

        foreach (var hit in hits)
        {
            var dedupeKey = BuildHitKey(hit);
            var clonedHit = CloneHit(hit);
            if (_hitEntriesByKey.TryGetValue(dedupeKey, out var existingEntry))
            {
                if (MergeMatches(existingEntry.Hit, clonedHit))
                {
                    _hitRowsByKey.Remove(dedupeKey);
                    changedAny = true;
                }

                continue;
            }

            var entry = new SearchHitEntry(dedupeKey, clonedHit);
            _hitEntriesByKey[dedupeKey] = entry;
            _orderedHits.Add(entry);
            addedEntries.Add(entry);
            changedAny = true;
        }

        if (!changedAny)
            return false;

        PublishHits(lastExistingHit, addedEntries);
        return true;
    }

    internal bool ReplaceByteHit(long offset, IEnumerable<SearchHit> replacements)
    {
        var key = new SearchHitKey(offset, 0, string.Empty);
        var removed = _hitEntriesByKey.Remove(key, out var current);
        if (removed)
        {
            _orderedHits.Remove(current!);
            _hitRowsByKey.Remove(key);
        }
        if (AddHits(replacements))
            return true;
        if (removed)
            PublishHits(null, Array.Empty<SearchHitEntry>());
        return removed;
    }

    public void SetError(string? error)
    {
        Error = string.IsNullOrWhiteSpace(error) ? null : error;
    }

    // The copy worker only reads line text and coordinates. Tail merges can update match spans.
    internal SearchHit[] CaptureHitsForCopy()
        => _orderedHits.Select(entry => entry.Hit).ToArray();

    internal SearchHit GetHitForCopy(SearchHitViewModel hit)
        => _hitEntriesByKey[BuildHitKey(hit.SourceBounds, hit.LineNumber, hit.LineText)].Hit;

    internal FileSearchResultState CaptureState()
    {
        return new FileSearchResultState(
            FilePath,
            _orderedHits.Select(entry => CloneHit(entry.Hit)).ToList(),
            Error,
            IsExpanded,
            GenerationEvidence,
            CorrelatedTabInstanceId,
            CorrelatedSearchContentVersion,
            CorrelatedEncoding);
    }

    internal void SetGenerationCorrelation(
        FileScanGenerationEvidence evidence,
        string? tabInstanceId,
        int searchContentVersion,
        FileEncoding encoding)
    {
        var wasStale = IsGenerationStale;
        GenerationEvidence = evidence;
        CorrelatedTabInstanceId = tabInstanceId;
        CorrelatedSearchContentVersion = searchContentVersion;
        CorrelatedEncoding = encoding;
        NotifyGenerationStatusChanged(wasStale);
    }

    internal void MarkGenerationStale()
    {
        if (GenerationEvidence.Correlation == FileGenerationCorrelation.Stale)
            return;

        var wasStale = IsGenerationStale;
        GenerationEvidence = GenerationEvidence with { Correlation = FileGenerationCorrelation.Stale };
        NotifyGenerationStatusChanged(wasStale);
    }

    [RelayCommand]
    private async Task NavigateToHit(SearchHitViewModel? hit)
    {
        if (hit == null)
            return;

        await _mainVm.RunViewActionAsync(
            () => hit.SourceBounds.HasValue ? _mainVm.NavigateToByteSearchHitAsync(FilePath, GetHitForCopy(hit),
                GenerationEvidence.Token, CorrelatedEncoding, CorrelatedSearchContentVersion) : _mainVm.NavigateToLineAsync(
                FilePath,
                hit.LineNumber,
                disableAutoScroll: true,
                suppressDuringDashboardLoad: true),
            "Search Result Navigation Failed");
    }

    private void PublishHits(SearchHit? lastExistingHit, IReadOnlyList<SearchHitEntry> addedEntries)
    {
        if (!CanAppendWithoutReordering(lastExistingHit, addedEntries))
        {
            _orderedHits.Sort(static (left, right) => CompareHits(left.Hit, right.Hit));
            PruneStaleHitRows();
        }

        if (_materializedHits != null)
            _materializedHits.ReplaceAll(_orderedHits.Select(entry => new SearchHitViewModel(CloneHit(entry.Hit))));

        HitCount = _orderedHits.Count;
        OnPropertyChanged(nameof(HeaderAccessibleName));
        if (!_isInitializing)
            _stateChanged?.Invoke();
    }

    private void NotifyGenerationStatusChanged(bool wasStale)
    {
        if (wasStale == IsGenerationStale)
            return;

        OnPropertyChanged(nameof(IsGenerationStale));
        OnPropertyChanged(nameof(GenerationStatusToolTip));
        OnPropertyChanged(nameof(HeaderAccessibleName));
    }

    internal SearchResultHitRowViewModel GetHitRow(int hitIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(hitIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(hitIndex, _orderedHits.Count);

        var hitEntry = _orderedHits[hitIndex];
        if (_hitRowsByKey.TryGetValue(hitEntry.Key, out var existingRow))
        {
            existingRow.UpdateHitIndex(hitIndex);
            return existingRow;
        }

        var row = new SearchResultHitRowViewModel(this, hitIndex, new SearchHitViewModel(CloneHit(hitEntry.Hit)));
        _hitRowsByKey[hitEntry.Key] = row;
        return row;
    }

    partial void OnIsExpandedChanged(bool value)
    {
        _stateChanged?.Invoke();
    }

    private BulkObservableCollection<SearchHitViewModel> GetOrCreateMaterializedHits()
    {
        if (_materializedHits != null)
            return _materializedHits;

        _materializedHits = new BulkObservableCollection<SearchHitViewModel>();
        _materializedHits.ReplaceAll(_orderedHits.Select(entry => new SearchHitViewModel(CloneHit(entry.Hit))));
        return _materializedHits;
    }

    private void PruneStaleHitRows()
    {
        var activeKeys = _orderedHits
            .Select(entry => entry.Key)
            .ToHashSet();
        foreach (var staleKey in _hitRowsByKey.Keys.Where(key => !activeKeys.Contains(key)).ToList())
            _hitRowsByKey.Remove(staleKey);
    }

    private static SearchHitKey BuildHitKey(SearchHit hit)
        => BuildHitKey(hit.SourceBounds, hit.LineNumber, hit.LineText);

    private static SearchHitKey BuildHitKey(ByteLineBounds? bounds, long lineNumber, string? text)
        => bounds is { } row ? new(row.Start, 0, string.Empty) : new(null, lineNumber, text ?? string.Empty);

    private static int CompareHits(SearchHit left, SearchHit right)
    {
        if (left.SourceBounds is { } first && right.SourceBounds is { } second)
            return first.Start.CompareTo(second.Start);
        var lineComparison = left.LineNumber.CompareTo(right.LineNumber);
        if (lineComparison != 0)
            return lineComparison;

        return string.Compare(left.LineText, right.LineText, StringComparison.Ordinal);
    }

    private static bool CanAppendWithoutReordering(SearchHit? lastExistingHit, IReadOnlyList<SearchHitEntry> addedEntries)
    {
        if (addedEntries.Count == 0)
            return true;

        if (lastExistingHit != null && CompareHits(lastExistingHit, addedEntries[0].Hit) > 0)
            return false;

        for (var i = 1; i < addedEntries.Count; i++)
        {
            if (CompareHits(addedEntries[i - 1].Hit, addedEntries[i].Hit) > 0)
                return false;
        }

        return true;
    }

    private static SearchHit CloneHit(SearchHit hit)
    {
        return new SearchHit
        {
            LineNumber = hit.LineNumber,
            LineText = hit.LineText,
            LineTextTruncated = hit.LineTextTruncated,
            FullLineLength = hit.FullLineLength,
            FullLineHashCode = hit.FullLineHashCode,
            SourceBounds = hit.SourceBounds,
            MatchStart = hit.MatchStart,
            MatchLength = hit.MatchLength,
            OriginalMatchStart = hit.OriginalMatchStart,
            OriginalMatchLength = hit.OriginalMatchLength,
            Matches = CloneMatches(hit)
        };
    }

    private static List<SearchMatchSpan> CloneMatches(SearchHit hit)
        => hit.Matches.Count > 0
            ? hit.Matches.Select(CloneMatch).ToList()
            : new List<SearchMatchSpan>
            {
                new()
                {
                    MatchStart = hit.MatchStart,
                    MatchLength = hit.MatchLength,
                    OriginalMatchStart = hit.OriginalMatchStart,
                    OriginalMatchLength = hit.OriginalMatchLength
                }
            };

    private static SearchMatchSpan CloneMatch(SearchMatchSpan match)
        => new()
        {
            MatchStart = match.MatchStart,
            MatchLength = match.MatchLength,
            OriginalMatchStart = match.OriginalMatchStart,
            OriginalMatchLength = match.OriginalMatchLength
        };

    private static bool MergeMatches(SearchHit target, SearchHit source)
    {
        var seen = target.Matches
            .Select(BuildMatchKey)
            .ToHashSet(StringComparer.Ordinal);
        var changed = false;
        foreach (var match in CloneMatches(source))
        {
            if (!seen.Add(BuildMatchKey(match)))
                continue;

            target.Matches.Add(match);
            changed = true;
        }

        if (!changed)
            return false;

        target.Matches.Sort(static (left, right) =>
        {
            var startComparison = left.MatchStart.CompareTo(right.MatchStart);
            if (startComparison != 0)
                return startComparison;

            var originalStartComparison = (left.OriginalMatchStart ?? left.MatchStart)
                .CompareTo(right.OriginalMatchStart ?? right.MatchStart);
            if (originalStartComparison != 0)
                return originalStartComparison;

            return left.MatchLength.CompareTo(right.MatchLength);
        });
        var firstMatch = target.Matches[0];
        target.MatchStart = firstMatch.MatchStart;
        target.MatchLength = firstMatch.MatchLength;
        target.OriginalMatchStart = firstMatch.OriginalMatchStart;
        target.OriginalMatchLength = firstMatch.OriginalMatchLength;
        return true;
    }

    private static string BuildMatchKey(SearchMatchSpan match)
        => $"{match.MatchStart}:{match.MatchLength}:{match.OriginalMatchStart}:{match.OriginalMatchLength}";

    private readonly record struct SearchHitKey(long? Offset, long LineNumber, string LineText);

    private sealed record SearchHitEntry(SearchHitKey Key, SearchHit Hit);
}
