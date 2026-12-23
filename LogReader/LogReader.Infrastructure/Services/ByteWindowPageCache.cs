namespace LogReader.Infrastructure.Services;

/// <summary>Registry-owned LRU for immutable pages from current byte snapshots.</summary>
internal sealed class ByteWindowPageCache
{
    private const int RegistryBudget = 8 * ByteWindowReader.MaximumWindowBytes;
    private const int SessionBudget = ByteWindowReader.MaximumWindowBytes;

    private readonly object _gate = new();
    private readonly LinkedList<CachedPage> _recent = new();
    private readonly Dictionary<(IByteLogSource Source, long Offset, object? Scope), LinkedListNode<CachedPage>> _pages = new();
    private readonly Dictionary<IByteLogSource, int> _sourceBytes = new();
    private int _totalBytes;

    internal byte[]? Get(IByteLogSource source, long offset, object? scope = null)
    {
        lock (_gate)
        {
            if (!_pages.TryGetValue((source, offset, scope), out var node))
                return null;

            _recent.Remove(node);
            _recent.AddFirst(node);
            return node.Value.Data;
        }
    }

    internal void Add(IByteLogSource source, long offset, byte[] data, object? scope = null)
    {
        lock (_gate)
        {
            if (_pages.ContainsKey((source, offset, scope)))
                return;

            var node = _recent.AddFirst(new CachedPage(source, offset, scope, data));
            _pages.Add((source, offset, scope), node);
            // Charge partial pages at full size to also bound metadata for small files.
            _sourceBytes[source] = _sourceBytes.GetValueOrDefault(source) + ByteWindowReader.PageBytes;
            _totalBytes += ByteWindowReader.PageBytes;

            var oldest = _recent.Last;
            while (_sourceBytes[source] > SessionBudget && oldest != null)
            {
                var newer = oldest.Previous;
                if (ReferenceEquals(oldest.Value.Source, source))
                    Evict(oldest);
                oldest = newer;
            }
            while (_totalBytes > RegistryBudget)
                Evict(_recent.Last!);
        }
    }

    internal void Remove(IByteLogSource source)
    {
        lock (_gate)
        {
            if (!_sourceBytes.ContainsKey(source))
                return;

            var node = _recent.Last;
            while (node != null)
            {
                var newer = node.Previous;
                if (ReferenceEquals(node.Value.Source, source))
                    Evict(node);
                node = newer;
            }
        }
    }

    internal void Advance(IByteLogSource previous, IByteLogSource current)
    {
        lock (_gate)
        {
            if (!_sourceBytes.ContainsKey(previous))
                return;
            var retained = _recent.Reverse().Where(page => ReferenceEquals(page.Source, previous) && page.Scope == null &&
                page.Offset % ByteWindowReader.PageBytes + page.Data.Length == ByteWindowReader.PageBytes).ToArray();
            Remove(previous);
            foreach (var page in retained)
                Add(current, page.Offset, page.Data);
        }
    }

    private void Evict(LinkedListNode<CachedPage> node)
    {
        var page = node.Value;
        _recent.Remove(node);
        _pages.Remove((page.Source, page.Offset, page.Scope));
        _totalBytes -= ByteWindowReader.PageBytes;
        var remaining = _sourceBytes[page.Source] - ByteWindowReader.PageBytes;
        if (remaining == 0)
            _sourceBytes.Remove(page.Source);
        else
            _sourceBytes[page.Source] = remaining;
    }

    private sealed record CachedPage(IByteLogSource Source, long Offset, object? Scope, byte[] Data);
}
