namespace LogReader.Core.Tests;

using LogReader.Infrastructure.Repositories;

public sealed class JsonSavedQueryRepositoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private string LibraryPath => Path.Combine(_root, "personal", "saved-queries.json");

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Library_RoundTripsExactTextAcrossInstances()
    {
        var repository = new JsonSavedQueryRepository(LibraryPath);
        Assert.Empty(await repository.LoadAsync());
        SavedQuery[] entries = [new(@"  \b(é|東京)\s+  ", "Errors"), new("timeout")];
        await repository.SaveAsync(entries);

        Assert.True(File.Exists(LibraryPath));
        Assert.Equal(entries, await new JsonSavedQueryRepository(LibraryPath).LoadAsync());
    }

    [Fact]
    public async Task LastSuccessfulSave_ReplacesEarlierSnapshot()
    {
        var first = new JsonSavedQueryRepository(LibraryPath);
        var second = new JsonSavedQueryRepository(LibraryPath);
        var snapshot = await second.LoadAsync();
        await first.SaveAsync([new("first")]);
        await second.SaveAsync([.. snapshot, new("second")]);

        Assert.Equal(new SavedQuery("second"), Assert.Single(await first.LoadAsync()));
    }

    [Fact]
    public async Task FailedWrite_PreservesPriorLibrary()
    {
        var repository = new JsonSavedQueryRepository(LibraryPath);
        SavedQuery[] entries = [new("original")];
        await repository.SaveAsync(entries);
        using var lockedFile = File.Create(LibraryPath + ".tmp");

        await Assert.ThrowsAnyAsync<IOException>(() => repository.SaveAsync([new("replacement")]));
        Assert.Equal(entries, await repository.LoadAsync());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"schemaVersion":2,"data":[]}""")]
    [InlineData("""{"schemaVersion":1,"data":[{}]}""")]
    public async Task InvalidLibrary_IsReportedWithoutReplacingFile(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LibraryPath)!);
        await File.WriteAllTextAsync(LibraryPath, content);

        await Assert.ThrowsAsync<InvalidDataException>(() => new JsonSavedQueryRepository(LibraryPath).LoadAsync());
        Assert.Equal(content, await File.ReadAllTextAsync(LibraryPath));
    }
}
