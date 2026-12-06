using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// What the server received while one read of the inventory ran: the commands the test's clients sent, with the commands
/// their scripts ran, as MONITOR recorded them, and the server's command statistics over the same time.
/// </summary>
/// <param name="Lines">The clients' lines, scripts' commands included, without connection management.</param>
/// <param name="Calls">The calls of each command the server counted, by lowercase name, scripts' included.</param>
internal sealed record InventoryCommands(IReadOnlyList<MonitorLine> Lines, IReadOnlyDictionary<string, long> Calls)
{
    /// <summary>The commands that walk a keyspace or a whole collection by cursor.</summary>
    public static readonly IReadOnlyList<string> Scans = ["keys", "scan", "sscan", "hscan", "zscan"];

    /// <summary>
    /// The collections a read may load whole, each bounded by something other than the stored jobs or their history: the
    /// operators' settings, the deployment's nodes, or one job, batch or record.
    /// </summary>
    public static readonly IReadOnlyList<(Regex Key, string Reason)> WholeReadsAllowed =
    [
        (KeyOf(@"\{_shared\}:throttles"), "the throttle settings, one field per key an operator set"),
        (KeyOf(@"\{_shared\}:processing"), "the processing controls, one field per paused or limited queue"),
        (KeyOf(@"\{_shared\}:concurrency-keys"), "the concurrency keys a Processing job holds, at most one per running job"),
        (KeyOf(@"\{_shared\}:namespaces"), "the namespaces, which a deployment names"),
        (KeyOf(@"\{_shared\}:notification-rules"), "the notification rules last published, from the options"),
        (KeyOf(@"\{_shared\}:notifications"), "the notification lease and counters, a fixed set of fields"),
        (KeyOf(@"\{_shared\}:store"), "the store hash, one field"),
        (KeyOf(@"\{_shared\}\{[^}]+\}:(generation|reset)"), "the namespace's generation marker and reset record, a few fields"),
        (KeyOf(@"\{_shared\}\{[^}]+\}:job:[^:]+(:entries|:history|:log|:continuations)?"), "one job's hash, index entries, transitions, captured log (CapturedLogLimit) or waiting continuations"),
        (KeyOf(@"\{_shared\}\{[^}]+\}:api-keys:expiring"), "the dashboard API keys past their expiry, which the read marks Expired and takes out: of the keys operators created"),
        (KeyOf(@"\{_shared\}\{[^}]+\}:batch:[^:]+(:members|:continuations)?"), "one batch, its members and continuations, which its removal takes as one step"),
        (KeyOf(@"\{_shared\}\{[^}]+\}:node:.+"), "one node's record"),
        (KeyOf(@"\{_shared\}\{[^}]+\}:recurring:[^:]+(:outcome)?"), "one recurring job's definition or last outcome"),
        (KeyOf(@"\{_shared\}\{[^}]+\}:queue:[^:]+:priorities"), "one queue's priorities that have a ready list"),
    ];

    private static readonly HashSet<string> _wholeCommands = new(StringComparer.Ordinal) { "HGETALL", "HKEYS", "HVALS", "SMEMBERS", "SUNION", "SINTER", "SDIFF" };

    private static readonly HashSet<string> _rangeCommands = new(StringComparer.Ordinal)
    {
        "ZRANGE", "ZREVRANGE", "ZRANGEBYSCORE", "ZREVRANGEBYSCORE", "ZRANGEBYLEX", "ZREVRANGEBYLEX", "LRANGE", "ZRANGESTORE",
    };

    /// <summary>The scan commands the server counted.</summary>
    public IReadOnlyList<string> ScansCounted => [.. Scans.Where(c => Calls.GetValueOrDefault(c) > 0).Select(c => $"{c} x{Calls[c]}")];

    /// <summary>The scan commands MONITOR recorded.</summary>
    public IReadOnlyList<MonitorLine> ScansRecorded => [.. Lines.Where(l => Scans.Contains(l.Command.ToLowerInvariant(), StringComparer.Ordinal))];

    /// <summary>Every read that loads a whole collection, or a range with no bound, of a key the allow-list does not name.</summary>
    public IReadOnlyList<MonitorLine> UnboundedReads(string prefix) =>
        [.. Lines.Where(l => IsUnbounded(l) && !WholeReadsAllowed.Any(a => a.Key.IsMatch(l.Arguments[1][prefix.Length..])))];

    /// <summary>The reads of whole collections the allow-list lets through, by key pattern, for the report.</summary>
    public IReadOnlyList<string> AllowedWholeReads(string prefix) =>
        [.. Lines.Where(IsUnbounded)
            .Select(l => (l.Command, Allowed: WholeReadsAllowed.FirstOrDefault(a => a.Key.IsMatch(l.Arguments[1][prefix.Length..]))))
            .Where(r => r.Allowed.Key is not null)
            .Select(r => $"{r.Command} {r.Allowed.Key}")
            .Distinct(StringComparer.Ordinal)];

    /// <summary>How many commands the clients sent and their scripts ran.</summary>
    public int Commands => Lines.Count;

    /// <summary>How many entries the range reads asked for, and how many hash reads were sent: the read's work.</summary>
    public long Entries => Lines.Sum(l => _rangeCommands.Contains(l.Command) ? Math.Max(0, RangeCount(l) ?? 0) : l.Command is "HMGET" or "HGET" or "ZSCORE" ? 1 : 0);

    /// <summary>The commands by name, with how often each was sent or run, for a failure message.</summary>
    public string Describe(int samples = 3)
    {
        var text = new StringBuilder();
        foreach (var group in Lines.GroupBy(l => (l.IsLua ? "lua " : "") + l.Command, StringComparer.Ordinal).OrderByDescending(g => g.Count()))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  {group.Key} x{group.Count()}: {string.Join(" | ", group.Take(samples).Select(l => Shorten(l.Text)))}");
        }

        return text.ToString();
    }

    /// <summary>Whether a read loads a whole collection or a range of one without a bound.</summary>
    public static bool IsUnbounded(MonitorLine line) =>
        line.Arguments.Count > 1 && (_wholeCommands.Contains(line.Command) || (_rangeCommands.Contains(line.Command) && RangeCount(line) is null));

    /// <summary>
    /// The most entries a range read can answer: its LIMIT's count, or the span of a read by rank or index whose ends are
    /// both counted from the same end; null when nothing bounds it.
    /// </summary>
    public static long? RangeCount(MonitorLine line)
    {
        var arguments = line.Arguments;
        var limit = arguments.ToList().FindIndex(a => a.Equals("LIMIT", StringComparison.OrdinalIgnoreCase));
        if (limit > 0)
        {
            var count = long.Parse(arguments[limit + 2], CultureInfo.InvariantCulture);
            return count < 0 ? null : count;
        }

        var byScoreOrLex = line.Command is "ZRANGEBYSCORE" or "ZREVRANGEBYSCORE" or "ZRANGEBYLEX" or "ZREVRANGEBYLEX"
            || arguments.Any(a => a.Equals("BYSCORE", StringComparison.OrdinalIgnoreCase) || a.Equals("BYLEX", StringComparison.OrdinalIgnoreCase));
        if (byScoreOrLex || arguments.Count < 4
            || !long.TryParse(arguments[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var start)
            || !long.TryParse(arguments[3], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var stop))
        {
            return null;
        }

        return (start >= 0) == (stop >= 0) ? Math.Max(0, stop - start + 1) : null;
    }

    private static string Shorten(string text) => text.Length <= 240 ? text : text[..240] + "...";

    private static Regex KeyOf(string pattern) => new("^" + pattern + "$", RegexOptions.CultureInvariant);
}
