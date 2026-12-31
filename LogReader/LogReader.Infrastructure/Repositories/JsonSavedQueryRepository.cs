namespace LogReader.Infrastructure.Repositories;

using System.Text.Json;
using LogReader.Core;

internal sealed record SavedQuery(string Text, string? Name = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => string.IsNullOrWhiteSpace(Name) ? Text : Name;
}

internal sealed class JsonSavedQueryRepository
{
    private const int CurrentSchemaVersion = 1;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string? _path;

    public JsonSavedQueryRepository() { }

    internal JsonSavedQueryRepository(string path) => _path = path;

    public async Task<SavedQuery[]> LoadAsync()
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await using var stream = File.OpenRead(_path ?? AppPaths.SavedQueriesPath);
            var library = await JsonSerializer.DeserializeAsync<Library>(stream, JsonStore.GetOptions())
                .ConfigureAwait(false);
            if (library?.SchemaVersion != CurrentSchemaVersion || library.Data is null)
                throw new InvalidDataException("Unsupported saved query library format.");

            Validate(library.Data);
            return library.Data;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The saved query library contains invalid JSON.", ex);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task SaveAsync(SavedQuery[] entries)
    {
        Validate(entries);
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var path = _path ?? AppPaths.SavedQueriesPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await JsonStore.SaveToFileAsync(path, new Library(CurrentSchemaVersion, entries))
                .ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static void Validate(SavedQuery[] entries)
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry?.Text) || !texts.Add(entry.Text))
                throw new InvalidDataException("Saved queries must have unique, non-empty text.");
        }
    }

    private sealed record Library(int SchemaVersion, SavedQuery[] Data);
}
