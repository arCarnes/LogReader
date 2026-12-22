namespace LogReader.Infrastructure.Services;

using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using LogReader.Core;
using LogReader.Core.Models;

/// <summary>Locates and decodes windows using a bounded set of aligned pages from one captured extent.</summary>
internal static class ByteWindowReader
{
    internal const int PageBytes = 64 * 1024;
    internal const int MaximumWindowBytes = 1024 * 1024;
    internal const int MaximumRows = 4096;

    // Forward starts with the row owning the anchor byte. Backward ends with the row owning the byte before its anchor.
    internal static async Task<ByteLogWindow> ReadAsync(IByteLogSource file, ByteWindowRequest request, CancellationToken ct,
        ByteWindowPageCache? cache = null)
    {
        if (request.RowCount is < 1 or > MaximumRows)
            throw new ArgumentOutOfRangeException(nameof(request));

        var snapshot = file.Snapshot;
        var start = (long)snapshot.PreambleLength;
        var end = snapshot.DecodableEnd;
        var backward = request.Direction != ByteWindowDirection.Forward || request.Offset >= end;
        var offset = request.Direction == ByteWindowDirection.End ? end : Math.Clamp(request.Offset, start, end);
        if (start == end || backward && offset == start)
        {
            await file.ValidateAsync(ct).ConfigureAwait(false);
            return new(snapshot, [], null, 0);
        }

        var width = ByteNewlineScanner.CodeUnitWidth(snapshot.Encoding);
        var target = backward ? offset - 1 : offset;
        target -= (target - start) % width;
        using var pages = new Pages(file, width, cache);
        await pages.GetAsync(target, ct).ConfigureAwait(false);
        var rowStart = await FindStartAsync(pages, target, ct).ConfigureAwait(false);
        ByteWindowFragment? fragment = null;
        var bounds = new List<ByteLineBounds>();

        while (rowStart is { } current && current < end && bounds.Count < request.RowCount)
        {
            var row = await FindEndAsync(pages, current, current, ct).ConfigureAwait(false);
            if (row == null)
            {
                var fragmentTarget = bounds.Count == 0 ? target : current;
                fragment = pages.Fragment(fragmentTarget, backward, current);
                break;
            }

            bounds.Add(row.Value);
            if (!backward)
            {
                rowStart = row.Value.NextStart;
            }
            else if (current == start)
            {
                break;
            }
            else if (bounds.Count < request.RowCount)
            {
                var previousTarget = checked(current - width);
                rowStart = await FindStartAsync(pages, previousTarget, ct).ConfigureAwait(false);
                if (rowStart == null)
                    fragment = pages.Fragment(previousTarget, backward: true, knownStart: null);
            }
        }

        if (bounds.Count == 0 && fragment == null)
            fragment = pages.Fragment(target, backward, rowStart);
        if (backward)
            bounds.Reverse();

        var knownOrdinals = bounds.Count > 0 && bounds[0].Start == start;
        var rows = new ByteWindowRow[bounds.Count];
        for (var i = 0; i < rows.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = bounds[i];
            rows[i] = new(row, pages.Decode(row.Start, row.ContentEnd), knownOrdinals ? i + 1L : null);
        }

        await file.ValidateAsync(ct).ConfigureAwait(false);
        pages.PublishValidatedPages();
        return new(snapshot, rows, fragment, pages.BytesRead);
    }

    internal static async Task<ByteLineBounds> ResolveLineAsync(IByteLogSource file, long offset, CancellationToken ct)
    {
        var snapshot = file.Snapshot;
        if (offset < snapshot.PreambleLength || offset >= snapshot.DecodableEnd)
            throw new ArgumentOutOfRangeException(nameof(offset));

        var width = ByteNewlineScanner.CodeUnitWidth(snapshot.Encoding);
        var aligned = checked(offset - (offset - snapshot.PreambleLength) % width);
        using var pages = new Pages(file, width, cache: null, retainWindow: false);
        var start = await FindStartAsync(pages, aligned, ct).ConfigureAwait(false);
        var bounds = await FindEndAsync(pages, start!.Value, Math.Max(start.Value, checked(aligned - width)), ct).ConfigureAwait(false);
        await file.ValidateAsync(ct).ConfigureAwait(false);
        return bounds!.Value;
    }

