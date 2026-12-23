using System.Collections.Concurrent;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose revoke ignores the state, as an update by name alone does: it marks the named key revoked whatever state
/// it is in, an expired one included, and answers revoked whenever the key exists, so a second revocation, or one that
/// races the mark of an expiry, answers revoked too.
/// </summary>
internal sealed class StatelessRevokeStore(IJobStore inner) : ForwardingJobStore(inner)
{
    // The keys the inner store kept revoked or expired that this store overwrote: their reads show them revoked.
    private readonly ConcurrentDictionary<string, bool> _overwritten = new(StringComparer.Ordinal);

    public override async Task<ApiKeyRevocationOutcome> RevokeApiKeyAsync(string name, CancellationToken ct)
    {
        var outcome = await base.RevokeApiKeyAsync(name, ct);
        if (outcome != ApiKeyRevocationOutcome.NotActive)
        {
            return outcome;
        }

        _overwritten[name] = true;
        return ApiKeyRevocationOutcome.Revoked;
    }

    public override async Task<ApiKeyInfo?> FindApiKeyAsync(string keyHash, CancellationToken ct) =>
        await base.FindApiKeyAsync(keyHash, ct) is { } key ? AsWritten(key) : null;

    public override async Task<IReadOnlyList<ApiKeyInfo>> GetApiKeyPageAsync(string dashboard, string? after, int maxCount, CancellationToken ct) =>
        [.. (await base.GetApiKeyPageAsync(dashboard, after, maxCount, ct)).Select(AsWritten)];

    private ApiKeyInfo AsWritten(ApiKeyInfo key) => !_overwritten.ContainsKey(key.Name) ? key : new()
    {
        Name = key.Name,
        Scope = key.Scope,
        KeyHash = key.KeyHash,
        CreatedBy = key.CreatedBy,
        Dashboard = key.Dashboard,
        CreatedAt = key.CreatedAt,
        ExpiresAt = key.ExpiresAt,
        State = ApiKeyState.Revoked,
    };
}
