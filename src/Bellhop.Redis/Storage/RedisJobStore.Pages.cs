using System.Text;
using Bellhop.Redis.Scripts;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// The paged reads by name: the namespace's sets of names scored 0, which Redis keeps in the byte order of their UTF-8
// text, read one page at a time from a cursor by the page-names script.
internal sealed partial class RedisJobStore
{
    /// <summary>
    /// Compares names as the sets of names order them: by the bytes of their UTF-8 text, which is Unicode code point
    /// order. It differs from ordinal order only between a character from U+E000 to U+FFFF and one beyond U+FFFF.
    /// </summary>
    private static int CompareByCodePoint(string x, string y) =>
        Encoding.UTF8.GetBytes(x).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(y));

    /// <summary>
    /// Reads the records of the names in <paramref name="set"/> after <paramref name="after"/>, in its order, until it has
    /// <paramref name="maxCount"/> of them or the set ends. Each step is one page-names call at the store call's time
    /// <paramref name="now"/>, then <paramref name="read"/> of the step's names, which leaves out a name whose record is
    /// gone or not to be listed; the next step goes on past the step's last name, so a result of fewer records than
    /// asked means that no more follow.
    /// </summary>
    private static async Task<IReadOnlyList<T>> PageByNameAsync<T>(
        IDatabaseAsync database,
        long now,
        RedisKey set,
        string? after,
        int maxCount,
        Func<IReadOnlyList<string>, Task<IReadOnlyList<T>>> read,
        CancellationToken ct)
    {
        var records = new List<T>(maxCount);
        var cursor = after ?? "";
        while (records.Count < maxCount)
        {
            ct.ThrowIfCancellationRequested();
            var wanted = maxCount - records.Count;
            var names = await PageNamesAsync(database, now, set, cursor, wanted).ConfigureAwait(false);
            if (names.Count == 0)
            {
                break;
            }

            records.AddRange(await read(names).ConfigureAwait(false));
            if (names.Count < wanted)
            {
                break;
            }

            cursor = names[^1];
        }

        return records;
    }

    /// <summary>One page-names call: the names of <paramref name="set"/> after <paramref name="cursor"/> ('' for none), at most <paramref name="count"/>.</summary>
    private static async Task<IReadOnlyList<string>> PageNamesAsync(IDatabaseAsync database, long now, RedisKey set, string cursor, int count)
    {
        var reply = await RedisScripts.PageNames.EvaluateAsync(database, [set], now, cursor, RedisText.Integer(count)).ConfigureAwait(false);
        return [.. ((RedisResult[])reply!).Select(static name => (string)name!)];
    }
}
