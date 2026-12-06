using System.Globalization;
using System.Text.RegularExpressions;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The counters the claim and end-of-run scripts keep, held to the jobs they count: under one prefix, the running count
/// of each queue (<c>{_shared}:running</c>) is the number of its Processing jobs in every namespace, each concurrency
/// counter (<c>{_shared}:concurrency:&lt;key&gt;</c>) the number of Processing jobs of its key, and each node's
/// long-running count (<c>{_shared}{ns}:long-running</c>) the number of LongRunning jobs it is processing in that
/// namespace. A counter of a key no job is processing is zero or absent.
/// </summary>
internal static partial class RunningCounters
{
    private const string _processing = "2";

    private static readonly RedisValue[] _fields = ["state", "queue", "concurrency", "long-running", "lease-owner"];

    /// <summary>One line per counter that differs from what the job hashes say; reads only.</summary>
    /// <param name="keys">Every key under the prefix, with its type as TYPE names it.</param>
    public static async Task<IReadOnlyList<string>> ViolationsAsync(IDatabase admin, IReadOnlyList<(string Key, string Type)> keys, string prefix)
    {
        var running = new Dictionary<string, long>(StringComparer.Ordinal);
        var concurrency = new Dictionary<string, long>(StringComparer.Ordinal);
        var longRunning = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, type) in keys)
        {
            if (type != "hash" || JobHash().Match(key[prefix.Length..]) is not { Success: true } match)
            {
                continue;
            }

            var values = await admin.HashGetAsync(key, _fields);
            if ((string?)values[0] != _processing)
            {
                continue;
            }

            Count(running, (string?)values[1] ?? "");
            if ((string?)values[2] is { Length: > 0 } concurrencyKey)
            {
                Count(concurrency, concurrencyKey);
            }

            if ((string?)values[3] == "1")
            {
                Count(longRunning, $"{{_shared}}{{{match.Groups["ns"].Value}}}:long-running {(string?)values[4]}");
            }
        }

        var violations = new List<string>();
        var shared = prefix + "{_shared}:";
        var actualRunning = new Dictionary<string, long>(StringComparer.Ordinal);
        var actualConcurrency = new Dictionary<string, long>(StringComparer.Ordinal);
        var actualLongRunning = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, type) in keys)
        {
            var rest = key[prefix.Length..];
            if (key == shared + "running" && type == "hash")
            {
                foreach (var entry in await admin.HashGetAllAsync(key))
                {
                    actualRunning[entry.Name!] = Number(entry.Value);
                }
            }
            else if (key.StartsWith(shared + "concurrency:", StringComparison.Ordinal) && type == "string")
            {
                actualConcurrency[key[(shared.Length + "concurrency:".Length)..]] = Number(await admin.StringGetAsync(key));
            }
            else if (LongRunning().IsMatch(rest) && type == "hash")
            {
                foreach (var entry in await admin.HashGetAllAsync(key))
                {
                    actualLongRunning[$"{rest} {entry.Name}"] = Number(entry.Value);
                }
            }
        }

        Compare(violations, "{_shared}:running, queue", running, actualRunning);
        Compare(violations, "{_shared}:concurrency:<key>, key", concurrency, actualConcurrency);
        Compare(violations, "long-running, node", longRunning, actualLongRunning);
        return violations;
    }

    private static void Count(Dictionary<string, long> counts, string name) =>
        counts[name] = counts.GetValueOrDefault(name) + 1;

    private static long Number(RedisValue value) =>
        long.TryParse((string?)value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : long.MinValue;

    private static void Compare(List<string> violations, string what, Dictionary<string, long> expected, Dictionary<string, long> actual)
    {
        foreach (var name in expected.Keys.Union(actual.Keys).Order(StringComparer.Ordinal))
        {
            var processing = expected.GetValueOrDefault(name);
            var counted = actual.GetValueOrDefault(name);
            if (processing != counted)
            {
                violations.Add($"Counter {what} \"{name}\": counts {(counted == long.MinValue ? "a value that is no integer" : counted)}, but {processing} job(s) are Processing.");
            }
        }
    }

    // A job hash: the job key without a further part (history, log, ...); the id names its namespace outside the default.
    [GeneratedRegex(@"^\{_shared\}\{(?<ns>[a-z][a-z0-9_]*)\}:job:\d{19}(-[a-z][a-z0-9_]*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex JobHash();

    [GeneratedRegex(@"^\{_shared\}\{[a-z][a-z0-9_]*\}:long-running$", RegexOptions.CultureInvariant)]
    private static partial Regex LongRunning();
}
