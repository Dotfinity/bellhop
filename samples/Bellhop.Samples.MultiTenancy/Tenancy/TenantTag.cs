using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace Bellhop.Samples.MultiTenancy.Tenancy;

/// <summary>The tag that carries a job's tenant: <c>tenant:&lt;id&gt;</c>, such as <c>tenant:acme</c>.</summary>
public static class TenantTag
{
    /// <summary>The start of every tenant tag.</summary>
    public const string Prefix = "tenant:";

    private const int _maxTenantIdLength = 64;

    private static readonly SearchValues<char> _tenantIdCharacters = SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789-");

    /// <summary>
    /// Whether <paramref name="tenantId"/> is a tenant id: 1 to 64 lowercase letters, digits and hyphens, which always
    /// make a valid tag.
    /// </summary>
    /// <param name="tenantId">The id to check.</param>
    /// <returns>True for a tenant id.</returns>
    public static bool IsValidTenantId([NotNullWhen(true)] string? tenantId) =>
        tenantId is { Length: > 0 and <= _maxTenantIdLength } && !tenantId.AsSpan().ContainsAnyExcept(_tenantIdCharacters);

    /// <summary>The tag for a tenant.</summary>
    /// <param name="tenantId">The tenant's id.</param>
    /// <returns>The tag, such as <c>tenant:acme</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is not a tenant id.</exception>
    public static string Format(string tenantId) => IsValidTenantId(tenantId)
        ? Prefix + tenantId
        : throw new ArgumentException("A tenant id is 1 to 64 lowercase letters, digits and hyphens.", nameof(tenantId));

    /// <summary>Reads the tenant from a tag.</summary>
    /// <param name="tag">One of a job's tags.</param>
    /// <param name="tenantId">The tenant's id, when the tag is a tenant tag with a valid id.</param>
    /// <returns>True when the tag is a tenant tag with a valid id.</returns>
    public static bool TryParse(string tag, [NotNullWhen(true)] out string? tenantId)
    {
        ArgumentNullException.ThrowIfNull(tag);

        var candidate = tag.StartsWith(Prefix, StringComparison.Ordinal) ? tag[Prefix.Length..] : null;
        tenantId = IsValidTenantId(candidate) ? candidate : null;
        return tenantId is not null;
    }
}
