using System.Net;
using System.Text;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// Password checks are slow on purpose, so a host's dashboards together run only so many at once, whatever names and addresses they
/// come from: a flood waits for a slot, and one that finds none within the wait is refused with the same 401 and not
/// counted, so others' guesses never lock a user out.
/// </summary>
public sealed class PasswordCheckSlotsTests
{
    private const int _flood = 12;
    private const string _user = "alice";
    private const string _password = "alice's password";

    private static readonly Lazy<string> _hash = new(() => DashboardPasswordHash.Create(_password));

    [Fact]
    [Trait("Req", "REQ-303")]
    public async Task AFloodOfChecks_FromManyNamesAndAddresses_NeverRunsMoreThanTheCapAtOnce()
    {
        var slots = new PasswordCheckSlots(2, TimeSpan.FromMinutes(10));
        var basicAuth = Create(new FakeTimeProvider(), slots);

        var signIns = new Task<BasicAuthSignIn>[_flood];
        using var start = new Barrier(_flood);
        var threads = Enumerable.Range(0, _flood).Select(i => new Thread(() =>
        {
            var context = Context($"nobody{i}", "wrong", $"203.0.113.{i + 1}");
            start.SignalAndWait(TestContext.Current.CancellationToken);
            signIns[i] = basicAuth.SignInAsync(context).AsTask();
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        var results = await Task.WhenAll(signIns);

        basicAuth.ChecksRun.Should().Be(_flood, "each check waited for a slot rather than being refused");
        slots.Peak.Should().BeInRange(1, 2, "no more checks ran at once than the slots allow");
        results.Should().OnlyContain(r => r.User == null);
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public async Task ACheckThatFindsNoSlotWithinTheWait_IsRefused_AndNotCounted()
    {
        var clock = new FakeTimeProvider();
        var wait = TimeSpan.FromSeconds(2);
        var slots = new PasswordCheckSlots(1, wait);
        var basicAuth = Create(clock, slots);
        (await slots.TryEnterAsync(clock)).Should().BeTrue("the test holds the only slot");

        // More refused sign-ins than the limit, each with a different wrong password, from one name and address.
        for (var i = 0; i < 6; i++)
        {
            var pending = basicAuth.SignInAsync(Context(_user, $"wrong {i}", "203.0.113.7")).AsTask();
            pending.IsCompleted.Should().BeFalse("a check waits for a slot");
            clock.Advance(wait);
            var refused = await pending;
            refused.User.Should().BeNull();
            refused.Refusal.Should().Contain("as many passwords as it checks at once");
        }

        basicAuth.ChecksRun.Should().Be(0);
        slots.Exit();

        var signIn = await basicAuth.SignInAsync(Context(_user, _password, "203.0.113.7"));
        signIn.User.Should().NotBeNull("sign-ins refused for want of a slot count against neither the name nor the address");
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public async Task TwoDashboardsOfOneHost_ShareTheSlots_AndTogetherNeverRunMoreThanTheCap()
    {
        BellhopDashboardConventionBuilder? first = null;
        BellhopDashboardConventionBuilder? second = null;
        await using var app = TestApp.Create("Production", a =>
        {
            first = a.MapBellhopDashboard("/jobs").RequireBasicAuth();
            second = a.MapBellhopDashboard("/admin/jobs").RequireBasicAuth();
            return second;
        });

        var slots = first!.Dashboard.CheckSlots;
        second!.Dashboard.CheckSlots.Should().BeSameAs(slots, "the cap is the host's, whatever the number of dashboards");

        // Each dashboard's sign-in with the slots its mapping holds, flooded from distinct names and addresses at once.
        var clock = new FakeTimeProvider();
        var dashboards = new[] { Create(clock, first.Dashboard.CheckSlots), Create(clock, second.Dashboard.CheckSlots) };
        var flood = 2 * Environment.ProcessorCount + 2;
        var signIns = new Task<BasicAuthSignIn>[flood];
        using var start = new Barrier(flood);
        var threads = Enumerable.Range(0, flood).Select(i => new Thread(() =>
        {
            var context = Context($"nobody{i}", "wrong", $"203.0.{i / 250}.{i % 250 + 1}");
            start.SignalAndWait(TestContext.Current.CancellationToken);
            signIns[i] = dashboards[i % 2].SignInAsync(context).AsTask();
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        await Task.WhenAll(signIns);

        slots.Peak.Should().BeLessThanOrEqualTo(Environment.ProcessorCount, "both dashboards' checks take the host's slots");
    }

    private static DashboardBasicAuth Create(TimeProvider clock, PasswordCheckSlots slots)
    {
        var options = new DashboardBasicAuthOptions();
        options.Users.Add(new DashboardBasicAuthUser { Name = _user, PasswordHash = _hash.Value, Permission = DashboardPermission.Operate });
        return DashboardBasicAuth.Create(options, "/jobs", clock, NullLogger.Instance, slots);
    }

    private static DefaultHttpContext Context(string name, string password, string address)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        context.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{name}:{password}"));
        return context;
    }
}
