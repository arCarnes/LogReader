namespace LogReader.Core.Tests;

using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

public sealed class ByteSequentialScanTests
{
    [Fact]
    public async Task CappedScanSeparatesFetchedBytesFromTheLastEvaluatedBoundary()
    {
        var directory = Directory.CreateTempSubdirectory("WeezTail-byte-scan-");
        try
        {
            var path = Path.Combine(directory.FullName, "log.txt");
            await File.WriteAllTextAsync(path, "first\r\n\r\nthird\nlast");
            await using var file = await ByteLogFile.OpenAsync(path, FileEncoding.Utf8, 1, default);
            var observed = new List<(ByteLineBounds Bounds, long? Number)>();
            var partial = await ByteSequentialScan.ReadBoundsAsync(file, 0, null, 2,
                (bounds, number) => observed.Add((bounds, number)), maximumCheckpointBytes: 64, default);

            Assert.Equal(new ByteScanProgress(19, 9, 9, 2, false), partial.Progress);
            var checkpoints = Assert.IsType<SparseLineCheckpoints>(partial.Checkpoints);
            Assert.Null(checkpoints.TotalRows);
            Assert.Equal(new LineCheckpoint(1, 0), checkpoints.FindAtOrBeforeLine(2));
            Assert.Null(checkpoints.FindAtOrBeforeLine(3));
            Assert.Equal(new[] { (new ByteLineBounds(0, 5, 7), (long?)1), (new ByteLineBounds(7, 7, 9), (long?)2) }, observed);

            observed.Clear();
            var resumed = await ByteSequentialScan.ReadBoundsAsync(file, 9, null, maximumRows: 10,
                (bounds, number) => observed.Add((bounds, number)), maximumCheckpointBytes: null, default);
            Assert.Equal(new ByteScanProgress(10, 10, 19, 2, true), resumed.Progress);
            Assert.Null(resumed.Checkpoints);
            Assert.All(observed, row => Assert.Null(row.Number));

            var complete = await ByteSequentialScan.ReadBoundsAsync(file, 0, 1, maximumRows: 10, static (_, _) => { },
                maximumCheckpointBytes: 64, default);
            Assert.Equal(4, complete.Checkpoints?.TotalRows);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void CheckpointsUseRowAndByteSpacingAndThinWithinTheirBudget()
    {
        const long lastOffset = 60L * 1024 * 1024;
        var map = new SparseLineCheckpoints(new(default, 1, FileEncoding.Utf8, 0, lastOffset, lastOffset), maximumBytes: 64);
        var first = new ByteLineBounds(0, 0, 1);
        Assert.Throws<InvalidOperationException>(() => map.Record(new(1, 2, 3)));
        Assert.Throws<InvalidOperationException>(map.Complete);
        map.Record(first);
        for (var offset = 1L; offset < 8193; offset++)
            map.Record(new(offset, offset, offset + 1));
        Assert.Equal(new LineCheckpoint(4097, 4096), map.FindAtOrBeforeLine(4098));

        while (map.EvaluatedThrough < lastOffset)
        {
            var start = map.EvaluatedThrough;
            var end = Math.Min(lastOffset, start + 128 * 1024);
            map.Record(new(start, end - 1, end));
        }
        map.Complete();

        Assert.Equal(64, map.RetainedBytes);
        Assert.InRange(map.Count, 2, 4);
        Assert.Equal(new LineCheckpoint(1, 0), map.FindAtOrBeforeLine(1));
        var nearest = Assert.IsType<LineCheckpoint>(map.FindAtOrBeforeLine(map.EvaluatedRows));
        Assert.True(nearest.Offset >= 1024 * 1024);
        Assert.Equal(map.EvaluatedRows, map.TotalRows);
    }
}
