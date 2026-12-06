using System.Net;
using System.Text;
using Bellhop.Dashboard.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// A password check is slow on purpose, so parallel sign-ins could all find a name or an address unlocked before any of
/// them fails. Each check is reserved against the limit before it starts: however many different wrong passwords arrive
/// at once, at most MaxFailedLogins of them are checked, and the rest are refused without one. Sign-ins with the same
/// name and password at once share one check, so a browser's burst of requests is never turned away for want of a slot.
/// </summary>
public sealed class BasicAuthConcurrentSignInTests
{
    // More than the limit, and more than the limit's worth of threads start together on any machine that runs the suite.
    private const int _parallel = 12;
    private const int _maxFailedLogins = 5;
    private const string _user = "alice";
    private const string _password = "alice's password";

    private static readonly Lazy<string> _hash = new(() => DashboardPasswordHash.Create(_password));

    [Fact]
    [Trait("Req", "REQ-304")]
    public async Task ManyWrongSignInsAtOnce_ForOneUser_FromOneAddress_CheckAtMostMaxFailedLogins()
    {
        var signIns = await SignInAtOnceAsync(Create(new FakeTimeProvider()), i => (_user, $"wrong {i}", IPAddress.Parse("203.0.113.7")));

        Checked(signIns).Should().BeLessThanOrEqualTo(_maxFailedLogins, "only the reserved sign-ins reach the password check");
        signIns.Should().HaveCount(_parallel).And.OnlyContain(s => s.User == null, "no wrong password signs in");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public async Task ManyWrongSignInsAtOnce_ForOneUser_FromManyAddresses_CheckAtMostMaxFailedLogins()
    {
        var signIns = await SignInAtOnceAsync(Create(new FakeTimeProvider()), i => (_user, $"wrong {i}", IPAddress.Parse($"203.0.113.{i + 1}")));

        Checked(signIns).Should().BeLessThanOrEqualTo(_maxFailedLogins, "the user name's reservations bound the checks");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public async Task ManyWrongSignInsAtOnce_ForManyNames_FromOneAddress_CheckAtMostMaxFailedLogins()
    {
        var signIns = await SignInAtOnceAsync(Create(new FakeTimeProvider()), i => ($"nobody{i}", "wrong", IPAddress.Parse("203.0.113.7")));

        Checked(signIns).Should().BeLessThanOrEqualTo(_maxFailedLogins, "the address's reservations bound the checks");
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-304")]
    public async Task ABurstOfRightSignInsAtOnce_AfterTheVerificationLapsed_AllSignIn_WithOneCheck()
    {
        var clock = new FakeTimeProvider();
        var basicAuth = Create(clock);
        (await SignInAtOnceAsync(basicAuth, _ => (_user, _password, IPAddress.Parse("203.0.113.7")), parallel: 1))
            .Should().ContainSingle().Which.User.Should().NotBeNull();
        clock.Advance(DashboardBasicAuth.VerificationLifetime);
        var before = basicAuth.ChecksRun;

        var signIns = await SignInAtOnceAsync(basicAuth, _ => (_user, _password, IPAddress.Parse("203.0.113.7")));

        signIns.Should().OnlyContain(s => s.User != null && s.User.Name == _user, "a burst with the right password takes no slot of its own");
        (basicAuth.ChecksRun - before).Should().Be(1, "identical sign-ins at once share one check");
    }

    // The sign-ins whose own password check ran and found it wrong, by the Debug reason each refusal gives.
    private static int Checked(IReadOnlyList<BasicAuthSignIn> signIns) =>
        signIns.Count(s => s.Refusal is "the request's user name is no user's" || s.Refusal == $"the password of the user \"{_user}\" is wrong");

    private static DashboardBasicAuth Create(TimeProvider clock)
    {
        var options = new DashboardBasicAuthOptions { MaxFailedLogins = _maxFailedLogins };
        options.Users.Add(new DashboardBasicAuthUser { Name = _user, PasswordHash = _hash.Value, Permission = DashboardPermission.Operate });
        return DashboardBasicAuth.Create(options, "/jobs", clock, NullLogger.Instance);
    }

    // Dedicated threads released together, so every sign-in starts before any check can end.
    private static async Task<List<BasicAuthSignIn>> SignInAtOnceAsync(
        DashboardBasicAuth basicAuth, Func<int, (string Name, string Password, IPAddress Address)> attempt, int parallel = _parallel)
    {
        var signIns = new Task<BasicAuthSignIn>[parallel];
        using var start = new Barrier(parallel);
        var threads = Enumerable.Range(0, parallel).Select(i => new Thread(() =>
        {
            var (name, password, address) = attempt(i);
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = address;
            context.Request.Headers.Authorization =
                "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{name}:{password}"));
            start.SignalAndWait(TestContext.Current.CancellationToken);
            signIns[i] = basicAuth.SignInAsync(context).AsTask();
        })).ToList();

        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        return [.. await Task.WhenAll(signIns)];
    }
}
