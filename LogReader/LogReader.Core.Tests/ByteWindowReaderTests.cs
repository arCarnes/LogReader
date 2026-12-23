namespace LogReader.Core.Tests;

using LogReader.Core.Models;
using LogReader.Core.Tests.UncPerformance;
using LogReader.Infrastructure.Services;

public sealed class ByteWindowReaderTests
{
    [Fact]
    public async Task EveryByteOfSmallFixturesResolvesToTheExpectedRowAndItsNeighbors()
    {
        foreach (var fixture in ByteFramingFixtures.Create().Where(fixture => fixture.Bytes.Length <= 256))
        {
            var preamble = fixture.Rows.Length == 0 ? fixture.Extent : fixture.Rows[0].Start;
            var source = new MemorySource(fixture.Bytes, 0, new(default, 7, fixture.Encoding,
                checked((int)preamble), fixture.Bytes.Length, fixture.Extent));
            for (var offset = 0L; offset <= fixture.Extent; offset++)
            {
                var read = await ByteWindowReader.ReadAsync(source, new(ByteWindowDirection.Forward, offset, 2), default);
                var expected = offset == fixture.Extent
                    ? fixture.Rows.TakeLast(2)
                    : fixture.Rows.SkipWhile(row => row.NextStart <= offset).Take(2);
                AssertRows(expected, read);
            }

            var tail = await ByteWindowReader.ReadAsync(source, new(ByteWindowDirection.End, 0, 2), default);
            AssertRows(fixture.Rows.TakeLast(2), tail);
            foreach (var row in fixture.Rows)
            {
                var previous = await ByteWindowReader.ReadAsync(source,
                    new(ByteWindowDirection.Backward, row.Start, 2), default);
                AssertRows(fixture.Rows.TakeWhile(candidate => candidate.Start < row.Start).TakeLast(2), previous);
            }
        }
    }

    [Theory]
    [InlineData(2L * 1024 * 1024 * 1024)]
    [InlineData(4L * 1024 * 1024 * 1024)]
    public async Task ShortPagesPreserveCrlfAcrossThePageBoundaryAndDoNotInventOrdinals(long boundary)
    {
        var start = boundary - 8;
        var contents = "p\nprior\r\nmatch\r\nlast"u8.ToArray();
        var source = new MemorySource(contents, start, new(default, 2, FileEncoding.Utf8, 0,
            start + contents.Length, start + contents.Length));

        var window = await ByteWindowReader.ReadAsync(source, new(ByteWindowDirection.Forward, boundary, 3), default);

        Assert.Equal(new ByteLineBounds(start + 2, boundary - 1, boundary + 1), window.Rows[0].Bounds);
        Assert.Equal(new[] { "prior", "match", "last" }, window.Rows.Select(row => row.Text));
        Assert.All(window.Rows, row => Assert.Null(row.PhysicalLineNumber));
        Assert.Equal(ByteWindowReader.PageBytes + contents.Length - 8, window.ManagedBytesRead);
    }

    [Fact]
    public async Task OversizedRowCanBePagedAsAFragmentAndReadExactlyOnlyWithinTheTextCapacity()
    {
        var length = 3 * ByteWindowReader.MaximumWindowBytes;
        var contents = new byte[length];
        Array.Fill(contents, (byte)'a');
        var source = new MemorySource(contents, 0, new(default, 1, FileEncoding.Utf8, 0, length, length));
        var request = new ByteWindowRequest(ByteWindowDirection.Forward, length / 2 + 1, 2);

        var first = await ByteWindowReader.ReadAsync(source, request, default);
        Assert.Empty(first.Rows);
        var fragment = Assert.IsType<ByteWindowFragment>(first.Fragment);
        Assert.True(fragment.ContinuesBefore);
        Assert.True(fragment.ContinuesAfter);
        Assert.Equal(request.Offset, fragment.Start);
        Assert.Equal(fragment.End - fragment.Start, fragment.Text.Length);
        Assert.InRange(first.ManagedBytesRead, 1, ByteWindowReader.MaximumWindowBytes);

        var second = await ByteWindowReader.ReadAsync(source, request with { Offset = fragment.End }, default);
        Assert.Equal(fragment.End, Assert.IsType<ByteWindowFragment>(second.Fragment).Start);
        Assert.InRange(second.ManagedBytesRead, 1, ByteWindowReader.MaximumWindowBytes);

        var bounds = new ByteLineBounds(0, length, length);
        Assert.Equal(bounds, await ByteWindowReader.ResolveLineAsync(source, fragment.Start, default));
        await Assert.ThrowsAsync<IOException>(() => ByteLogContentReader.ReadExactLineAsync(source, bounds, 10_000, default));
        var whole = await ByteLogContentReader.ReadExactLineAsync(source, bounds, length, default);
        Assert.Equal(length, whole.Length);
        Assert.DoesNotContain(whole, character => character != 'a');
    }

