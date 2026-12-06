using System.Globalization;
using System.Text.RegularExpressions;
using Bellhop.Redis.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The sets the scripts keep for the throttles page and the starvation alert, held to the jobs they list: under one
/// prefix, each namespace's holders of a concurrency key (<c>concurrency:&lt;key&gt;:holders</c>) are its Processing jobs of
/// the key, scored by sequence number; its waiting jobs of a concurrency key or a rate-limit key
/// (<c>concurrency:&lt;key&gt;:waiting</c>, <c>rate:&lt;key&gt;:waiting</c>) are its Enqueued jobs of the key, scored by when
/// each last entered Enqueued; and the store-wide concurrency keys held (<c>{_shared}:concurrency-keys</c>) are the keys
/// of every Processing job of any namespace. Every path into and out of Enqueued and Processing must keep them in step.
/// </summary>
internal static partial class ThrottleIndexes
{
    private const string _enqueued = "1";

    private const string _processing = "2";

    private static readonly RedisValue[] _fields = ["state", "concurrency", "rate-limit", "seq", "enqueued"];

    /// <summary>One line per set entry that differs from what the job hashes say; reads only.</summary>
    /// <param name="keys">Every key under the prefix, with its type as TYPE names it.</param>
    public static async Task<IReadOnlyList<string>> ViolationsAsync(IDatabase admin, IReadOnlyList<(string Key, string Type)> keys, string prefix)
    {
        var expected = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        var held = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (key, type) in keys)
        {
            if (type != "hash" || JobHash().Match(key[prefix.Length..]) is not { Success: true } match)
            {
                continue;
            }

            var ns = match.Groups["ns"].Value;
            var id = match.Groups["id"].Value;
            var values = await admin.HashGetAsync(key, _fields);
            var (state, concurrency, rate) = ((string?)values[0], (string?)values[1], (string?)values[2]);
            if (state == _processing && concurrency is not null)
            {
                Expect(expected, $"{{_shared}}{{{ns}}}:concurrency:{RedisText.Part(concurrency)}:holders", id, (string?)values[3]);
                held.Add(concurrency);
            }
            else if (state == _enqueued)
            {
                if (concurrency is not null)
                {
                    Expect(expected, $"{{_shared}}{{{ns}}}:concurrency:{RedisText.Part(concurrency)}:waiting", id, (string?)values[4]);
                }

                if (rate is not null)
                {
                    Expect(expected, $"{{_shared}}{{{ns}}}:rate:{RedisText.Part(rate)}:waiting", id, (string?)values[4]);
                }
            }
        }

        var violations = new List<string>();
        var actual = new SortedDictionary<string, SortedDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (key, type) in keys)
        {
            var rest = key[prefix.Length..];
            if (key == prefix + "{_shared}:concurrency-keys" && type == "set")
            {
                var members = (await admin.SetMembersAsync(key)).Select(m => (string)m!).ToHashSet(StringComparer.Ordinal);
                violations.AddRange(held.Except(members).Select(k => $"Set {{_shared}}:concurrency-keys lacks \"{k}\", which a Processing job holds."));
                violations.AddRange(members.Except(held).Order(StringComparer.Ordinal).Select(k => $"Set {{_shared}}:concurrency-keys holds \"{k}\", which no Processing job holds."));
                held.Clear();
            }
            else if (ThrottleSet().IsMatch(rest) && type == "zset")
            {
                actual[rest] = new SortedDictionary<string, string>(
                    (await admin.SortedSetRangeByRankWithScoresAsync(key)).ToDictionary(e => (string)e.Element!, e => ((long)e.Score).ToString(CultureInfo.InvariantCulture)),
                    StringComparer.Ordinal);
            }
        }

        violations.AddRange(held.Select(k => $"Set {{_shared}}:concurrency-keys is missing, yet a Processing job holds \"{k}\"."));
        foreach (var set in expected.Keys.Union(actual.Keys).Order(StringComparer.Ordinal))
        {
            var want = expected.GetValueOrDefault(set) ?? [];
            var have = actual.GetValueOrDefault(set) ?? [];
            foreach (var id in want.Keys.Union(have.Keys).Order(StringComparer.Ordinal))
            {
                var (wanted, had) = (want.GetValueOrDefault(id), have.GetValueOrDefault(id));
                if (wanted != had)
                {
                    violations.Add($"Set {set}, job {id}: scored {had ?? "nothing"}, but its hash says {wanted ?? "it does not belong there"}.");
                }
            }
        }

        return violations;
    }

    private static void Expect(SortedDictionary<string, SortedDictionary<string, string>> expected, string set, string id, string? score)
    {
        if (!expected.TryGetValue(set, out var members))
        {
            expected.Add(set, members = new SortedDictionary<string, string>(StringComparer.Ordinal));
        }

        members[id] = score ?? "a missing field";
    }

    // A job hash: the job key without a further part (history, log, ...); the id names its namespace outside the default.
    [GeneratedRegex(@"^\{_shared\}\{(?<ns>[a-z][a-z0-9_]*)\}:job:(?<id>\d{19}(-[a-z][a-z0-9_]*)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex JobHash();

    // A namespace's holders or waiting jobs of a throttle key.
    [GeneratedRegex(@"^\{_shared\}\{[a-z][a-z0-9_]*\}:(concurrency:[^:{}]+:(holders|waiting)|rate:[^:{}]+:waiting)$", RegexOptions.CultureInvariant)]
    private static partial Regex ThrottleSet();
}
