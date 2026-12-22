namespace LogReader.Core.Models;

using System.IO;
using System.Runtime.CompilerServices;

/// <summary>Accounts unique immutable membership blocks across open filters and retained snapshots.</summary>
internal sealed class ByteFilterMemoryBudget(int capacity)
{
    internal static ByteFilterMemoryBudget Shared { get; } = new(128 * 1024 * 1024);

    private readonly object _gate = new();
    private readonly ConditionalWeakTable<ByteFilterMap.Block, object> _registered = new();
    private readonly List<(WeakReference<ByteFilterMap.Block> Reference, int Bytes)> _blocks = new();
    private readonly List<(WeakReference<ByteFilterMap> Reference, int Bytes)> _maps = new();
    private long _retained;

    internal void Admit(ByteFilterMap map)
    {
        lock (_gate)
        {
            var addedBlocks = map.Blocks.Where(block => !_registered.TryGetValue(block, out _)).ToArray();
            var mapOverhead = checked(64 + map.Blocks.Count * IntPtr.Size);
            var required = mapOverhead + addedBlocks.Sum(block => (long)block.RetainedBytes);
            if (required > capacity - _retained)
            {
                _retained -= Sweep(_blocks);
                _retained -= Sweep(_maps);
            }
            if (required > capacity - _retained)
                throw new IOException("The shared filtered display map budget is exhausted.");

            foreach (var block in addedBlocks)
            {
                _registered.Add(block, _gate);
                _blocks.Add((new(block), block.RetainedBytes));
            }
            _maps.Add((new(map), mapOverhead));
            _retained += required;
        }
    }

    private static long Sweep<T>(List<(WeakReference<T> Reference, int Bytes)> references) where T : class
    {
        var released = 0L;
        references.RemoveAll(item =>
        {
            if (item.Reference.TryGetTarget(out _))
                return false;
            released += item.Bytes;
            return true;
        });
        return released;
    }
}
