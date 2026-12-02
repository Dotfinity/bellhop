using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace Bellhop.Redis;

/// <summary>
/// One Lua script of the store, embedded in this assembly, and how every script is run: by EVALSHA with the SHA1 of its
/// source, and by EVAL with the source only when the server answers NOSCRIPT, which also puts it back in the server's
/// script cache. No other path loads a script, so what the store sends does not depend on the client library's cache.
/// </summary>
/// <remarks>
/// docs/redis-key-layout.md holds the rules every script follows: ARGV[1] is the time of the store call, read once
/// from the server with TIME; every key the script touches is in KEYS, and all of them share one hash tag, but for a
/// script declared to span the shared tag, whose KEYS may also hold store-wide keys; numbers are decimal strings.
/// </remarks>
internal sealed class RedisScript
{
    private const string NoScriptError = "NOSCRIPT";

    // The SHA1 as EVALSHA's argument, computed once; immutable, as the scripts are shared by every store of the process.
    private readonly ImmutableArray<byte> _hash;

    /// <summary>Creates a script from its source, whose line endings become <c>\n</c> so its SHA1 is the same on every checkout.</summary>
    /// <param name="name">The script's file name, without <c>.lua</c>.</param>
    /// <param name="source">The Lua source.</param>
    /// <param name="spansSharedTag">
    /// Whether the script changes store-wide state atomically with a namespace's keys, so its KEYS may hold keys of the
    /// shared tag besides those of one namespace.
    /// </param>
    /// <param name="parts">
    /// The names of the parts under Scripts/Parts that <paramref name="source"/> begins with, in order: code several
    /// scripts share, since a script cannot call another.
    /// </param>
    public RedisScript(string name, string source, bool spansSharedTag = false, ImmutableArray<string> parts = default)
    {
        Name = name;
        SpansSharedTag = spansSharedTag;
        Parts = parts.IsDefault ? [] : parts;
        Source = source.ReplaceLineEndings("\n");
#pragma warning disable CA5350 // Redis names a cached script by the SHA1 of its source; nothing here relies on SHA1 for security.
        _hash = [.. SHA1.HashData(Encoding.UTF8.GetBytes(Source))];
#pragma warning restore CA5350
        Sha1 = Convert.ToHexStringLower(_hash.AsSpan());
    }

    /// <summary>The script's file name under Scripts/, without <c>.lua</c>.</summary>
    public string Name { get; }

    /// <summary>The parts under Scripts/Parts, by file name without <c>.lua</c>, that the source begins with, in order.</summary>
    public ImmutableArray<string> Parts { get; }

    public string Source { get; }

    /// <summary>
    /// Whether the script's KEYS may hold keys of two hash tags: one namespace's and <see cref="RedisKeys.SharedTag"/>.
    /// On a single primary such a call is atomic like any other; on Redis Cluster the two tags are two slots.
    /// </summary>
    public bool SpansSharedTag { get; }

    /// <summary>The SHA1 of <see cref="Source"/> as 40 lowercase hex digits: the name EVALSHA calls the script by.</summary>
    public string Sha1 { get; }

    /// <summary>
    /// Runs the script on the server that owns its keys, in database 0 of <paramref name="database"/>'s multiplexer.
    /// </summary>
    /// <param name="database">Database 0.</param>
    /// <param name="keys">Every key the script touches, all with one hash tag.</param>
    /// <param name="now">The store call's time, in microseconds since the Unix epoch, which the script gets as ARGV[1].</param>
    /// <param name="arguments">The script's other arguments, ARGV[2] on.</param>
    /// <returns>The script's reply.</returns>
    /// <exception cref="ArgumentException">
    /// No key is given, or the keys do not share one hash tag, or, for a script that spans the shared tag, they hold a
    /// tag other than one namespace's and the shared one.
    /// </exception>
    public async Task<RedisResult> EvaluateAsync(IDatabaseAsync database, RedisKey[] keys, long now, params RedisValue[] arguments)
    {
        RequireHashTags(keys);
        var values = new RedisValue[arguments.Length + 1];
        values[0] = now.ToString(CultureInfo.InvariantCulture);
        arguments.CopyTo(values, 1);

        try
        {
            // The client only reads the array, so the immutable hash is passed without a copy; it is never default.
            var hash = ImmutableCollectionsMarshal.AsArray(_hash)!;
            return await database.ScriptEvaluateAsync(hash, keys, values).ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (exception.Message.StartsWith(NoScriptError, StringComparison.Ordinal))
        {
            // The server's script cache was emptied (a restart, a failover or SCRIPT FLUSH). EVAL runs the script and
            // caches it on that server again; NoScriptCache keeps the client from sending SCRIPT LOAD and EVALSHA instead.
            return await database.ScriptEvaluateAsync(Source, keys, values, CommandFlags.NoScriptCache).ConfigureAwait(false);
        }
    }

    // A script's keys must be in one Cluster slot; one hash tag guarantees it on every topology. A spanning script's
    // keys may be in two: one namespace's tag and the shared one.
    private void RequireHashTags(RedisKey[] keys)
    {
        if (keys.Length == 0)
        {
            throw new ArgumentException($"The script {Name} is called with no key; every key a script touches is in its KEYS.", nameof(keys));
        }

        string? namespaceTag = null;
        foreach (var key in keys)
        {
            var tag = RedisKeys.HashTag(((string?)key).AsSpan());
            if (SpansSharedTag && tag.SequenceEqual(RedisKeys.SharedTag))
            {
                continue;
            }

            if (namespaceTag is null)
            {
                namespaceTag = tag.ToString();
            }
            else if (!tag.SequenceEqual(namespaceTag))
            {
                throw new ArgumentException(
                    $"The script {Name} is called with keys of different hash tags ({keys[0]} and {key}); all keys of one call share one" +
                    (SpansSharedTag ? $", besides the shared tag {RedisKeys.SharedTag}." : "."),
                    nameof(keys));
            }
        }
    }
}
