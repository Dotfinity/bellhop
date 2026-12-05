using System.Security.Claims;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// A caller: anonymous, or a signed-in user with permission claims that the test policies read and roles. It may also
/// be signed in through the second, strong scheme, under its own name and claims, and carry roles on an identity that is
/// not authenticated.
/// </summary>
internal sealed record Principal(string? Name, params string[] Claims)
{
    public static Principal Anonymous { get; } = new((string?)null);

    public (string Name, string Claim)? Strong { get; init; }

    /// <summary>The signed-in identity's roles.</summary>
    public string[] Roles { get; init; } = [];

    /// <summary>Roles on an identity that is not authenticated: beside the signed-in one, or the whole principal when anonymous.</summary>
    public string[] UnauthenticatedRoles { get; init; } = [];

    /// <summary>The claim type the test scheme carries the name in; empty for an identity with no name claim at all.</summary>
    public string NameClaimType { get; init; } = ClaimTypes.Name;

    /// <summary>When the sign-in's ticket expires, as a cookie or token scheme records it; none when null.</summary>
    public DateTimeOffset? ExpiresUtc { get; init; }

    public bool IsAuthenticated => Name is not null;

    public bool Has(string claim) => Claims.Contains(claim, StringComparer.Ordinal);

    /// <summary>Whether any identity of the principal is in the role, as ClaimsPrincipal.IsInRole decides it: case-sensitive.</summary>
    public bool IsInRole(string role) => Roles.Contains(role, StringComparer.Ordinal) || UnauthenticatedRoles.Contains(role, StringComparer.Ordinal);

    public Principal WithStrong(string claim, string? name = null) => this with { Strong = (name ?? Name ?? "strong", claim) };

    public void Apply(HttpRequestMessage request)
    {
        if (Name is not null)
        {
            request.Headers.Add(TestAuth.UserHeader, Name);
            request.Headers.Add(TestAuth.ClaimsHeader, string.Join(",", Claims));
            if (Roles.Length > 0)
            {
                request.Headers.Add(TestAuth.RolesHeader, string.Join(",", Roles));
            }

            if (ExpiresUtc is { } expires)
            {
                request.Headers.Add(TestAuth.ExpiresHeader, expires.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            }

            if (NameClaimType != ClaimTypes.Name)
            {
                request.Headers.Add(TestAuth.NameClaimTypeHeader, NameClaimType.Length == 0 ? "none" : NameClaimType);
            }
        }

        if (UnauthenticatedRoles.Length > 0)
        {
            request.Headers.Add(TestAuth.UnauthenticatedRolesHeader, string.Join(",", UnauthenticatedRoles));
        }

        if (Strong is { } strong)
        {
            request.Headers.Add(TestAuth.StrongUserHeader, strong.Name);
            request.Headers.Add(TestAuth.StrongClaimsHeader, strong.Claim);
        }
    }

    public override string ToString() =>
        (Name is null ? "anonymous" : $"{Name}[{string.Join(",", Claims)}]")
        + (Roles.Length > 0 ? $" roles[{string.Join(",", Roles)}]" : "")
        + (UnauthenticatedRoles.Length > 0 ? $" unauthenticated roles[{string.Join(",", UnauthenticatedRoles)}]" : "");
}