    internal static async Task<long> ResolveRowStartAsync(IByteLogSource file, long offset, CancellationToken ct)
    {
        var snapshot = file.Snapshot;
        if (offset < snapshot.PreambleLength || offset >= snapshot.DecodableEnd)
            throw new ArgumentOutOfRangeException(nameof(offset));

        var width = ByteNewlineScanner.CodeUnitWidth(snapshot.Encoding);
        var aligned = checked(offset - (offset - snapshot.PreambleLength) % width);
        using var pages = new Pages(file, width, cache: null, retainWindow: false);
        var start = await FindStartAsync(pages, aligned, ct).ConfigureAwait(false);
        await file.ValidateAsync(ct).ConfigureAwait(false);
        return start!.Value;
    }

    internal static async Task<ByteLogWindow> ContinueForwardAsync(IByteLogSource file, ByteWindowFragment fragment, int count,
        CancellationToken ct, ByteWindowPageCache? cache)
    {
        var offset = fragment.NextOffset;
        var snapshot = file.Snapshot;
        var width = ByteNewlineScanner.CodeUnitWidth(snapshot.Encoding);
        var probeBytes = 0;
        if (!fragment.ContinuesAfter && offset < snapshot.DecodableEnd)
        {
            var units = new byte[2 * width];
            await ByteLogFile.ReadFullyAsync(file.ReadAsync, units, checked(offset - width), ct).ConfigureAwait(false);
            probeBytes = units.Length;
            if (ReadUnit(units, snapshot.Encoding) == '\r' && ReadUnit(units.AsSpan(width), snapshot.Encoding) == '\n')
                offset = checked(offset + width);
        }

        if (offset >= snapshot.DecodableEnd)
        {
            await file.ValidateAsync(ct).ConfigureAwait(false);
            return new(snapshot, [], fragment, probeBytes);
        }
        var window = await ReadAsync(file, new(ByteWindowDirection.Forward, offset, count), ct, cache).ConfigureAwait(false);
        return window with { ManagedBytesRead = checked(window.ManagedBytesRead + probeBytes) };
    }

    private static async ValueTask<long?> FindStartAsync(Pages pages, long before, CancellationToken ct)
    {
        while (before > pages.Start)
        {
            var page = await pages.GetAsync(checked(before - pages.Width), ct).ConfigureAwait(false);
            if (page == null)
                return null;

            var index = ByteNewlineScanner.FindDelimiter(page.Before(before), pages.Encoding, last: true);
            if (index < 0)
            {
                before = page.Start;
                continue;
            }

            var delimiter = checked(page.Start + index);
            var after = await AfterDelimiterAsync(pages, page, delimiter, ct).ConfigureAwait(false);
            if (!after.HasValue || after.Value <= before)
                return after;

            // The anchor is on the LF of this CRLF, so the delimiter belongs to the preceding row.
            before = delimiter;
        }
        return pages.Start;
    }

    private static async ValueTask<ByteLineBounds?> FindEndAsync(Pages pages, long rowStart, long offset, CancellationToken ct)
    {
        while (offset < pages.End)
        {
            var page = await pages.GetAsync(offset, ct).ConfigureAwait(false);
            if (page == null)
                return null;

            var index = ByteNewlineScanner.FindDelimiter(page.After(offset), pages.Encoding, last: false);
            if (index >= 0)
            {
                var delimiter = checked(offset + index);
                var after = await AfterDelimiterAsync(pages, page, delimiter, ct).ConfigureAwait(false);
                return after.HasValue ? new ByteLineBounds(rowStart, delimiter, after.Value) : null;
            }
            offset = page.End;
        }

        return new(rowStart, pages.End, pages.End);
    }

