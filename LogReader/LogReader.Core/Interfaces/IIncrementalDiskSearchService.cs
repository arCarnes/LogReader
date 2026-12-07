namespace LogReader.Core.Interfaces;

using LogReader.Core.Models;

/// <summary>Reports settled file scans as they finish and returns results in request order.</summary>
internal interface IIncrementalDiskSearchService
{
    // A completion callback can run concurrently with other file completions.
    Task<IReadOnlyList<SearchResult>> SearchFilesIncrementallyAsync(
        SearchRequest request,
        IDictionary<string, FileEncoding> fileEncodings,
        Action<SearchResult> fileCompleted,
        CancellationToken ct);
}
