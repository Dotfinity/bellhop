using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace AcceptanceM2;

/// <summary>
/// Signs in a request that carries <c>Authorization: Bearer &lt;token&gt;</c> as a user in the Admins role, where the
/// token is M2:AdminToken, which the harness sets to a random value for each cluster. Without one nobody is signed in.
/// </summary>
public sealed class AdminTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AcceptanceAdminToken";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? authorization = Request.Headers.Authorization;
        if (authorization is null)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var token = configuration["M2:AdminToken"];
        if (string.IsNullOrEmpty(token)
            || !authorization.StartsWith("Bearer ", StringComparison.Ordinal)
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(authorization["Bearer ".Length..]), Encoding.UTF8.GetBytes(token)))
        {
            return Task.FromResult(AuthenticateResult.Fail("The bearer token is not the run's admin token."));
        }

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "acceptance-admin"), new Claim(ClaimTypes.Role, "Admins")], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
