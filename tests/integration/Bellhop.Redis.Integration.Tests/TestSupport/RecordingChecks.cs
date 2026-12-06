using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The rules the store's commands follow, checked on what the server's MONITOR recorded: the command baseline and the
/// features never used, the unique keys and concurrency counters of the layout, declared keys of one hash tag and one
/// namespace at most, the call's time from a TIME in ARGV[1], and loading by EVALSHA, with EVAL only after NOSCRIPT.
/// </summary>
/// <remarks>
/// A line counts as the store's when its connection's client name, which the client library sends as it connects, is one
/// the test gave the store; a command a script ran counts as the store's when the store ran the script. Every other
/// client of the shared server is left out.
/// </remarks>
internal static class RecordingChecks
{
    /// <summary>The key the client library reads as it connects, to break ties between primaries.</summary>
    public const string TieBreakerKey = "__Booksleeve_TieBreak";

    /// <summary>The channel the client library subscribes to, to hear of a new primary.</summary>
    public const string ConfigurationChannel = "__Booksleeve_MasterChanged";

    /// <summary>The trivial script the store probes scripting with, sent as EVAL with no keys.</summary>
    public const string ProbeScript = "return 1";

    /// <summary>The script the store reads INFO with on a multiplexer that refuses INFO itself (one without allowAdmin).</summary>
    public const string InfoScript = "return redis.call('INFO')";

    /// <summary>
    /// How far ARGV[1] may be from the time MONITOR gives a TIME line: the reply and the line's time are two reads of the
    /// clock, and a server that stalls between them must not fail a test that keeps the rule.
    /// </summary>
    public const long TimeSlackMicroseconds = 250_000;

    /// <summary>The baseline's data commands, ZRANGE for paging and PUBLISH: what a script may run.</summary>
    public static IReadOnlySet<string> ScriptCommands { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "SET", "GET", "DEL", "INCR", "DECR", "EXPIRE", "PTTL",
        "HSET", "HGET", "HMGET", "HGETALL", "HINCRBY", "HDEL",
        "LPUSH", "RPUSH", "RPOP", "LMOVE", "LREM", "LRANGE", "LLEN",
        "ZADD", "ZREM", "ZSCORE", "ZCARD", "ZRANGEBYSCORE", "ZRANGE", "ZREMRANGEBYSCORE", "ZPOPMIN", "ZRANK",
        "SADD", "SREM", "SMEMBERS", "SISMEMBER",
        "PUBLISH",
    };

    /// <summary>
    /// What the store itself may send: the script commands, and the rest of the baseline with the additions the store
    /// needs (TIME, HELLO and INFO, BLMOVE, and SUBSCRIBE and UNSUBSCRIBE of its wake channels).
    /// </summary>
    public static IReadOnlySet<string> StoreCommands { get; } = new HashSet<string>(ScriptCommands, StringComparer.Ordinal)
    {
        "BLMOVE", "SUBSCRIBE", "UNSUBSCRIBE", "EVAL", "EVALSHA", "MULTI", "EXEC", "TIME", "HELLO", "INFO",
    };

    /// <summary>What the client library sends of its own to connect, keep the connection alive and find the topology.</summary>
    public static IReadOnlySet<string> ConnectionCommands { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "AUTH", "HELLO", "PING", "ECHO", "INFO", "QUIT", "ROLE", "SENTINEL", "UNSUBSCRIBE", "ASKING", "READONLY",
    };

    /// <summary>The commands of the features never used, never sent, directly or in a script.</summary>
    public static IReadOnlySet<string> NeverUsed { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "FUNCTION", "FCALL", "FCALL_RO",
        "XADD", "XREAD", "XREADGROUP", "XRANGE", "XREVRANGE", "XLEN", "XGROUP", "XACK", "XCLAIM", "XAUTOCLAIM", "XDEL",
        "XTRIM", "XINFO", "XPENDING", "XSETID",
        "HEXPIRE", "HPEXPIRE", "HEXPIREAT", "HPEXPIREAT", "HTTL", "HPTTL", "HPERSIST", "HEXPIRETIME", "HPEXPIRETIME",
        "HGETEX", "HSETEX", "HGETDEL",
        "KEYS", "ZRANGEBYLEX", "SELECT", "WAIT", "WAITAOF", "MSET", "MSETNX", "PSUBSCRIBE",
    };

