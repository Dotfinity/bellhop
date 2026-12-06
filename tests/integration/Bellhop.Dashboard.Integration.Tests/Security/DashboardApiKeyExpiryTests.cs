using System.Net;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// A key past its expiry: refused from that instant, whether or not it is marked yet, then marked and listed as expired
/// when the list is read; a revoked key stays revoked, and a key that never expires is never marked.
/// </summary>
public sealed class DashboardApiKeyExpiryTests
{
    private static readonly DateTimeOffset _start = OverviewApp.Start;

    [Fact]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "INV-308")]
    public async Task PastItsExpiry_AKeyIs401AtOnce_BeforeItIsMarked_ThenTheListShowsItExpired()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var key = await app.CreateKeyAsync("hourly", "operate", ApiKeyApp.Text(_start.AddHours(1)));
        app.Clock.Advance(TimeSpan.FromMinutes(59));
        (await app.PostAsync(Probes.OperateRoute, "{}", key: key)).Status.Should().Be(HttpStatusCode.NoContent);

        app.Clock.Advance(TimeSpan.FromMinutes(1));

        (await app.PostAsync(Probes.OperateRoute, "{}", key: key)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await app.GetAsync("/api/overview", key: key)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await app.StoredAsync()).Single().State.Should().Be(ApiKeyState.Active, "refused before anything marked it");
        (await app.ListedStateAsync("hourly")).Should().Be("expired");
        (await app.StoredAsync()).Single().State.Should().Be(ApiKeyState.Expired, "reading the list marked it");
        (await app.GetAsync("/api/overview", key: key)).Status.Should().Be(HttpStatusCode.Unauthorized);
        (await app.App.WrittenAsync()).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "REQ-338")]
    public async Task AKeyRevokedBeforeItsExpiry_StaysRevokedAfterIt()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var key = await app.CreateKeyAsync("short", "view", ApiKeyApp.Text(_start.AddDays(1)));
        (await app.RevokeAsync("short")).Should().BeTrue();

        app.Clock.Advance(TimeSpan.FromDays(2));

        (await app.ListedStateAsync("short")).Should().Be("revoked");
        (await app.Memory.ExpireApiKeysAsync(app.Clock.GetUtcNow(), TestContext.Current.CancellationToken)).Should().Be(0);
        (await app.StoredAsync()).Single().State.Should().Be(ApiKeyState.Revoked);
        (await app.GetAsync("/api/access", key: key)).Status.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    [Trait("Req", "SCN-307")]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "INV-308")]
    public async Task Scn307_AKeyCreatedWithAOneDayExpiry_TheCliCallingTwoDaysLater_Is401()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var k = await app.CreateKeyAsync("olga-cli", "operate", ApiKeyApp.Text(_start.AddDays(1)));

        app.Clock.Advance(TimeSpan.FromDays(2));
        var (status, body) = await app.GetAsync("/api/jobs", key: k);

        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.Unauthorized, MappedDashboard.ApiKeyNotValid));
        (await app.ListedStateAsync("olga-cli")).Should().Be("expired");
        (await app.GetAsync("/api/jobs", key: k)).Status.Should().Be(HttpStatusCode.Unauthorized, "and once it is marked");
    }

    [Fact]
    [Trait("Req", "REQ-339")]
    public async Task TheList_MarksOnlyActiveKeysPastTheirExpiry_AtTheInstantTheyExpire()
    {
        await using var app = await ApiKeyApp.StartAsync();
        await app.CreateKeyAsync("at-noon", "view", ApiKeyApp.Text(_start.AddHours(3)));
        await app.CreateKeyAsync("a-tick-later", "view", ApiKeyApp.Text(_start.AddHours(3).AddTicks(1)));
        await app.CreateKeyAsync("never", "view", DashboardApiKeys.NeverExpires);
        await app.CreateKeyAsync("default", "view");

        app.Clock.Advance(TimeSpan.FromHours(3));

        (await app.ListAsync()).Select(k => (k.GetProperty("name").GetString(), k.GetProperty("state").GetString())).Should().Equal(
            ("a-tick-later", "active"), ("at-noon", "expired"), ("default", "active"), ("never", "active"));
    }
}
