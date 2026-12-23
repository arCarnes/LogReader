namespace LogReader.Infrastructure.Services;

using LogReader.Core.Models;

// Byte evaluation uses the session's captured source. The caller owns its lifetime and passes the operation token.
internal interface IByteSearchService
{
    Task<FilterResult> AdvanceByteFilterAsync(IByteLogSource file, string filePath, SearchRequest request,
        ByteFilterMap previous, CancellationToken ct);

    Task<SearchResult> SearchByteRangeAsync(IByteLogSource file, string filePath, SearchRequest request,
        long start, long? firstOrdinal, int maximumRows, CancellationToken ct);
}