    private static readonly HashSet<string> _firstKeyCommands = new(StringComparer.Ordinal)
    {
        "SET", "GET", "INCR", "DECR", "EXPIRE", "PTTL",
        "HSET", "HGET", "HMGET", "HGETALL", "HINCRBY", "HDEL",
        "LPUSH", "RPUSH", "RPOP", "LREM", "LRANGE", "LLEN",
        "ZADD", "ZREM", "ZSCORE", "ZCARD", "ZRANGEBYSCORE", "ZRANGE", "ZREMRANGEBYSCORE", "ZPOPMIN", "ZRANK",
        "SADD", "SREM", "SMEMBERS", "SISMEMBER",
    };

    // A script call names the unique keys it may write in its KEYS; the commands it runs on them are checked one by one.
    private static readonly HashSet<string> _uniqueKeyCommands = new(StringComparer.Ordinal) { "SET", "GET", "DEL", "PTTL", "EXPIRE", "EVAL", "EVALSHA" };

    // A bulk create's script call is megabytes long: a violation quotes its start.
    private const int _quotedLineLength = 2_000;

    /// <summary>
    /// Names each line's client by its connection. An address's lines belong to one connection up to a line that starts
    /// another (<see cref="StartsConnection"/>): once a connection closes, the server may give its address to a new one,
    /// of another client. A connection carries the name it set, from the line that set it on; its lines before that take
    /// the first name it set when its start is in the recording, as they are its handshake. A connection that set no
    /// name in the recording takes the name the server lists for its address only when it is the address's last one;
    /// any other line is left unnamed, never given the name of another connection on its address. A command a script ran
    /// carries the name and connection of the line that ran the script, the line before it that a client sent.
    /// </summary>
    /// <param name="lines">The recording.</param>
    /// <param name="known">
    /// Names by address from the server's client list after the recording, for a connection that set its name before the
    /// recording began, as one that reconnected while the recorder was not yet listening.
    /// </param>
    public static IReadOnlyList<AttributedLine> Attribute(IReadOnlyList<MonitorLine> lines, IReadOnlyDictionary<string, string>? known = null)
    {
        var connections = new List<Connection>();
        var current = new Dictionary<string, int>(StringComparer.Ordinal);
        var connectionOf = new int[lines.Count];
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.IsLua)
            {
                connectionOf[i] = -1;
                continue;
            }

            // A client that fails AUTH may send it again: AUTH or HELLO after nothing but AUTH is the same handshake.
            if (!current.TryGetValue(line.Client, out var id) || (StartsConnection(line) && !connections[id].AuthOnly))
            {
                current[line.Client] = id = connections.Count;
                connections.Add(new Connection(StartsConnection(line)));
            }

            var connection = connections[id];
            connection.AuthOnly &= line.Command == "AUTH";
            if (NameSet(line) is { } name)
            {
                connection.Namings.Add((i, name));
            }

