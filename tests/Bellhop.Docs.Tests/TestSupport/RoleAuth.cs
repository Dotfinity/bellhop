using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Docs.Tests.TestSupport;

/// <summary>
/// Stands for an application's own authentication, as the docs' applications leave it to the application: a request
/// is signed in when it names a user in a header, in the roles another header lists. Its challenge is 401 and its
/// forbid 403, the defaults of an authentication handler.
/// </summary>
internal static class RoleAuth
{
    public const string Scheme = "Roles";
    public const string UserHeader = "X-Test-User";
    public const string RolesHeader = "X-Test-Roles";

    /// <summary>Adds the scheme as the default one.</summary>
    public static void Add(IServiceCollection services) =>
        services.AddAuthentication(Scheme).AddScheme<AuthenticationSchemeOptions, Handler>(Scheme, null);

    /// <summary>Signs the request in as <paramref name="user"/> in <paramref name="roles"/>; a null user leaves it anonymous.</summary>
    public static void SignIn(HttpRequestMessage request, string? user, params string[] roles)
    {
        if (user is not null)
        {
            request.Headers.Add(UserHeader, user);
            request.Headers.Add(RolesHeader, string.Join(",", roles));
        }
    }

    private sealed class Handler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(UserHeader, out var user) || string.IsNullOrEmpty(user))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var claims = new List<Claim> { new(ClaimTypes.Name, user.ToString()) };
            claims.AddRange(Request.Headers[RolesHeader].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(role => new Claim(ClaimTypes.Role, role)));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
