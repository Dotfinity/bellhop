using System.Globalization;
using StackExchange.Redis;

namespace Bellhop.Redis.Server;

/// <summary>
/// The commands that check the server: HELLO and INFO to identify it, the trivial script to probe scripting, and CONFIG GET
/// where INFO lacks a setting. Each is sent to the one server the caller names, in database 0.
/// </summary>
/// <remarks>
/// A server or a client that refuses one of these reads leaves its value unknown; a lost connection or a timeout is
/// thrown as it is, an outage rather than an answer.
/// </remarks>
internal static class RedisServerProbe
{
    /// <summary>The trivial script whose success shows that the server runs scripts.</summary>
    public const string ProbeScript = "return 1";

    /// <summary>The scripting error when the client, not the server, refuses EVAL: its CommandMap disables the command.</summary>
    public const string EvalDisabledByClient = "the multiplexer's CommandMap disables EVAL, so the client never sent it";

    // INFO through a script, for a multiplexer that refuses INFO itself (one without allowAdmin, which the application
    // gave the store): a script may call INFO but not CONFIG.
    private const string _infoScript = "return redis.call('INFO')";

    /// <summary>
    /// Checks the server after its HELLO (<see cref="ReadHelloAsync"/>): INFO, the trivial script, then CONFIG GET for what
    /// INFO lacked.
    /// </summary>
    public static async Task<DetectedServer> DetectAsync(IServer server, IReadOnlyDictionary<string, string> hello)
    {
        var info = await ReadInfoAsync(server).ConfigureAwait(false);
        var scriptingError = await ProbeScriptingAsync(server).ConfigureAwait(false);
        var policy = Field(info, "maxmemory_policy") ?? await ReadConfigAsync(server, "maxmemory-policy").ConfigureAwait(false);
        var aof = await ReadAofAsync(server, info).ConfigureAwait(false);
        var replicas = int.TryParse(Field(info, "connected_slaves"), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count
            : (int?)null;
        var (family, name, version) = DetectedServer.Identify(hello, info);
        var role = Field(hello, "role") ?? Field(info, "role");
        return new DetectedServer(family, name, version, scriptingError, aof, replicas, policy, role);
    }

    /// <summary>The fields of INFO with no argument, which holds the server, memory, persistence and replication sections; empty when refused.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> ReadInfoAsync(IServer server)
    {
        RedisResult reply;
        try
        {
            reply = await ExecuteAsync(server, "INFO").ConfigureAwait(false);
        }
        catch (RedisCommandException)
        {
            try
            {
                reply = await ExecuteAsync(server, "EVAL", _infoScript, 0).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is RedisServerException or RedisCommandException)
            {
                return RedisInfo.Parse(null);
            }
        }
        catch (RedisServerException)
        {
            return RedisInfo.Parse(null);
        }

        // A server that answers INFO with anything but text gives no field rather than failing the check.
        return reply.IsNull || reply.Resp2Type is not (ResultType.BulkString or ResultType.SimpleString)
            ? RedisInfo.Parse(null)
            : RedisInfo.Parse((string?)reply);
    }

    /// <summary>
    /// Whether the server writes an append-only file: INFO's <c>aof_enabled</c>, or <c>CONFIG GET appendonly</c> on a
    /// server whose INFO lacks it; null when neither answers.
    /// </summary>
    public static async Task<bool?> ReadAofAsync(IServer server, IReadOnlyDictionary<string, string> info)
    {
        var enabled = Field(info, "aof_enabled") switch
        {
            "1" => true,
            "0" => false,
            _ => (bool?)null,
        };
        if (enabled is not null)
        {
            return enabled;
        }

        return await ReadConfigAsync(server, "appendonly").ConfigureAwait(false) switch
        {
            { } yes when yes.Equals("yes", StringComparison.OrdinalIgnoreCase) => true,
            { } no when no.Equals("no", StringComparison.OrdinalIgnoreCase) => false,
            _ => null,
        };
    }

    /// <summary>A field of INFO or HELLO, trimmed; null when the reply lacks it or it is blank.</summary>
    public static string? Field(IReadOnlyDictionary<string, string> fields, string name) =>
        fields.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;

    /// <summary>
    /// The fields of HELLO with no argument: the server's name, version and role, and the id of the connection it came on.
    /// It changes nothing about the connection; a server without HELLO answers with an error, which gives no field, and
    /// INFO then decides.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> ReadHelloAsync(IServer server)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        RedisResult reply;
        try
        {
            reply = await ExecuteAsync(server, "HELLO").ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisServerException or RedisCommandException)
        {
            // A multiplexer whose CommandMap disables HELLO refuses it as a server without HELLO does.
            return fields;
        }

        if (reply.Resp2Type != ResultType.Array || reply.IsNull)
        {
            return fields;
        }

        var parts = (RedisResult[])reply!;
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            if ((string?)parts[i] is { } key && parts[i + 1].Resp2Type is ResultType.BulkString or ResultType.SimpleString or ResultType.Integer
                && (string?)parts[i + 1] is { } value)
            {
                fields[key] = value;
            }
        }

        return fields;
    }

    /// <summary>
    /// Sends the trivial script as EVAL, never EVALSHA, so the probe does not depend on the script cache; returns the
    /// server's error, or null when the script ran.
    /// </summary>
    private static async Task<string?> ProbeScriptingAsync(IServer server)
    {
        try
        {
            await ExecuteAsync(server, "EVAL", ProbeScript, 0).ConfigureAwait(false);
            return null;
        }
        catch (RedisServerException exception)
        {
            return exception.Message;
        }
        catch (RedisCommandException)
        {
            return EvalDisabledByClient;
        }
    }

    /// <summary>
    /// One setting through CONFIG GET; null when the server gives none or refuses CONFIG, as managed services often do, or
    /// the client does (a multiplexer without allowAdmin).
    /// </summary>
    private static async Task<string?> ReadConfigAsync(IServer server, string name)
    {
        RedisResult reply;
        try
        {
            reply = await ExecuteAsync(server, "CONFIG", "GET", name).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisServerException or RedisCommandException)
        {
            return null;
        }

        if (reply.Resp2Type != ResultType.Array || reply.IsNull)
        {
            return null;
        }

        var parts = (RedisResult[])reply!;
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            if (string.Equals((string?)parts[i], name, StringComparison.OrdinalIgnoreCase)
                && (string?)parts[i + 1] is { Length: > 0 } value)
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static Task<RedisResult> ExecuteAsync(IServer server, string command, params object[] arguments) =>
        server.ExecuteAsync(RedisConnection.Database, command, arguments, CommandFlags.None);
}