            connectionOf[i] = id;
        }

        var attributed = new List<AttributedLine>(lines.Count);
        var lastClientLine = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.IsLua)
            {
                attributed.Add(lastClientLine < 0
                    ? new AttributedLine(line, null, -1, -1)
                    : new AttributedLine(line, attributed[lastClientLine].Name, lastClientLine, attributed[lastClientLine].Connection));
                continue;
            }

            var id = connectionOf[i];
            var connection = connections[id];
            string? name = null;
            if (connection.Namings.Count > 0)
            {
                var index = i;
                name = connection.Namings.LastOrDefault(n => n.Index <= index).Name ?? (connection.Started ? connection.Namings[0].Name : null);
            }
            else if (current[line.Client] == id && known?.TryGetValue(line.Client, out var listed) == true)
            {
                name = listed;
            }

            attributed.Add(new AttributedLine(line, name, -1, id));
            lastClientLine = i;
        }

        return attributed;
    }

    /// <summary>
    /// Whether the line is the first a client library sends on a new connection: AUTH, which MONITOR shows redacted, on a
    /// server with a password, or HELLO with its protocol version, first without one and right after AUTH with one. A
    /// HELLO with no argument is the store's server check on a connection that is already open.
    /// </summary>
    public static bool StartsConnection(MonitorLine line) =>
        !line.IsLua && (line.Command == "AUTH" || (line.Command == "HELLO" && line.Arguments.Count > 1));

    /// <summary>
    /// Whether a client's line is one of the store's server checks, which it sends once per connection before any other
    /// call, and INFO once per health-check run: HELLO and INFO with no argument, the trivial script, INFO through a
    /// script, and CONFIG GET of maxmemory-policy or appendonly. The client library's own HELLO and INFO carry arguments.
    /// </summary>
    public static bool IsDetection(MonitorLine line) =>
        !line.IsLua
        && (line.Command is "HELLO" or "INFO" ? line.Arguments.Count == 1
            : line.Command == "EVAL" ? line.Arguments.Count == 3 && line.Arguments[1] is ProbeScript or InfoScript && line.Arguments[2] == "0"
            : line.Command == "CONFIG" && line.Subcommand == "GET" && line.Arguments.Count == 3
                && line.Arguments[2].ToLowerInvariant() is "maxmemory-policy" or "appendonly");

    /// <summary>
    /// The server checks among a client's lines, as text, without a bare HELLO that no INFO follows: the store sends one
    /// alone when a late connection event makes it ask whether its connection is still the one it checked, and finds it
    /// is. A check of a new connection is HELLO, INFO and the trivial script.
    /// </summary>
    public static IReadOnlyList<string> Checks(IReadOnlyList<MonitorLine> lines)
    {
        var checks = lines.Where(l => !l.IsLua && IsDetection(l)).ToList();
        return
        [
            .. checks.Where((l, i) => !(l.Command == "HELLO" && (i + 1 == checks.Count || !ReadsInfo(checks[i + 1]))))
                .Select(l => string.Join(' ', l.Arguments)),
        ];
    }

    private static bool ReadsInfo(MonitorLine line) => line.Command == "INFO" || (line.Command == "EVAL" && line.Arguments[1] == InfoScript);

    /// <summary>The lines without the store's server checks (<see cref="IsDetection"/>) and the commands their scripts ran.</summary>
    public static IReadOnlyList<MonitorLine> WithoutDetection(IReadOnlyList<MonitorLine> lines)
    {
        var kept = new List<MonitorLine>(lines.Count);
        var inDetection = false;
        foreach (var line in lines)
        {
            if (!line.IsLua)
            {
                inDetection = IsDetection(line);
            }

            if (!inDetection)
            {
                kept.Add(line);
            }
        }

        return kept;
    }

    /// <summary>Everything the store's lines break, each with the line; empty when it followed every rule.</summary>
    /// <param name="lines">The recording, every client's lines in the order the server ran them.</param>
    /// <param name="isStore">Whether a client name is one of the store's.</param>
    /// <param name="rules">The store's prefix, layout and scripts.</param>
    /// <param name="known">Names by address from the server's client list, as <see cref="Attribute"/> takes them.</param>
    public static IReadOnlyList<string> Violations(
        IReadOnlyList<MonitorLine> lines, Func<string, bool> isStore, RecordingRules rules, IReadOnlyDictionary<string, string>? known = null)
    {
        var attributed = Attribute(lines, known);
        var violations = new List<string>();
        var unique = rules.Layout.UniqueKey.ToRegex(rules.KeyPrefix);
        var counter = rules.Layout.ConcurrencyCounter.ToRegex(rules.KeyPrefix);
        var times = new Dictionary<int, List<long>>();
        var unanswered = new Dictionary<int, List<MonitorLine>>();
        var inMulti = new HashSet<int>();

        for (var i = 0; i < attributed.Count; i++)
        {
            var (line, name, parent, connection) = attributed[i];
            if (name is null || !isStore(name))
            {
                continue;
            }

            // On a multiplexer the store borrows, the client library sends SELECT to switch between the application's
            // database and database 0, and what runs on another database is the application's own: the store uses
            // database 0 only, so only those lines are its.
            if (!line.IsLua && rules.IsBorrowed?.Invoke(name) == true && (line.Command == "SELECT" || line.Database != 0))
            {
                continue;
            }

            void Fail(string rule) => violations.Add(
                $"{rule} [{name}] {(line.Text.Length > _quotedLineLength ? line.Text[.._quotedLineLength] + " ..." : line.Text)}");

            if (line.Database != 0)
            {
                Fail($"TECH-54: the command ran on database {line.Database}; the store uses database 0 only.");
            }

            if (line.IsLua)
            {
                CheckScriptCommand(line, attributed, parent, Fail);
                CheckKeys(line, KeysOf(line), rules.KeyPrefix, unique, counter, inScript: true, Fail);
                continue;
            }

            if (CommandProblem(line) is { } problem)
            {
                Fail(problem);
            }

            switch (line.Command)
            {
                case "TIME":
                    // Kept in order, so a script call finds a TIME near its ARGV[1] by binary search.
                    var sent = Of(times, connection);
                    var at = sent.BinarySearch(line.Microseconds);
                    sent.Insert(at < 0 ? ~at : at, line.Microseconds);
                    break;
                case "MULTI":
                    inMulti.Add(connection);
                    break;
                case "EXEC":
                    inMulti.Remove(connection);
                    break;
                case "EVAL" or "EVALSHA":
                    if (inMulti.Contains(connection))
                    {
                        Fail("TECH-54: a script ran between MULTI and EXEC.");
                    }

                    // The server check's scripts are no store call: no keys, no time, sent as EVAL on every connection.
                    if (IsDetection(line))
                    {
                        break;
                    }

                    CheckScriptCall(i, attributed, Of(times, connection), Of(unanswered, connection), rules, Fail);
                    break;
            }

            if (!IsConnectionManagement(line))
            {
                CheckKeys(line, KeysOf(line), rules.KeyPrefix, unique, counter, inScript: false, Fail);
            }
        }

        return violations;
    }

    /// <summary>The keys a command names: the first argument of a one-key command, both lists of LMOVE, every argument of DEL, a script's KEYS.</summary>
    public static IReadOnlyList<string> KeysOf(MonitorLine line)
    {
        var arguments = line.Arguments;
        return line.Command switch
        {
            _ when _firstKeyCommands.Contains(line.Command) && arguments.Count > 1 => [arguments[1]],
            "LMOVE" or "BLMOVE" => [.. arguments.Skip(1).Take(2)],
            "DEL" => [.. arguments.Skip(1)],
            "EVAL" or "EVALSHA" => DeclaredKeys(line) ?? [],
            _ => [],
        };
    }

    /// <summary>A script call's KEYS, or null when its key count cannot be read.</summary>
    public static IReadOnlyList<string>? DeclaredKeys(MonitorLine line) =>
        line.Arguments.Count > 2
        && int.TryParse(line.Arguments[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
        && line.Arguments.Count >= 3 + count
            ? [.. line.Arguments.Skip(3).Take(count)]
            : null;

    private static string? NameSet(MonitorLine line)
    {
        if (line.Command == "CLIENT" && line.Subcommand == "SETNAME" && line.Arguments.Count == 3)
        {
            return line.Arguments[2];
        }

        if (line.Command == "HELLO")
        {
            for (var i = 1; i < line.Arguments.Count - 1; i++)
            {
                if (line.Arguments[i].Equals("SETNAME", StringComparison.OrdinalIgnoreCase))
                {
                    return line.Arguments[i + 1];
                }
            }
        }

        return null;
    }

    /// <summary>Whether the client library sent the command of its own, to connect, keep alive or find the topology.</summary>
    public static bool IsConnectionManagement(MonitorLine line) =>
        ConnectionCommands.Contains(line.Command)
        || (line.Command == "CLIENT" && line.Subcommand is "SETNAME" or "SETINFO" or "ID")
        || (line.Command == "CLUSTER" && line.Subcommand is "NODES" or "SLOTS" or "SHARDS")
        || (line.Command == "CONFIG" && line.Subcommand == "GET")
        || (line.Command == "SUBSCRIBE" && line.Arguments.Skip(1).All(c => c == ConfigurationChannel))
        || (line.Command == "GET" && line.Arguments.Count == 2 && line.Arguments[1] == TieBreakerKey);

    /// <summary>Why the store may not send the command, or null when it may.</summary>
    private static string? CommandProblem(MonitorLine line)
    {
        var command = line.Command;
        if (NeverUsed.Contains(command) || (command == "CLIENT" && line.Subcommand == "TRACKING"))
        {
            return $"TECH-55: the store never uses {command}{(command == "CLIENT" ? " TRACKING" : "")}.";
        }

        if (command == "CONFIG" && line.Subcommand == "SET" && line.Arguments.Skip(2).Any(a => a.Equals("notify-keyspace-events", StringComparison.OrdinalIgnoreCase)))
        {
            return "TECH-55: the store never changes notify-keyspace-events.";
        }

        if (command == "SUBSCRIBE" && line.Arguments.Skip(1).Any(c => c.StartsWith("__keyspace@", StringComparison.Ordinal) || c.StartsWith("__keyevent@", StringComparison.Ordinal)))
        {
            return "TECH-55: the store never subscribes to keyspace notifications.";
        }

        if (command == "SCRIPT")
        {
            return "TECH-61: the store loads a script only by EVAL after the server answered NOSCRIPT, never with SCRIPT.";
        }

        if (command == "SET" && SetProblem(line) is { } set)
        {
            return set;
        }

        return StoreCommands.Contains(command) || IsConnectionManagement(line)
            ? null
            : $"TECH-54: {command} is not in the store's command baseline.";
    }

    private static string? SetProblem(MonitorLine line)
    {
        var options = line.Arguments.Skip(3).Select(a => a.ToUpperInvariant()).ToList();
        return options.Contains("NX") && options.Contains("PX") && !options.Any(o => o is "XX" or "EX" or "EXAT" or "PXAT" or "KEEPTTL" or "GET")
            ? null
            : "TECH-54: SET is sent only with NX and PX.";
    }

    private static void CheckScriptCommand(MonitorLine line, IReadOnlyList<AttributedLine> attributed, int parent, Action<string> fail)
    {
        if (parent < 0 || attributed[parent].Line.Command is not ("EVAL" or "EVALSHA"))
        {
            fail("TECH-58: a script command follows no EVAL or EVALSHA of the store.");
        }
        else if (IsDetection(attributed[parent].Line))
        {
            // The server check's INFO script runs INFO and nothing else; the trivial script runs no command.
            if (!(line.Command == "INFO" && line.Arguments.Count == 1 && attributed[parent].Line.Arguments[1] == InfoScript))
            {
                fail($"TECH-69: the server check's script ran {line.Command}; only its INFO script runs a command, INFO.");
            }

            return;
        }

        if (line.Command == "TIME")
        {
            fail("TECH-59: a script never reads TIME; the call's time is ARGV[1].");
        }
        else if (NeverUsed.Contains(line.Command))
        {
            fail($"TECH-55: the store never uses {line.Command}, in a script or out of one.");
        }
        else if (!ScriptCommands.Contains(line.Command))
        {
            fail($"TECH-54: a script runs only data commands of the baseline, not {line.Command}.");
        }
        else if (line.Command == "SET" && SetProblem(line) is { } set)
        {
            fail(set);
        }
    }

    /// <summary>Whether <paramref name="sorted"/>, TIME lines' times in order, holds one within the slack of <paramref name="at"/>.</summary>
    private static bool HasTimeNear(List<long> sorted, long at)
    {
        var first = sorted.BinarySearch(at - TimeSlackMicroseconds);
        first = first < 0 ? ~first : first;
        return first < sorted.Count && sorted[first] <= at + TimeSlackMicroseconds;
    }

    private static void CheckScriptCall(
        int index,
        IReadOnlyList<AttributedLine> attributed,
        List<long> times,
        List<MonitorLine> evalshas,
        RecordingRules rules,
        Action<string> fail)
    {
        var line = attributed[index].Line;
        var keys = DeclaredKeys(line);
        if (keys is null)
        {
            fail("TECH-58: the script call's key count cannot be read.");
            return;
        }

        var sha = line.Command == "EVALSHA"
            ? line.Arguments[1].ToLowerInvariant()
            : Sha1Of(line.Bytes[1]);
        if (!rules.Scripts.ContainsKey(sha))
        {
            fail($"TECH-61: the script {sha} is not one of the store's.");
        }

        // One hash tag; within it one namespace's keys or store-wide keys, and both only for a script declared to span
        // store-wide keys.
        var tags = keys.Select(HashSlots.Tag).Distinct(StringComparer.Ordinal).ToList();
        var scopes = keys.Select(NamespaceOf).Distinct(StringComparer.Ordinal).ToList();
        if (keys.Count == 0)
        {
            fail("TECH-58: a script is called with no KEYS; every key it touches is declared.");
        }
        else if (tags.Count > 1)
        {
            fail($"TECH-58: the script's KEYS have different hash tags: {string.Join(", ", keys)}.");
        }
        else if (scopes.Count(s => s.Length > 0) > 1)
        {
            fail($"TECH-58: the script's KEYS hold the keys of two namespaces: {string.Join(", ", keys)}.");
        }
        else if (scopes.Count > 1 && rules.SpanningScripts?.Contains(sha) != true)
        {
            fail($"TECH-58: the script's KEYS mix a namespace's keys with store-wide keys, and it is not declared to span them: {string.Join(", ", keys)}.");
        }

        // ARGV[1] is the store call's time, read with a TIME on the same connection before the call, plus an offset the
        // test's stores added to it. Calls of several store calls may interleave on one connection, so it is the reply of
        // any earlier TIME there, not of the last. The TIME must come first in the recording; MONITOR's own timestamp of
        // the script line can lag the TIME reply by a few milliseconds, so it is compared with the same slack.
        var time = line.Arguments.Count > 3 + keys.Count ? line.Arguments[3 + keys.Count] : null;
        var offsets = rules.TimeOffsets ?? [0];
        if (time is null || !Regex.IsMatch(time, "^[0-9]+$") || !long.TryParse(time, NumberStyles.None, CultureInfo.InvariantCulture, out var now))
        {
            fail($"TECH-59: ARGV[1] is \"{time}\", not the call's time as a decimal string of microseconds.");
        }
        else if (times.Count == 0)
        {
            fail("TECH-59: no TIME was sent on the connection before the script call.");
        }
        else if (!offsets.Any(offset => now - offset <= line.Microseconds + TimeSlackMicroseconds && HasTimeNear(times, now - offset)))
        {
            fail($"TECH-59: ARGV[1] is {now}, not the reply of a TIME sent on the connection before the call (TIME at {string.Join(", ", times)}) plus an offset of the test's stores ({string.Join(", ", offsets)}).");
        }

        // An EVAL answers one earlier EVALSHA of the same script, KEYS and ARGV on the connection, which got NOSCRIPT;
        // other calls may come between them when store calls interleave.
        if (line.Command == "EVALSHA")
        {
            evalshas.Add(line);
        }
        else
        {
            var answered = evalshas.FindIndex(e =>
                e.Arguments[1].Equals(sha, StringComparison.OrdinalIgnoreCase)
                && e.Arguments.Skip(2).SequenceEqual(line.Arguments.Skip(2), StringComparer.Ordinal));
            if (answered < 0)
            {
                fail("TECH-61: EVAL sends a script's source only after an EVALSHA of the same script and arguments, which the server answered with NOSCRIPT.");
            }
            else
            {
                evalshas.RemoveAt(answered);
            }
        }

        var declared = keys.ToHashSet(StringComparer.Ordinal);
        for (var child = index + 1; child < attributed.Count && attributed[child].Line.IsLua; child++)
        {
            foreach (var key in KeysOf(attributed[child].Line).Where(k => !declared.Contains(k)))
            {
                fail($"TECH-58: the script touched {key}, which is not in its KEYS ({attributed[child].Line.Text}).");
            }
        }
    }

    private static List<T> Of<T>(Dictionary<int, List<T>> lists, int connection)
    {
        if (!lists.TryGetValue(connection, out var list))
        {
            lists[connection] = list = [];
        }

        return list;
    }

#pragma warning disable CA5350 // Redis names a cached script by the SHA1 of its source.
    private static string Sha1Of(byte[] source) => Convert.ToHexStringLower(SHA1.HashData(source));
#pragma warning restore CA5350

    /// <summary>
    /// The namespace of a key as docs/redis-key-layout.md composes it, the text of the braces right after the hash tag's,
    /// or empty for a store-wide key, whose hash tag the colon follows.
    /// </summary>
    private static string NamespaceOf(string key)
    {
        var tagEnd = key.IndexOf('}', StringComparison.Ordinal);
        if (tagEnd < 0 || tagEnd + 1 >= key.Length || key[tagEnd + 1] != '{')
        {
            return "";
        }

        var end = key.IndexOf('}', tagEnd + 2);
        return end < 0 ? "" : key[(tagEnd + 2)..end];
    }

    private static void CheckKeys(
        MonitorLine line, IReadOnlyList<string> keys, string prefix, Regex unique, Regex counter, bool inScript, Action<string> fail)
    {
        foreach (var key in keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                fail($"TECH-68: the key {key} does not start with the store's prefix \"{prefix}\".");
            }

            if (unique.IsMatch(key) && !_uniqueKeyCommands.Contains(line.Command))
            {
                fail($"TECH-56: the unique key {key} is written by {line.Command}; unique keys are written only with SET NX PX.");
            }

            if (counter.IsMatch(key) && !inScript && line.Command is not ("GET" or "EVAL" or "EVALSHA"))
            {
                fail($"TECH-56: the concurrency counter {key} is changed by {line.Command} outside a script.");
            }
        }
    }

    /// <summary>One connection's share of the recording: whether its start is in it, and the names it set there.</summary>
    private sealed class Connection(bool started)
    {
        public bool Started { get; } = started;

        /// <summary>Whether it has sent nothing but AUTH so far.</summary>
        public bool AuthOnly { get; set; } = true;

        public List<(int Index, string Name)> Namings { get; } = [];
    }
}
