namespace LogReader.Core.Tests;

using System.Diagnostics;
using System.Text;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;
using Xunit.Abstractions;

public sealed class ByteFilteredWindowReaderTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("dense")]
    [InlineData("disjoint")]
    [InlineData("sparse")]
    [InlineData("oversized")]
    public async Task FilteredCopyStreamsEachTouchedBlockOnce(string shape)
    {
        var rows = MakeRows();
        if (shape == "oversized")
            rows = [new string('x', 2 * ByteWindowReader.MaximumWindowBytes), rows[0]];
        var visible = rows.Where((_, index) => shape != "sparse" || index % 512 == 0).ToArray();
        var source = new CountingSource(rows);
        var map = MakeMap(source, rows, index => shape != "sparse" || index % 512 == 0);
        (long Start, long End)[] ranges = shape == "disjoint" ? [(16, 80), (2000, 2048), (4000, 4096)] :
            [(0, visible.Length)];
        var expected = string.Join(Environment.NewLine, ranges.SelectMany(range =>
            visible[(int)range.Start..(int)range.End]));

        var baseline = Stopwatch.StartNew();
        var oldRows = new List<string>();
        foreach (var (start, end) in ranges)
        {
            for (var rank = start; rank < end;)
            {
                var window = await ByteFilteredWindowReader.ReadAsync(source, map, rank, (int)Math.Min(64, end - rank), default);
                oldRows.AddRange(window.Rows.Select(row => row.Text));
                rank += window.Rows.Count;
                if (window.Fragment is { } fragment)
                {
                    var bounds = await ByteWindowReader.ResolveLineAsync(source, fragment.PreviousOffset, default);
                    oldRows.Add(await ByteLogContentReader.ReadExactLineAsync(source, bounds, int.MaxValue, default));
                    rank++;
                }
                Assert.True(window.Rows.Count > 0 || window.Fragment != null);
            }
        }
        baseline.Stop();
        Assert.Equal(expected, string.Join(Environment.NewLine, oldRows));
        var prior = source.ResetCounts();

        var candidate = Stopwatch.StartNew();
        var actual = await ByteFilteredWindowReader.ReadSelectionAsync(source, map, ranges, expected.Length, default);
        candidate.Stop();
        Assert.Equal(expected, actual);
        var current = source.ResetCounts();
        output.WriteLine($"{shape}, extent {source.Snapshot.RawLength}: {prior} / {baseline.Elapsed.TotalMilliseconds:F3} ms -> " +
            $"{current} / {candidate.Elapsed.TotalMilliseconds:F3} ms");
        Assert.Equal(1, current.Validations);
        if (shape is "dense" or "disjoint")
            Assert.Equal((16, 1_048_576L), (current.Reads, current.Bytes));
        if (shape == "sparse")
            Assert.Equal((16, 2_048L), (current.Reads, current.Bytes));
        if (shape != "sparse")
            Assert.True(current.Bytes < prior.Bytes);

        await Assert.ThrowsAsync<IOException>(() =>
            ByteFilteredWindowReader.ReadSelectionAsync(source, map, ranges, expected.Length - 1, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ByteFilteredWindowReader.ReadSelectionAsync(source, map, ranges, expected.Length, new CancellationToken(true)));
        source.FailValidation = true;
        await Assert.ThrowsAsync<IOException>(() =>
            ByteFilteredWindowReader.ReadSelectionAsync(source, map, ranges, expected.Length, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BidirectionalFilteredStepsReuseOnlyValidatedCoverage(bool sparse)
    {
        var rows = MakeRows();
        var source = new CountingSource(rows);
        var map = MakeMap(source, rows, Includes);
        var expected = rows.Where((_, index) => Includes(index)).ToArray();
        var cache = new ByteWindowPageCache();
        var ranks = Enumerable.Range(0, 12).Select(i => (long)(i % 2)).ToArray();

        foreach (var rank in ranks)
            await ByteFilteredWindowReader.ReadAsync(source, map, rank, 4, default);
        var prior = source.ResetCounts();

        ByteLogWindow? previous = null;
        var previousRank = 0L;
        foreach (var rank in ranks)
        {
            previous = await ByteFilteredWindowReader.ReadAsync(source, map, rank, 4, default, cache, previous, previousRank);
            Assert.Equal(expected.Skip((int)rank).Take(4), previous.Rows.Select(row => row.Text));
            previousRank = rank;
        }

        var current = source.ResetCounts();
        output.WriteLine($"{(sparse ? "sparse" : "dense inverse")} 12 steps, extent {source.Snapshot.RawLength}: {prior} -> {current}");
        Assert.Equal(sparse ? (30, 3840L) : (1, 65536L), (current.Reads, current.Bytes));
        Assert.Equal(ranks.Length, current.Validations);

        var freshMap = MakeMap(source, rows, Includes);
        var fresh = await ByteFilteredWindowReader.ReadAsync(source, freshMap, 1, 4, default, cache);
        Assert.True(fresh.ManagedBytesRead > 0);
        var next = new CountingSource(rows, revision: 2);
        cache.Advance(source, next);
        fresh = await ByteFilteredWindowReader.ReadAsync(next, freshMap, 1, 4, default, cache, previous, previousRank);
        Assert.True(fresh.ManagedBytesRead > 0);

        next.FailValidation = true;
        await Assert.ThrowsAsync<IOException>(() =>
            ByteFilteredWindowReader.ReadAsync(next, freshMap, 1, 4, default, cache));

        bool Includes(int index) => sparse ? index % 512 == 0 : index % 32 != 0;
    }

    private static string[] MakeRows()
        => Enumerable.Range(0, 4096).Select(index => $"{index:D4}" + new string('x', 251)).ToArray();

    private static ByteFilterMap MakeMap(CountingSource source, string[] rows, Func<int, bool> visible)
    {
        var builder = new ByteFilterMap.Builder(source.Snapshot, maximumBytes: 4096);
        var offset = 0L;
        for (var index = 0; index < rows.Length; index++)
        {
            var end = offset + rows[index].Length;
            builder.Add(new(offset, end, end + 1), visible(index));
            offset = end + 1;
        }
        return builder.Build();
    }

    private sealed class CountingSource(string[] rows, long revision = 1) : IByteLogSource
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(string.Join('\n', rows) + "\n");
        private int _reads;
        private long _bytesRead;
        private int _validations;

        public ByteLogSnapshot Snapshot => new(default, revision, FileEncoding.Utf8, 0, _bytes.Length, _bytes.Length);
        public bool FailValidation { get; set; }

        public ValueTask<int> ReadAsync(Memory<byte> target, long offset, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _reads);
            Interlocked.Add(ref _bytesRead, target.Length);
            _bytes.AsMemory((int)offset, target.Length).CopyTo(target);
            return ValueTask.FromResult(target.Length);
        }

        public ValueTask ValidateAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _validations);
            if (FailValidation)
                throw new IOException("The source was replaced during the read.");
            return ValueTask.CompletedTask;
        }

        internal (int Reads, long Bytes, int Validations) ResetCounts()
            => (Interlocked.Exchange(ref _reads, 0), Interlocked.Exchange(ref _bytesRead, 0),
                Interlocked.Exchange(ref _validations, 0));
    }
}
