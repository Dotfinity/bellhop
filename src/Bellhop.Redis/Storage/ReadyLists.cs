using Bellhop.Redis.Keys;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

/// <summary>
/// Reads a claim's ready lists in the claim's order, some entries at a time, each read going on where the last stopped.
/// </summary>
/// <remarks>
/// The place is an offset into a list, so a job another node takes from its head meanwhile shifts the list under it and
/// the next read may pass over an entry; that claim misses it, the next one sees it.
/// </remarks>
internal sealed class ReadyLists(IDatabaseAsync database, RedisKeys keys, IReadOnlyList<(string Queue, int Priority)> lists)
{
    private int _list;
    private long _offset;

    /// <summary>How many entries the reads have returned.</summary>
    public int Read { get; private set; }

    /// <summary>Whether every list has been read to its end.</summary>
    public bool Ended => _list >= lists.Count;

    /// <summary>
    /// The next entries, up to <paramref name="count"/>, in one round trip: the rest of the current list and the heads of
    /// the lists after it.
    /// </summary>
    public async Task<IReadOnlyList<(string Id, string Queue, int Priority)>> NextAsync(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        var reads = new List<Task<RedisValue[]>>();
        for (var l = _list; l < lists.Count; l++)
        {
            var from = l == _list ? _offset : 0;
            reads.Add(database.ListRangeAsync(keys.Ready(lists[l].Queue, lists[l].Priority), from, from + count - 1));
        }

        var pages = await Task.WhenAll(reads).ConfigureAwait(false);
        var entries = new List<(string Id, string Queue, int Priority)>();
        foreach (var ids in pages)
        {
            var (queue, priority) = lists[_list];
            var taken = Math.Min(ids.Length, count - entries.Count);
            entries.AddRange(ids.Take(taken).Select(id => ((string)id!, queue, priority)));
            if (taken == ids.Length && ids.Length < count)
            {
                _list++;
                _offset = 0;
                continue;
            }

            _offset += taken;
            break;
        }

        Read += entries.Count;
        return entries;
    }
}
