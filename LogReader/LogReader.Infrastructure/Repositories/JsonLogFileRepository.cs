namespace LogReader.Infrastructure.Repositories;

using System.Text.Json;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;

public class JsonLogFileRepository : ILogFileRepository
{
    private const string FileName = "logfiles.json";
    private const int CurrentSchemaVersion = 1;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public async Task<List<LogFileEntry>> GetAllAsync()
    {
        await _lock.WaitAsync();
        try
        {
            var (entries, shouldRewrite) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            if (shouldRewrite)
                await SaveEntriesCoreAsync(entries).ConfigureAwait(false);

            return entries;
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyDictionary<string, LogFileEntry>> GetByIdsAsync(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);

        var requestedIds = ids
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (requestedIds.Count == 0)
            return new Dictionary<string, LogFileEntry>(StringComparer.Ordinal);

        await _lock.WaitAsync();
        try
        {
            var (entries, shouldRewrite) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            if (shouldRewrite)
                await SaveEntriesCoreAsync(entries).ConfigureAwait(false);

            var requestedIdSet = requestedIds.ToHashSet(StringComparer.Ordinal);
            return entries
                .Where(entry => requestedIdSet.Contains(entry.Id))
                .ToDictionary(entry => entry.Id, StringComparer.Ordinal);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyDictionary<string, LogFileEntry>> GetByPathsAsync(IEnumerable<string> filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);

        var requestedPaths = NormalizeRequestedPaths(filePaths);
        if (requestedPaths.Count == 0)
            return new Dictionary<string, LogFileEntry>(StringComparer.OrdinalIgnoreCase);

        await _lock.WaitAsync();
        try
        {
            var (entries, shouldRewrite) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            if (shouldRewrite)
                await SaveEntriesCoreAsync(entries).ConfigureAwait(false);

            var requestedPathSet = requestedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return entries
                .Where(entry => requestedPathSet.Contains(entry.FilePath))
                .ToDictionary(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyDictionary<string, LogFileEntry>> GetOrCreateByPathsAsync(IEnumerable<string> filePaths)
        => (await RegisterByPathsAsync(filePaths)).EntriesByPath;

    public async Task<LogFileRegistrationBatch> RegisterByPathsAsync(IEnumerable<string> filePaths)
    {
        ArgumentNullException.ThrowIfNull(filePaths);

        var requestedPaths = NormalizeRequestedPaths(filePaths);
        if (requestedPaths.Count == 0)
        {
            return new LogFileRegistrationBatch(
                new Dictionary<string, LogFileEntry>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<LogFileEntry>());
        }

        await _lock.WaitAsync();
        try
        {
            var (all, shouldRewrite) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            var entriesByPath = all.ToDictionary(entry => entry.FilePath, StringComparer.OrdinalIgnoreCase);
            var result = new Dictionary<string, LogFileEntry>(StringComparer.OrdinalIgnoreCase);
            var createdEntries = new List<LogFileEntry>();

            foreach (var path in requestedPaths)
            {
                if (!entriesByPath.TryGetValue(path, out var entry))
                {
                    entry = new LogFileEntry
                    {
                        FilePath = path
                    };
                    all.Add(entry);
                    entriesByPath[path] = entry;
                    createdEntries.Add(entry);
                }

                result[path] = entry;
            }

            if (createdEntries.Count > 0)
            {
                ValidateEntries(all);
                await SaveEntriesCoreAsync(all).ConfigureAwait(false);
            }
            else if (shouldRewrite)
            {
                await SaveEntriesCoreAsync(all).ConfigureAwait(false);
            }

            return new LogFileRegistrationBatch(result, createdEntries);
        }
        finally { _lock.Release(); }
    }

    public async Task<LogFileEntry> GetOrCreateByPathAsync(string filePath, DateTime? lastOpenedAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        await _lock.WaitAsync();
        try
        {
            var (all, shouldRewrite) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            if (shouldRewrite)
                await SaveEntriesCoreAsync(all).ConfigureAwait(false);

            var existing = all.FirstOrDefault(entry =>
                string.Equals(entry.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (lastOpenedAtUtc.HasValue && existing.LastOpenedAt != lastOpenedAtUtc.Value)
                {
                    existing.LastOpenedAt = lastOpenedAtUtc.Value;
                    ValidateEntries(all);
                    await SaveEntriesCoreAsync(all).ConfigureAwait(false);
                }

                return existing;
            }

            var entry = new LogFileEntry
            {
                FilePath = filePath
            };
            if (lastOpenedAtUtc.HasValue)
                entry.LastOpenedAt = lastOpenedAtUtc.Value;

            all.Add(entry);
            ValidateEntries(all);
            await SaveEntriesCoreAsync(all).ConfigureAwait(false);
            return entry;
        }
        finally { _lock.Release(); }
    }

    public async Task RecordOpenedFilesAsync(IReadOnlyCollection<string> fileIds, DateTime openedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        if (fileIds.Count == 0)
            return;

        var openedIds = fileIds.ToHashSet(StringComparer.Ordinal);
        await _lock.WaitAsync();
        try
        {
            var (entries, changed) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            foreach (var entry in entries)
            {
                if (!openedIds.Contains(entry.Id) || entry.LastOpenedAt >= openedAtUtc)
                    continue;
                entry.LastOpenedAt = openedAtUtc;
                changed = true;
            }
            if (changed)
                await SaveEntriesCoreAsync(entries).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    public async Task AddAsync(LogFileEntry entry)
    {
        await _lock.WaitAsync();
        try
        {
            var (all, shouldRewrite) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            if (shouldRewrite)
                await SaveEntriesCoreAsync(all).ConfigureAwait(false);

            all.Add(entry);
            ValidateEntries(all);
            await SaveEntriesCoreAsync(all).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    public async Task UpdateAsync(LogFileEntry entry)
    {
        await _lock.WaitAsync();
        try
        {
            var (all, shouldRewrite) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            if (shouldRewrite)
                await SaveEntriesCoreAsync(all).ConfigureAwait(false);

            var idx = all.FindIndex(f => f.Id == entry.Id);
            if (idx >= 0) all[idx] = entry;
            ValidateEntries(all);
            await SaveEntriesCoreAsync(all).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    public async Task UpdateDisplayNamesAsync(IReadOnlyDictionary<string, string?> displayNamesById)
    {
        ArgumentNullException.ThrowIfNull(displayNamesById);
        var normalizedNames = displayNamesById.ToDictionary(
            entry => entry.Key, entry => LogFileDisplayName.Normalize(entry.Value), StringComparer.Ordinal);
        if (normalizedNames.Count == 0)
            return;

        await _lock.WaitAsync();
        try
        {
            var (all, shouldRewrite) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            var entriesById = all.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
            foreach (var id in normalizedNames.Keys)
            {
                if (!entriesById.ContainsKey(id))
                    throw new KeyNotFoundException($"The log file catalog no longer contains file ID '{id}'.");
            }

            var changed = shouldRewrite;
            foreach (var (id, name) in normalizedNames)
            {
                changed |= !string.Equals(entriesById[id].DisplayName, name, StringComparison.Ordinal);
                entriesById[id].DisplayName = name;
            }
            if (changed)
                await SaveEntriesCoreAsync(all).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyDictionary<string, DailyFilename?>> UpdateDailyFilenamesAsync(
        IReadOnlyDictionary<string, DailyFilename?> definitions)
    {
        await _lock.WaitAsync();
        try
        {
            var (all, shouldRewrite) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            var entries = all.ToDictionary(entry => entry.Id, StringComparer.Ordinal);
            var previous = definitions.Keys.ToDictionary(id => id, id => entries[id].DailyFilename, StringComparer.Ordinal);
            foreach (var (id, definition) in definitions)
                entries[id].DailyFilename = definition;

            if (shouldRewrite || definitions.Any(pair => previous[pair.Key] != pair.Value))
            {
                ValidateEntries(all);
                await SaveEntriesCoreAsync(all).ConfigureAwait(false);
            }
            return previous;
        }
        finally { _lock.Release(); }
    }

    public async Task DeleteAsync(string id)
        => await DeleteByIdsAsync(new[] { id });

    public async Task DeleteByIdsAsync(IEnumerable<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);

        var idSet = ids
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        if (idSet.Count == 0)
            return;

        await _lock.WaitAsync();
        try
        {
            var (all, shouldRewrite) = await LoadEntriesCoreAsync().ConfigureAwait(false);
            if (shouldRewrite)
                await SaveEntriesCoreAsync(all).ConfigureAwait(false);

            all.RemoveAll(entry => idSet.Contains(entry.Id));
            ValidateEntries(all);
            await SaveEntriesCoreAsync(all).ConfigureAwait(false);
        }
        finally { _lock.Release(); }
    }

    private static async Task<(List<LogFileEntry> Entries, bool ShouldRewrite)> LoadEntriesCoreAsync()
    {
        try
        {
            using var document = await JsonStore.LoadDocumentAsync(FileName).ConfigureAwait(false);
            if (document == null)
                return (new List<LogFileEntry>(), false);

            var (entries, shouldRewrite) = DeserializeEntries(document.RootElement);
            ValidateEntries(entries);
            return (entries, shouldRewrite);
        }
        catch (PersistedStateRecoveryException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw CreateRecoveryException(
                "The saved log file metadata is not valid JSON.",
                ex);
        }
        catch (InvalidDataException ex)
        {
            throw CreateRecoveryException(ex.Message, ex);
        }
    }

    private static (List<LogFileEntry> Entries, bool ShouldRewrite) DeserializeEntries(JsonElement root)
        => JsonRepositoryEnvelope.Deserialize<List<LogFileEntry>>(
            root,
            CurrentSchemaVersion,
            "log file");

    internal virtual Task SaveEntriesCoreAsync(List<LogFileEntry> entries)
        => JsonStore.SaveAsync(
            FileName,
            new VersionedRepositoryEnvelope<List<LogFileEntry>>
            {
                SchemaVersion = CurrentSchemaVersion,
                Data = entries
            });

    private static List<string> NormalizeRequestedPaths(IEnumerable<string> filePaths)
        => filePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static void ValidateEntries(IReadOnlyList<LogFileEntry> entries)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            try
            {
                entry.DisplayName = LogFileDisplayName.Normalize(entry.DisplayName);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException("A saved file display name is invalid.", ex);
            }
            if (string.IsNullOrWhiteSpace(entry.Id))
                throw new InvalidDataException("A saved log file entry is missing its ID.");

            if (!seenIds.Add(entry.Id))
                throw new InvalidDataException($"Duplicate saved log file entry ID '{entry.Id}'.");

            if (string.IsNullOrWhiteSpace(entry.FilePath))
                throw new InvalidDataException($"Saved log file entry '{entry.Id}' is missing its file path.");

            if (entry.DailyFilename is { } daily && !DailyFilenameResolver.IsValid(entry.FilePath, daily))
                throw new InvalidDataException("A saved daily filename definition is invalid.");

            if (!seenPaths.Add(entry.FilePath))
                throw new InvalidDataException($"Duplicate saved log file path '{entry.FilePath}'.");
        }
    }

    private static PersistedStateRecoveryException CreateRecoveryException(string reason, Exception innerException)
        => new(
            "log file metadata",
            JsonStore.GetFilePath(FileName),
            reason,
            innerException);
}
