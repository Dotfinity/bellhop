using Bellhop.Redis.Scripts;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>What a scope's stores sent to the server during one call, as MONITOR recorded it.</summary>
internal static class CallRecording
{
    /// <summary>The commands that change data, which a store sends only inside its scripts.</summary>
    public static IReadOnlySet<string> WriteCommands { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "SET", "DEL", "INCR", "DECR", "EXPIRE", "HSET", "HINCRBY", "HDEL", "LPUSH", "RPUSH", "RPOP", "LMOVE", "BLMOVE", "LREM",
        "ZADD", "ZREM", "ZREMRANGEBYSCORE", "ZPOPMIN", "SADD", "SREM", "PUBLISH",
    };

    /// <summary>
    /// Runs <paramref name="call"/> and returns the lines the scope's connections sent while it ran, with the commands
    /// their scripts ran; a script's command has as its parent the index, in the returned lines, of the call that ran it.
    /// </summary>
    public static async Task<IReadOnlyList<AttributedLine>> RecordAsync(RedisTestScope scope, Func<Task> call)
    {
        var before = (await scope.AllRecordedAsync()).Count;
        await call();
        var all = await scope.AllRecordedAsync();
        var mine = new List<AttributedLine>();
        var positions = new Dictionary<int, int>();
        for (var i = before; i < all.Count; i++)
        {
            if (all[i].Name?.StartsWith(scope.Stem + "-", StringComparison.Ordinal) == true)
            {
                positions[i] = mine.Count;
                mine.Add(all[i] with { Parent = all[i].Parent >= 0 && positions.TryGetValue(all[i].Parent, out var parent) ? parent : -1 });
            }
        }

        return mine;
    }

    /// <summary>
    /// The commands a client sent of the lines, without those the client library sends of its own and the store's server
    /// checks, which the first call on a connection makes before its own commands.
    /// </summary>
    public static IReadOnlyList<MonitorLine> Sent(IReadOnlyList<AttributedLine> lines) =>
        [.. RecordingChecks.WithoutDetection([.. lines.Select(l => l.Line)]).Where(l => !l.IsLua && !RecordingChecks.IsConnectionManagement(l))];

    /// <summary>The script calls the client sent of the lines: EVALSHA, or EVAL after NOSCRIPT.</summary>
    public static IReadOnlyList<MonitorLine> Scripts(IReadOnlyList<AttributedLine> lines) =>
        [.. Sent(lines).Where(l => l.Command is "EVALSHA" or "EVAL")];

    /// <summary>
    /// The scripts the sent commands ran, by name, one per call: an EVAL right after an EVALSHA of the same script is its
    /// reload after NOSCRIPT, which the server answered the EVALSHA with.
    /// </summary>
    public static IReadOnlyList<string> ScriptCalls(IReadOnlyList<MonitorLine> sent)
    {
        var calls = new List<string>();
        MonitorLine? previous = null;
        foreach (var line in sent.Where(l => l.Command is "EVALSHA" or "EVAL"))
        {
            var name = ScriptName(line);
            if (!(line.Command == "EVAL" && previous?.Command == "EVALSHA" && ScriptName(previous) == name))
            {
                calls.Add(name);
            }

            previous = line;
        }

        return calls;
    }

    /// <summary>The name of the store's script a script call ran, by its SHA1 or its source.</summary>
    public static string ScriptName(MonitorLine line) =>
        RedisScripts.All.Single(s => line.Command == "EVALSHA" ? s.Sha1 == line.Arguments[1] : s.Source == line.Arguments[1]).Name;

    /// <summary>The count of a range read's LIMIT offset count; the read fails the test when it has no LIMIT.</summary>
    public static long Limit(MonitorLine line)
    {
        var at = line.Arguments.ToList().FindIndex(a => a.Equals("LIMIT", StringComparison.OrdinalIgnoreCase));
        at.Should().BePositive($"{line.Text} is bounded by LIMIT");
        return long.Parse(line.Arguments[at + 2], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The call's time, ARGV[1], of a script call.</summary>
    public static long Time(MonitorLine line) =>
        long.Parse(line.Arguments[3 + int.Parse(line.Arguments[2], System.Globalization.CultureInfo.InvariantCulture)], System.Globalization.CultureInfo.InvariantCulture);
}
