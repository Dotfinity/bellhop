using StackExchange.Redis;

namespace Bellhop.Redis;

/// <summary>
/// Composes the store's key names, as docs/redis-key-layout.md lays them out: the prefix, then the hash tag in braces,
/// then the rest. A namespace's keys carry the namespace as their tag, so all of them hash to one Cluster slot and one
/// script may touch any of them; the store-wide keys carry <see cref="SharedTag"/>.
/// </summary>
/// <remarks>
/// A namespace starts with a letter, so the shared tag, which starts with an underscore, is never a namespace's. The
/// prefix holds no brace, so the first braces of every key are its tag.
/// </remarks>
internal sealed class RedisKeys
{
    /// <summary>The hash tag of the keys that belong to no namespace, without its braces.</summary>
    public const string SharedTag = "_shared";

    private readonly string _namespacePrefix;
    private readonly string _sharedPrefix;

    /// <summary>Composes the keys of a namespace under a prefix; both must already be valid.</summary>
    public RedisKeys(string prefix, string namespaceName)
    {
        _namespacePrefix = $"{prefix}{{{namespaceName}}}:";
        _sharedPrefix = $"{prefix}{{{SharedTag}}}:";
        Store = Shared("store");
        MigrationLock = Shared("migration-lock");
        NamespaceRoute = _namespacePrefix;
    }

    /// <summary>
    /// A name in the namespace's hash slot that is never written: it routes a command without a key, such as TIME, to
    /// the server that runs the namespace's scripts.
    /// </summary>
    public RedisKey NamespaceRoute { get; }
    /// <summary>The store-wide hash whose <c>layout</c> field holds the key-layout version.</summary>
    public RedisKey Store { get; }

    /// <summary>The string a migrating node sets, with NX and an expiry, while it migrates the layout.</summary>
    public RedisKey MigrationLock { get; }

    /// <summary>A key of the namespace: the prefix, the namespace's hash tag, a colon, then <paramref name="rest"/>.</summary>
    public RedisKey Namespace(string rest) => _namespacePrefix + rest;

    /// <summary>A store-wide key: the prefix, the shared hash tag, a colon, then <paramref name="rest"/>.</summary>
    public RedisKey Shared(string rest) => _sharedPrefix + rest;

    /// <summary>
    /// The hash tag Redis Cluster hashes a key by: the text between the first <c>{</c> and the first <c>}</c> after it,
    /// when that text is not empty; otherwise the whole key.
    /// </summary>
    public static string HashTag(string key) => HashTag(key.AsSpan()).ToString();

    /// <summary>As <see cref="HashTag(string)"/>, without allocating.</summary>
    public static ReadOnlySpan<char> HashTag(ReadOnlySpan<char> key)
    {
        var open = key.IndexOf('{');
        if (open >= 0)
        {
            var close = key[(open + 1)..].IndexOf('}');
            if (close > 0)
            {
                return key.Slice(open + 1, close);
            }
        }

        return key;
    }
}