    private static async ValueTask<long?> AfterDelimiterAsync(Pages pages, Page page, long delimiter, CancellationToken ct)
    {
        var after = checked(delimiter + pages.Width);
        if (after == pages.End || page.ReadUnit(delimiter, pages.Encoding) != '\r')
            return after;

        var next = await pages.GetAsync(after, ct).ConfigureAwait(false);
        return next == null ? null : next.ReadUnit(after, pages.Encoding) == '\n' ? checked(after + pages.Width) : after;
    }

    private sealed class Pages(IByteLogSource file, int width, ByteWindowPageCache? cache, bool retainWindow = true) : IDisposable
    {
        private readonly Dictionary<long, Page> _pages = new();
        private readonly List<(long Offset, byte[] Data)> _unpublished = new();
        private readonly Encoding _codec = EncodingHelper.GetEncoding(file.Snapshot.Encoding);
        private int _windowBytes;

        internal FileEncoding Encoding => file.Snapshot.Encoding;
        internal long Start => file.Snapshot.PreambleLength;
        internal long End => file.Snapshot.DecodableEnd;
        internal int Width => width;
        internal long BytesRead { get; private set; }

        internal async ValueTask<Page?> GetAsync(long offset, CancellationToken ct)
        {
            var key = OffsetKey(offset);
            if (_pages.TryGetValue(key, out var existing))
                return existing;

            var pageStart = Math.Max(key, Start);
            var length = checked((int)Math.Min(PageBytes - (pageStart - key), End - pageStart));
            if (length <= 0 || retainWindow && length > MaximumWindowBytes - _windowBytes)
                return null;

            if (!retainWindow && _pages.Count == 2)
            {
                var retired = _pages.First();
                _pages.Remove(retired.Key);
                ArrayPool<byte>.Shared.Return(retired.Value.Storage, clearArray: true);
            }
            var storage = cache?.Get(file, pageStart);
            if (storage == null)
            {
                storage = cache == null ? ArrayPool<byte>.Shared.Rent(length) : new byte[length];
                try
                {
                    await ByteLogFile.ReadFullyAsync(file.ReadAsync, storage.AsMemory(0, length), pageStart, ct).ConfigureAwait(false);
                }
                catch
                {
                    if (cache == null)
                        ArrayPool<byte>.Shared.Return(storage, clearArray: true);
                    throw;
                }
                BytesRead += length;
                if (cache != null)
                    _unpublished.Add((pageStart, storage));
            }

            var page = new Page(pageStart, storage, length);
            _pages.Add(key, page);
            if (retainWindow)
                _windowBytes += length;
            return page;
        }

        internal void PublishValidatedPages()
        {
            if (cache == null)
                return;
            foreach (var (offset, data) in _unpublished)
                cache.Add(file, offset, data);
        }

