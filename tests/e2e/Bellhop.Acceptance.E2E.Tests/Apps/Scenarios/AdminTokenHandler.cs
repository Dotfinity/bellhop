using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace AcceptanceScenarios;

/// <summary>
/// Signs in a request that carries <c>Authorization: Bearer &lt;token&gt;</c> as a user in the role the token stands
/// for: Scenario:AdminToken for Admins, Scenario:OperatorToken for Operators and Scenario:ViewerToken for Viewers, each
/// set by the harness to a random value for each cluster. A request without a bearer token signs in nobody, so another
/// scheme, such as the dashboard's basic authentication, can judge it.
/// </summary>
public sealed class AdminTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AcceptanceAdminToken";

    private const string _bearer = "Bearer ";

    private static readonly (string Setting, string Role, string Name)[] _tokens =
    [
        ("Scenario:AdminToken", "Admins", "acceptance-admin"),
        ("Scenario:OperatorToken", "Operators", "acceptance-operator"),
        ("Scenario:ViewerToken", "Viewers", "acceptance-viewer"),
    ];

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? authorization = Request.Headers.Authorization;
        if (authorization is null || !authorization.StartsWith(_bearer, StringComparison.Ordinal))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var presented = Encoding.UTF8.GetBytes(authorization[_bearer.Length..]);
        foreach (var (setting, role, name) in _tokens)
        {
            var token = configuration[setting];
            if (!string.IsNullOrEmpty(token) && CryptographicOperations.FixedTimeEquals(presented, Encoding.UTF8.GetBytes(token)))
            {
                var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, role)], SchemeName);
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
            }
        }

        return Task.FromResult(AuthenticateResult.Fail("The bearer token is none of the run's tokens."));
    }
}