    [Fact]
    public async Task FragmentContinuationAdvancesPastSplitUtf8AndTheFinalCrlf()
    {
        const int end = 2 * ByteWindowReader.MaximumWindowBytes - 1;
        var contents = new byte[end + 6];
        contents.AsSpan(0, end).Fill((byte)'a');
        "🙂"u8.CopyTo(contents.AsSpan(ByteWindowReader.MaximumWindowBytes - 2));
        "\r\nlast"u8.CopyTo(contents.AsSpan(end));
        var source = new MemorySource(contents, 0, new(default, 1, FileEncoding.Utf8, 0, contents.Length, contents.Length));

        var split = await ByteWindowReader.ReadAsync(source,
            new(ByteWindowDirection.Forward, ByteWindowReader.MaximumWindowBytes - 10, 1), default);
        var fragment = Assert.IsType<ByteWindowFragment>(split.Fragment);
        Assert.True(fragment.End < fragment.NextOffset);
        var continued = await ByteWindowReader.ContinueForwardAsync(source, fragment, 1, default, null);
        Assert.True(Assert.IsType<ByteWindowFragment>(continued.Fragment).End > fragment.NextOffset);

        var final = await ByteWindowReader.ReadAsync(source, new(ByteWindowDirection.Forward, end - 10, 1), default);
        fragment = Assert.IsType<ByteWindowFragment>(final.Fragment);
        Assert.False(fragment.ContinuesAfter);
        Assert.Equal(new ByteLineBounds(0, end, end + 2), await ByteWindowReader.ResolveLineAsync(source, fragment.Start, default));
        var next = await ByteWindowReader.ContinueForwardAsync(source, fragment, 1, default, null);
        Assert.Equal("last", Assert.Single(next.Rows).Text);
    }

    [Fact]
    public async Task SearchFragmentOffsetsFollowOriginalUtf8ReplacementBytes()
    {
        var bytes = new byte[3 * ByteWindowReader.PageBytes];
        bytes.AsSpan().Fill((byte)'a');
        bytes[0] = 0xFF;
        bytes[ByteWindowReader.PageBytes - 1] = 0xE2;
        bytes[ByteWindowReader.PageBytes] = 0x82;
        var matchOffset = 2 * ByteWindowReader.PageBytes - 2;
        "🙂match"u8.CopyTo(bytes.AsSpan(matchOffset));
        var bounds = new ByteLineBounds(0, bytes.Length, bytes.Length);
        var source = new MemorySource(bytes, 0, new(default, 1, FileEncoding.Utf8, 0, bytes.Length, bytes.Length));

        var text = await ByteLogContentReader.ReadExactLineAsync(source, bounds, bytes.Length, default);
        var match = text.IndexOf("🙂match", StringComparison.Ordinal);
        var fragment = await ByteLogContentReader.CreateSearchFragmentAsync(source, bounds, text, match, "🙂match".Length, default);
        Assert.Equal(matchOffset - 256, fragment.Start);
        Assert.Contains("🙂match", fragment.Text);
        Assert.True(await ByteLogContentReader.MatchesFragmentAsync(source, fragment, default));
        Assert.InRange(fragment.End - fragment.Start, 1, ByteWindowReader.MaximumWindowBytes);
    }

