using System.Net;
using System.Text;
using Bellhop.Dashboard.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// The lockout's settings, their defaults and what they do to the sign-in on a fake clock: MaxFailedLogins failures
/// within LoginLockoutWindow lock a user out, even with the right password, until the window has passed since the last
/// of them; 5 within 15 minutes unless configured otherwise.
/// </summary>
public sealed class DashboardBasicAuthOptionsTests
{
    private const string _address = "203.0.113.7";
    private const string _otherAddress = "198.51.100.9";

    private static readonly DateTimeOffset _t0 = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(_t0);

    public static TheoryData<int?, int> Limits => new() { { null, 5 }, { 3, 3 } };

    public static TheoryData<int?, int> Windows => new() { { null, 15 }, { 5, 5 } };

    [Fact]
    [Trait("Req", "REQ-335")]
    [Trait("Req", "REQ-336")]
    public void Defaults_AreFiveFailuresWithinFifteenMinutes_AndNoUsers()
    {
        var options = new DashboardBasicAuthOptions();

        options.MaxFailedLogins.Should().Be(5);
        options.LoginLockoutWindow.Should().Be(TimeSpan.FromMinutes(15));
        options.Users.Should().BeEmpty();
        DashboardBasicAuthOptions.SectionName.Should().Be("Bellhop:Dashboard:BasicAuth");
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public void AUsersPermission_DefaultsToView()
    {
        new DashboardBasicAuthUser().Permission.Should().Be(DashboardPermission.View, "a user configured without one cannot operate");
    }

    [Theory]
    [MemberData(nameof(Limits))]
    [Trait("Req", "REQ-335")]
    [Trait("Req", "REQ-304")]
    public async Task AUserWhoFailsOneLessThanTheLimit_StillSignsIn_AndAtTheLimit_IsRefusedFromAnyAddress(int? configured, int limit)
    {
        var basicAuth = Create(o =>
        {
            if (configured is { } max)
            {
                o.MaxFailedLogins = max;
            }
        });
        for (var i = 0; i < limit - 1; i++)
        {
            (await SignInAsync(basicAuth, BasicAuthUser.WrongPassword)).User.Should().BeNull();
            _clock.Advance(TimeSpan.FromSeconds(10));
        }

        (await SignInAsync(basicAuth, BasicAuthUser.Alice.Password)).User.Should().NotBeNull("{0} failures are fewer than {1}", limit - 1, limit);

        (await SignInAsync(basicAuth, BasicAuthUser.WrongPassword)).User.Should().BeNull();

        var locked = await SignInAsync(basicAuth, BasicAuthUser.Alice.Password);
        locked.User.Should().BeNull("the user failed {0} times within the window", limit);
        locked.Refusal.Should().Contain("locked");
        (await SignInAsync(basicAuth, BasicAuthUser.Alice.Password, _otherAddress)).User.Should().BeNull("the user is locked out from every address");
    }

    [Theory]
    [MemberData(nameof(Windows))]
    [Trait("Req", "REQ-336")]
    [Trait("Req", "REQ-304")]
    public async Task FiveFailuresWithinAMinute_RefuseTheRightPassword_UntilMoreThanTheWindowHasPassedSinceTheFifth(int? configured, int minutes)
    {
        var window = TimeSpan.FromMinutes(minutes);
        var basicAuth = Create(o =>
        {
            if (configured is { } m)
            {
                o.LoginLockoutWindow = TimeSpan.FromMinutes(m);
            }
        });
        for (var i = 0; i < 5; i++)
        {
            if (i > 0)
            {
                _clock.Advance(TimeSpan.FromSeconds(12));
            }

            (await SignInAsync(basicAuth, BasicAuthUser.WrongPassword)).User.Should().BeNull();
        }

        var fifth = _clock.GetUtcNow();

        _clock.SetUtcNow(_t0 + window - TimeSpan.FromSeconds(1));
        (await SignInAsync(basicAuth, BasicAuthUser.Alice.Password)).User.Should().BeNull("less than {0} has passed since the first failure", window);

        _clock.SetUtcNow(fifth + window + TimeSpan.FromSeconds(1));
        (await SignInAsync(basicAuth, BasicAuthUser.Alice.Password)).User.Should().NotBeNull("more than {0} has passed since the fifth failure", window);
    }

    [Fact]
    [Trait("Req", "REQ-336")]
    [Trait("Req", "REQ-304")]
    public async Task FourFailures_ThenMoreThanTheWindow_ThenOneMore_TheRightPasswordSignsIn()
    {
        var basicAuth = Create();
        for (var i = 0; i < 4; i++)
        {
            (await SignInAsync(basicAuth, BasicAuthUser.WrongPassword)).User.Should().BeNull();
        }

        _clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        (await SignInAsync(basicAuth, BasicAuthUser.WrongPassword)).User.Should().BeNull();

        (await SignInAsync(basicAuth, BasicAuthUser.Alice.Password)).User.Should().NotBeNull("the four earlier failures are out of the window");
    }

    private DashboardBasicAuth Create(Action<DashboardBasicAuthOptions>? change = null)
    {
        var options = new DashboardBasicAuthOptions();
        options.Users.Add(BasicAuthUser.Alice.Configured);
        change?.Invoke(options);
        return DashboardBasicAuth.Create(options, "/jobs", _clock, NullLogger.Instance);
    }

    private static async Task<BasicAuthSignIn> SignInAsync(DashboardBasicAuth basicAuth, string password, string address = _address)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        context.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{BasicAuthUser.Alice.Name}:{password}"));
        return await basicAuth.SignInAsync(context);
    }
}
