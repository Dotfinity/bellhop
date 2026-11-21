using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Bellhop.Docs.GettingStarted.Acceptance;

/// <summary>
/// Signs in a request that carries <c>Authorization: Bearer &lt;token&gt;</c> as a user in the Admins role, where the
/// token is <see cref="TokenKey"/>, which the harness sets to a random value for each run. Without a configured token
/// nobody is signed in.
/// </summary>
public sealed class AdminTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AcceptanceAdminToken";

    public const string TokenKey = "Acceptance:AdminToken";

    public static bool Matches(IConfiguration configuration, string? authorization)
    {
        var token = configuration[TokenKey];
        if (string.IsNullOrEmpty(token) || authorization is null || !authorization.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(authorization["Bearer ".Length..]), Encoding.UTF8.GetBytes(token));
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? authorization = Request.Headers.Authorization;
        if (authorization is null)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (!Matches(configuration, authorization))
        {
            return Task.FromResult(AuthenticateResult.Fail("The bearer token is not the run's admin token."));
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "acceptance-admin"), new Claim(ClaimTypes.Role, "Admins")], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
