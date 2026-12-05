using System.Security.Claims;
using Bellhop.Dashboard.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// The mapping from configured roles and claims to the principals that hold them, judged by ASP.NET Core's own
/// authorization service, as the dashboard judges them.
/// </summary>
public sealed class DashboardGrantTests
{
    [Theory]
    [InlineData("Admins", true)]
    [InlineData("Ops", true)]
    [InlineData("admins", false)]
    [InlineData("Admins,Ops", true)]
    [InlineData("Support", false)]
    [InlineData("", false)]
    [Trait("Req", "REQ-306")]
    public async Task ARoleGrant_IsHeldInAnyOfItsRoles_MatchedCaseSensitively(string roles, bool holds)
    {
        var grant = DashboardGrant.ForRoles(DashboardPermission.Operate, ["Admins", "Ops"]);
        var principal = Authenticated([.. roles.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim(ClaimTypes.Role, r))]);

        (await HoldsAsync(grant, principal)).Should().Be(holds);
    }

    [Theory]
    [InlineData("scope", "jobs.operate", true)]
    [InlineData("SCOPE", "jobs.operate", true)]
    [InlineData("scope", "jobs.admin", true)]
    [InlineData("scope", "JOBS.OPERATE", false)]
    [InlineData("scope", "jobs", false)]
    [InlineData("role", "jobs.operate", false)]
    [Trait("Req", "REQ-306")]
    public async Task AClaimGrant_IsHeldWithTheTypeInAnyCase_AndOneOfItsValues_MatchedCaseSensitively(string type, string value, bool holds)
    {
        var grant = DashboardGrant.ForClaim(DashboardPermission.View, "scope", ["jobs.operate", "jobs.admin"]);

        (await HoldsAsync(grant, Authenticated(new Claim(type, value)))).Should().Be(holds);
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    public async Task AClaimGrantWithNoValues_IsHeldWithAnyValueOfTheType()
    {
        var grant = DashboardGrant.ForClaim(DashboardPermission.View, "scope", []);

        (await HoldsAsync(grant, Authenticated(new Claim("scope", "anything")))).Should().BeTrue();
        (await HoldsAsync(grant, Authenticated(new Claim("other", "anything")))).Should().BeFalse();
        grant.Holder.Should().Be("claim scope");
    }

    [Fact]
    [Trait("Req", "REQ-306")]
    public void AGrant_KeepsItsLevel_AndNamesWhoHoldsIt()
    {
        var roles = DashboardGrant.ForRoles(DashboardPermission.Operate, ["Admins", "Ops"]);
        var claim = DashboardGrant.ForClaim(DashboardPermission.View, "scope", ["jobs.operate", "jobs.admin"]);

        roles.Level.Should().Be(DashboardPermission.Operate);
        roles.Holder.Should().Be("role Admins or Ops");
        claim.Level.Should().Be(DashboardPermission.View);
        claim.Holder.Should().Be("claim scope with the value jobs.operate or jobs.admin");
    }

    private static ClaimsPrincipal Authenticated(params Claim[] claims) => new(new ClaimsIdentity(claims, "Test"));

    private static async Task<bool> HoldsAsync(DashboardGrant grant, ClaimsPrincipal principal)
    {
        await using var services = new ServiceCollection().AddLogging().AddAuthorization().BuildServiceProvider();
        var authorization = services.GetRequiredService<IAuthorizationService>();
        return (await authorization.AuthorizeAsync(principal, resource: null, grant.Policy)).Succeeded;
    }
}
