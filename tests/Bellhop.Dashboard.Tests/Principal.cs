using System.Security.Claims;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// A caller: anonymous, or a signed-in user with permission claims that the test policies read. It may also be signed
/// in through the second, strong scheme, under its own name and claims.
/// </summary>
internal sealed record Principal(string? Name, params string[] Claims)
{
    public static Principal Anonymous { get; } = new((string?)null);

    public (string Name, string Claim)? Strong { get; init; }

    /// <summary>The claim type the test scheme carries the name in; empty for an identity with no name claim at all.</summary>
    public string NameClaimType { get; init; } = ClaimTypes.Name;

    /// <summary>When the sign-in's ticket expires, as a cookie or token scheme records it; none when null.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }

    public bool IsAuthenticated => Name is not null;

    public bool Has(string claim) => Claims.Contains(claim, StringComparer.Ordinal);

    public Principal WithStrong(string claim, string? name = null) => this with { Strong = (name ?? Name ?? "strong", claim) };

    public void Apply(HttpRequestMessage request)
    {
        if (Name is not null)
        {
            request.Headers.Add(TestAuth.UserHeader, Name);
            request.Headers.Add(TestAuth.ClaimsHeader, string.Join(",", Claims));
            if (ExpiresUtc is { } expires)
            {
                request.Headers.Add(TestAuth.ExpiresHeader, expires.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            }

            if (NameClaimType != ClaimTypes.Name)
            {
                request.Headers.Add(TestAuth.NameClaimTypeHeader, NameClaimType.Length == 0 ? "none" : NameClaimType);
            }
        }

        if (Strong is { } strong)
        {
            request.Headers.Add(TestAuth.StrongUserHeader, strong.Name);
            request.Headers.Add(TestAuth.StrongClaimsHeader, strong.Claim);
        }
    }

    public override string ToString() => Name is null ? "anonymous" : $"{Name}[{string.Join(",", Claims)}]";
}