        internal string Decode(long start, long end)
        {
            if (start == end)
                return string.Empty;

            var first = _pages[OffsetKey(start)];
            var count = checked((int)(end - start));
            if (end <= first.End)
                return _codec.GetString(first.After(start)[..count]);

            var buffer = ArrayPool<byte>.Shared.Rent(count);
            try
            {
                for (var copied = 0; copied < count;)
                {
                    var offset = checked(start + copied);
                    var rest = _pages[OffsetKey(offset)].After(offset);
                    var take = Math.Min(rest.Length, count - copied);
                    rest[..take].CopyTo(buffer.AsSpan(copied));
                    copied += take;
                }
                return _codec.GetString(buffer.AsSpan(0, count));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        internal ByteWindowFragment? Fragment(long target, bool backward, long? knownStart)
        {
            if (!_pages.TryGetValue(OffsetKey(target), out var page))
                return null;

            var before = page.Before(target);
            var previous = ByteNewlineScanner.FindDelimiter(before, Encoding, last: true);
            var after = page.After(target);
            var next = ByteNewlineScanner.FindDelimiter(after, Encoding, last: false);
            long? localStart = previous >= 0 ? checked(page.Start + previous + Width) : page.Start == Start ? Start : null;
            var fragmentStart = backward || next == 0 ? localStart ?? page.Start : target;
            var fragmentEnd = next >= 0 ? checked(target + next) : backward ? checked(target + Width) : page.End;

            // An anchor on the LF of CRLF still belongs to the text preceding CR.
            if (next == 0 && previous >= 0 && previous == before.Length - Width && page.ReadUnit(checked(target - Width), Encoding) == '\r' &&
                page.ReadUnit(target, Encoding) == '\n')
            {
                fragmentEnd = checked(target - Width);
                var earlier = ByteNewlineScanner.FindDelimiter(page.Before(fragmentEnd), Encoding, last: true);
                localStart = earlier >= 0 ? checked(page.Start + earlier + Width) : page.Start == Start ? Start : null;
                fragmentStart = localStart ?? page.Start;
            }

            var rowStart = knownStart ?? localStart;
            var continuesBefore = !rowStart.HasValue || rowStart < fragmentStart;
            var continuesAfter = next < 0 && fragmentEnd < End;
            var previousOffset = fragmentStart;
            var nextOffset = next < 0 ? fragmentEnd : checked(fragmentEnd + Width);
            AlignFragment(page, ref fragmentStart, ref fragmentEnd, continuesBefore, continuesAfter);
            return new(fragmentStart, fragmentEnd, Decode(fragmentStart, fragmentEnd),
                continuesBefore, continuesAfter, previousOffset, nextOffset);
        }

        private void AlignFragment(Page page, ref long start, ref long end, bool continuesBefore, bool continuesAfter)
        {
            if (Width == sizeof(ushort))
            {
                if (continuesBefore && start < end && char.IsLowSurrogate(page.ReadUnit(start, Encoding))) start += Width;
                if (continuesAfter && start < end && char.IsHighSurrogate(page.ReadUnit(end - Width, Encoding))) end -= Width;
                return;
            }

            if (Encoding is not (FileEncoding.Utf8 or FileEncoding.Utf8Bom))
                return;
            while (continuesBefore && start < end && (page.After(start)[0] & 0xC0) == 0x80)
                start++;
            if (!continuesAfter || start == end)
                return;

            var tailStart = Math.Max(start, end - 4);
            var tail = page.After(tailStart)[..checked((int)(end - tailStart))];
            var leading = tail.Length - 1;
            while (leading > 0 && (tail[leading] & 0xC0) == 0x80)
                leading--;
            if (Rune.DecodeFromUtf8(tail[leading..], out _, out _) == OperationStatus.NeedMoreData)
                end = checked(tailStart + leading);
        }

        public void Dispose()
        {
            if (cache == null)
                foreach (var page in _pages.Values)
                    ArrayPool<byte>.Shared.Return(page.Storage, clearArray: true);
        }

        private static long OffsetKey(long offset) => offset / PageBytes * PageBytes;
    }

    private sealed class Page(long start, byte[] storage, int length)
    {
        internal long Start => start;
        internal long End => checked(start + length);
        internal byte[] Storage => storage;
        internal ReadOnlySpan<byte> Before(long offset) => storage.AsSpan(0, checked((int)(offset - start)));
        internal ReadOnlySpan<byte> After(long offset) => storage.AsSpan(checked((int)(offset - start)), checked((int)(End - offset)));

        internal char ReadUnit(long offset, FileEncoding encoding) => ByteWindowReader.ReadUnit(After(offset), encoding);
    }

    private static char ReadUnit(ReadOnlySpan<byte> unit, FileEncoding encoding) => encoding switch
    {
        FileEncoding.Utf16 => (char)BinaryPrimitives.ReadUInt16LittleEndian(unit),
        FileEncoding.Utf16Be => (char)BinaryPrimitives.ReadUInt16BigEndian(unit),
        _ => (char)unit[0]
    };
}
