using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// The test authentication scheme: a request is signed in when it names a user in a header. Its challenge is 401 and
/// its forbid 403, the defaults of an authentication handler.
/// </summary>
internal static class TestAuth
{
    public const string Scheme = "Test";
    public const string UserHeader = "X-Test-User";
    public const string ClaimsHeader = "X-Test-Claims";
    public const string ClaimType = "perm";
    public const string NameClaimTypeHeader = "X-Test-Name-Claim";

    /// <summary>The roles of the signed-in identity, as role claims.</summary>
    public const string RolesHeader = "X-Test-Roles";

    /// <summary>
    /// Roles on an identity that is not authenticated: added beside the signed-in one, as a claims transformation often
    /// adds the application's own roles, or, without a signed-in user, the whole principal.
    /// </summary>
    public const string UnauthenticatedRolesHeader = "X-Test-Unauthenticated-Roles";

    /// <summary>When the ticket the scheme issues expires, in its properties, as a cookie or token scheme sets it.</summary>
    public const string ExpiresHeader = "X-Test-Expires";

    /// <summary>A second scheme, which policies name to judge only the principal it authenticates.</summary>
    public const string StrongScheme = "Strong";
    public const string StrongUserHeader = "X-Strong-User";
    public const string StrongClaimsHeader = "X-Strong-Claims";

    /// <summary>Single-policy dashboards require it.</summary>
    public const string Staff = "staff";

    public const string ViewPolicy = "BellhopView";
    public const string OperatePolicy = "BellhopOperate";
    public const string StaffPolicy = "Staff";

    /// <summary>Passes every request, signed in or not, as a policy on the client's address might.</summary>
    public const string AnyonePolicy = "Anyone";

    public static void Add(IServiceCollection services)
    {
        services.AddAuthentication(Scheme).AddScheme<AuthenticationSchemeOptions, Handler>(Scheme, null);
        services.AddAuthorization(options =>
        {
            options.AddPolicy(StaffPolicy, p => p.RequireClaim(ClaimType, Staff));
            options.AddPolicy(ViewPolicy, p => p.RequireClaim(ClaimType, "view"));
            options.AddPolicy(OperatePolicy, p => p.RequireClaim(ClaimType, "operate"));
            options.AddPolicy(AnyonePolicy, p => p.RequireAssertion(_ => true));
        });
    }

    /// <summary>Adds the strong scheme, which reads its own headers; the default scheme stays <see cref="Scheme"/>.</summary>
    public static void AddStrongScheme(IServiceCollection services) =>
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, Handler>(StrongScheme, null);

    private sealed class Handler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var strong = Scheme.Name == StrongScheme;
            var unauthenticatedRoles = strong ? [] : Roles(UnauthenticatedRolesHeader);
            if (!Request.Headers.TryGetValue(strong ? StrongUserHeader : UserHeader, out var user) || string.IsNullOrEmpty(user))
            {
                // A scheme that hands back a principal no identity of which is authenticated: anonymous, whatever its roles.
                return Task.FromResult(unauthenticatedRoles.Count == 0
                    ? AuthenticateResult.NoResult()
                    : AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(unauthenticatedRoles)), Scheme.Name)));
            }

            var nameType = strong ? ClaimTypes.Name : Request.Headers[NameClaimTypeHeader].ToString() switch
            {
                "" => ClaimTypes.Name,
                "none" => null,
                var type => type,
            };
            var claims = nameType is null ? [] : new List<Claim> { new(nameType, user.ToString()) };
            claims.AddRange(Request.Headers[strong ? StrongClaimsHeader : ClaimsHeader].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(c => new Claim(ClaimType, c)));
            if (!strong)
            {
                claims.AddRange(Roles(RolesHeader));
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            if (unauthenticatedRoles.Count > 0)
            {
                principal.AddIdentity(new ClaimsIdentity(unauthenticatedRoles));
            }
            var properties = new AuthenticationProperties();
            if (!strong && Request.Headers[ExpiresHeader].ToString() is { Length: > 0 } expires)
            {
                properties.ExpiresUtc = DateTimeOffset.Parse(expires, System.Globalization.CultureInfo.InvariantCulture);
            }

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, properties, Scheme.Name)));
        }

        private List<Claim> Roles(string header) =>
            [.. Request.Headers[header].ToString().Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim(ClaimTypes.Role, r))];
    }
}
