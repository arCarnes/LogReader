namespace LogReader.Core.Tests;

using LogReader.Core.Models;

public sealed class ByteFilterMemoryBudgetTests
{
    [Fact]
    public void AppendedMapSharesCommittedBlocksWhileIndependentMapsCompeteForTheSameBudget()
    {
        const int firstExtent = ByteFilterMap.Builder.MaximumBlockRows + 1;
        var budget = new ByteFilterMemoryBudget(460);
        var originalSnapshot = new ByteLogSnapshot(FileGenerationToken.Create(1, 2), 1, FileEncoding.Utf8, 0, firstExtent, firstExtent);
        var initial = new ByteFilterMap.Builder(originalSnapshot, 1024, memoryBudget: budget);
        for (var offset = 0L; offset < firstExtent; offset++)
            initial.Add(new(offset, offset, offset + 1), visible: true);
        var original = initial.Build();

        var advancedSnapshot = originalSnapshot with { Revision = 2, RawLength = firstExtent + 1, DecodableEnd = firstExtent + 1 };
        var advanced = new ByteFilterMap.Builder(advancedSnapshot, 1024, original, budget);
        advanced.Add(new(firstExtent - 1, firstExtent - 1, firstExtent), visible: false);
        advanced.Add(new(firstExtent, firstExtent, firstExtent + 1), visible: true);
        var updated = advanced.Build();
        Assert.Same(original.Blocks[0], updated.Blocks[0]);
        Assert.False(updated.Includes(firstExtent));
        Assert.True(updated.Includes(firstExtent + 1));

        var independent = new ByteFilterMap.Builder(originalSnapshot with { RawLength = 1, DecodableEnd = 1 }, 1024, memoryBudget: budget);
        independent.Add(new(0, 0, 1), visible: true);
        Assert.Throws<IOException>(() => independent.Build());
        GC.KeepAlive(original);
        GC.KeepAlive(updated);
    }
}