    [Fact]
    public async Task AWindowIsRejectedWhenTheSourceChangesAfterTheRead()
    {
        var cache = new ByteWindowPageCache();
        var source = new MemorySource("discarded\n"u8.ToArray(), 0, new(default, 1, FileEncoding.Utf8, 0, 10, 10),
            failValidation: true);

        await Assert.ThrowsAsync<IOException>(() => ByteWindowReader.ReadAsync(source,
            new(ByteWindowDirection.Forward, 0, 1), default, cache));
        Assert.True(source.ReadCompleted);
        Assert.Null(cache.Get(source, 0));
    }

    [Fact]
    public void CacheEvictsLeastRecentPagesBySessionAndRegistryAndRetiresOneSnapshot()
    {
        var cache = new ByteWindowPageCache();
        var sources = Enumerable.Range(0, 9).Select(i => new MemorySource([], 0,
            new(default, i, FileEncoding.Utf8, 0, 2L * ByteWindowReader.MaximumWindowBytes,
                2L * ByteWindowReader.MaximumWindowBytes))).ToArray();
        const int sessionPages = ByteWindowReader.MaximumWindowBytes / ByteWindowReader.PageBytes;
        var data = new byte[ByteWindowReader.PageBytes];
        for (var page = 0; page < sessionPages; page++)
            cache.Add(sources[0], page * ByteWindowReader.PageBytes, data);

        Assert.Same(data, cache.Get(sources[0], 0));
        cache.Add(sources[0], ByteWindowReader.MaximumWindowBytes, data);
        Assert.Null(cache.Get(sources[0], ByteWindowReader.PageBytes));
        Assert.Same(data, cache.Get(sources[0], 0));

        foreach (var source in sources.Skip(1))
            for (var page = 0; page < sessionPages; page++)
                cache.Add(source, page * ByteWindowReader.PageBytes, data);

        Assert.Null(cache.Get(sources[0], 0));
        Assert.Same(data, cache.Get(sources[1], 0));
        cache.Remove(sources[1]);
        Assert.Null(cache.Get(sources[1], 0));
        Assert.Same(data, cache.Get(sources[2], 0));
    }

    private static void AssertRows(IEnumerable<ByteFramingFixtures.Row> expected, ByteLogWindow actual)
    {
        Assert.Null(actual.Fragment);
        Assert.Equal(expected.Select(row => (new ByteLineBounds(row.Start, row.ContentEnd, row.NextStart), row.Text)),
            actual.Rows.Select(row => (row.Bounds, row.Text)));
        Assert.InRange(actual.ManagedBytesRead, 0, ByteWindowReader.MaximumWindowBytes);
    }

    private sealed class MemorySource(byte[] bytes, long start, ByteLogSnapshot snapshot, bool failValidation = false) : IByteLogSource
    {
        public ByteLogSnapshot Snapshot => snapshot;
        internal bool ReadCompleted { get; private set; }

        public ValueTask<int> ReadAsync(Memory<byte> target, long offset, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var count = Math.Min(target.Length, 4093);
            var readEnd = checked(offset + count);
            if (offset < 0 || readEnd > Snapshot.RawLength)
                throw new InvalidOperationException("Test reader reached outside its captured extent.");

            var buffer = target.Span[..count];
            buffer.Fill((byte)'z');
            var overlapStart = Math.Max(start, offset);
            var overlapEnd = Math.Min(checked(start + bytes.Length), readEnd);
            if (overlapStart < overlapEnd)
                bytes.AsSpan(checked((int)(overlapStart - start)), checked((int)(overlapEnd - overlapStart)))
                    .CopyTo(buffer[checked((int)(overlapStart - offset))..]);
            ReadCompleted = true;
            return ValueTask.FromResult(count);
        }

        public ValueTask ValidateAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (failValidation)
                throw new IOException("The fixture was replaced before validation.");
            return ValueTask.CompletedTask;
        }
    }
}
