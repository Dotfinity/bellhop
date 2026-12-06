using Bellhop.Redis.Scripts;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

// The namespace's dashboard API keys: one hash of records by key hash, one of names, and the Active keys that expire.
internal sealed partial class RedisJobStore
{
    // A record starts with its state, the decimal value of ApiKeyState, which the scripts read and replace there.
    private const string _activeRecordState = "0";

    // State, scope, creation, expiry, name, dashboard and creator. The dashboard's path may hold colons, so it is kept
    // percent-encoded (RFC 3986), which holds none; the creator comes last, as it may hold colons too.
    private const int _apiKeyRecordParts = 7;

    /// <inheritdoc/>
    /// <remarks>
    /// One script checks the namespace's names hash and records hash and writes both, the name's place among the names in
    /// byte order, of the namespace and of the key's dashboard, and the key's place among the expiring keys when it has an
    /// expiry, in one step. The times are the calling node's, kept as whole microseconds.
    /// </remarks>
    public async Task<bool> CreateApiKeyAsync(NewApiKey key, CancellationToken ct)
    {
        NewApiKey.Validate(key, nameof(key));
        ct.ThrowIfCancellationRequested();

        var expires = key.ExpiresAt is { } expiresAt ? RedisText.Integer(RedisText.Microseconds(expiresAt)) : "";
        var record = string.Join(
            ':',
            _activeRecordState,
            RedisText.Integer((long)key.Scope),
            RedisText.Integer(RedisText.Microseconds(key.CreatedAt)),
            expires,
            key.Name,
            Uri.EscapeDataString(key.Dashboard),
            key.CreatedBy);
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var reply = await RedisScripts.CreateApiKey.EvaluateAsync(
            database, [_keys.ApiKeys, _keys.ApiKeyNames, _keys.ExpiringApiKeys, _keys.ApiKeysOfDashboard(key.Dashboard)], now, key.KeyHash, key.Name, record, expires).ConfigureAwait(false);
        return (long)reply == 1;
    }

    /// <inheritdoc/>
    /// <remarks>One HGET of the records hash, whose fields are the key hashes, so the match is exact.</remarks>
    public async Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct)
    {
        NewApiKey.RequireKeyHash(keyHash, nameof(keyHash));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var record = await database.HashGetAsync(_keys.ApiKeys, keyHash).ConfigureAwait(false);
        return record.IsNull ? null : ApiKeyOf(keyHash, (string)record!);
    }

    /// <inheritdoc/>
    /// <remarks>One HGETALL of the records hash, which is one consistent state; the names are ordered here.</remarks>
    public async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeysAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var records = await database.HashGetAllAsync(_keys.ApiKeys).ConfigureAwait(false);
        return [.. records.Select(r => ApiKeyOf((string)r.Name!, (string)r.Value!)).OrderBy(k => k.Name, StringComparer.Ordinal)];
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The names come from the dashboard's key names in byte order, a page at a time by the page-names script, then the
    /// keys' hashes from the names hash and their records from the records hash, an HMGET each. Key names are ASCII, so
    /// byte order is ordinal order. A key created by a build of the layout before the dashboard's set is not in it.
    /// </remarks>
    public async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct)
    {
        StorePages.ValidateApiKeyPage(dashboard, after, maxCount);
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        return await PageByNameAsync(
            database, now, _keys.ApiKeysOfDashboard(dashboard), after, maxCount, names => ReadApiKeysAsync(database, names), ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>An HGET of the names hash for the key's hash, then one of the records hash.</remarks>
    public async Task<ApiKeyInfo?> FindApiKeyByNameAsync(string name, CancellationToken ct)
    {
        NewApiKey.RequireName(name, nameof(name));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        return (await ReadApiKeysAsync(database, [name]).ConfigureAwait(false)).SingleOrDefault();
    }

    /// <summary>The keys named, in the order given, but one whose hash or record is not stored.</summary>
    private async Task<IReadOnlyList<ApiKeyInfo>> ReadApiKeysAsync(IDatabaseAsync database, IReadOnlyList<string> names)
    {
        var hashes = await database.HashGetAsync(_keys.ApiKeyNames, [.. names.Select(static n => (RedisValue)n)]).ConfigureAwait(false);
        var stored = hashes.Where(static h => !h.IsNull).ToArray();
        if (stored.Length == 0)
        {
            return [];
        }

        var records = await database.HashGetAsync(_keys.ApiKeys, stored).ConfigureAwait(false);
        var keys = new List<ApiKeyInfo>(stored.Length);
        for (var i = 0; i < stored.Length; i++)
        {
            if (!records[i].IsNull)
            {
                keys.Add(ApiKeyOf((string)stored[i]!, (string)records[i]!));
            }
        }

        return keys;
    }

    /// <inheritdoc/>
    public async Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct)
    {
        NewApiKey.RequireName(name, nameof(name));
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var reply = await RedisScripts.RevokeApiKey.EvaluateAsync(
            database, [_keys.ApiKeys, _keys.ApiKeyNames, _keys.ExpiringApiKeys], now, name).ConfigureAwait(false);
        return (string?)reply switch
        {
            "revoked" => ApiKeyRevocationOutcome.Revoked,
            "not-active" => ApiKeyRevocationOutcome.NotActive,
            "not-found" => ApiKeyRevocationOutcome.NotFound,
            var other => throw new InvalidOperationException($"The revoke-api-key script answered \"{other}\", which is no revocation's outcome."),
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One script reads the expiring keys up to <paramref name="now"/>, kept as whole microseconds, from the sorted set
    /// of Active keys that expire, so it never reads a key that never expires or was revoked.
    /// </remarks>
    public async Task<int> ExpireApiKeysAsync(DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var time = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        var reply = await RedisScripts.ExpireApiKeys.EvaluateAsync(
            database, [_keys.ApiKeys, _keys.ExpiringApiKeys], time, RedisText.Integer(RedisText.Microseconds(now))).ConfigureAwait(false);
        return (int)(long)reply;
    }

    /// <summary>A key's record as the records hash holds it, under its key hash.</summary>
    /// <exception cref="FormatException">The record is not in the layout's form; the message quotes neither it nor the hash.</exception>
    private ApiKeyInfo ApiKeyOf(string keyHash, string record)
    {
        var parts = record.Split(':', _apiKeyRecordParts);
        var state = parts.Length == _apiKeyRecordParts ? (ApiKeyState)RedisText.ParseInteger(parts[0]) : (ApiKeyState)(-1);
        var scope = parts.Length == _apiKeyRecordParts ? (ApiKeyScope)RedisText.ParseInteger(parts[1]) : (ApiKeyScope)(-1);
        if (!Enum.IsDefined(state) || !Enum.IsDefined(scope))
        {
            throw new FormatException(
                $"A record in the Redis hash {_keys.ApiKeys} is not a dashboard API key's record as docs/redis-key-layout.md lays it out.");
        }

        return new ApiKeyInfo
        {
            Name = parts[4],
            Scope = scope,
            KeyHash = keyHash,
            Dashboard = Uri.UnescapeDataString(parts[5]),
            CreatedBy = parts[6],
            CreatedAt = RedisText.Time(RedisText.ParseInteger(parts[2])),
            ExpiresAt = parts[3].Length == 0 ? null : RedisText.Time(RedisText.ParseInteger(parts[3])),
            State = state,
        };
    }
}
