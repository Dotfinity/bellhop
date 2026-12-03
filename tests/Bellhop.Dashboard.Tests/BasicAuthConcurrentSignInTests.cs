using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// A password check is slow on purpose, so parallel sign-ins could all find a name or an address unlocked before any of
/// them fails. Each check is reserved against the limit before it starts: however many wrong sign-ins arrive at once, at
/// most MaxFailedLogins of them are checked, and the rest are refused without one.
/// </summary>
public sealed class BasicAuthConcurrentSignInTests
{
    // More than the limit, and more than the limit's worth of threads start together on any machine that runs the suite.
    private const int Parallel = 12;
    private const int MaxFailedLogins = 5;
    private const string User = "alice";
    private const string WrongPassword = "not alice's password";

    private static readonly Lazy<string> Hash = new(() => DashboardPasswordHash.Create("alice's password"));

    [Fact]
    [Trait("Req", "REQ-304")]
    public void ManyWrongSignInsAtOnce_ForOneUser_FromOneAddress_CheckAtMostMaxFailedLogins()
    {
        var refusals = SignInAtOnce(_ => (User, IPAddress.Parse("203.0.113.7")));

        Checked(refusals).Should().BeLessThanOrEqualTo(MaxFailedLogins, "only the reserved sign-ins reach the password check");
        refusals.Should().HaveCount(Parallel).And.OnlyContain(r => r != null, "no wrong password signs in");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void ManyWrongSignInsAtOnce_ForOneUser_FromManyAddresses_CheckAtMostMaxFailedLogins()
    {
        var refusals = SignInAtOnce(i => (User, IPAddress.Parse($"203.0.113.{i + 1}")));

        Checked(refusals).Should().BeLessThanOrEqualTo(MaxFailedLogins, "the user name's reservations bound the checks");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void ManyWrongSignInsAtOnce_ForManyNames_FromOneAddress_CheckAtMostMaxFailedLogins()
    {
        var refusals = SignInAtOnce(i => ($"nobody{i}", IPAddress.Parse("203.0.113.7")));

        Checked(refusals).Should().BeLessThanOrEqualTo(MaxFailedLogins, "the address's reservations bound the checks");
    }

    // The sign-ins whose password was checked and found wrong, by the Debug reason each refusal gives.
    private static int Checked(IReadOnlyList<string?> refusals) =>
        refusals.Count(r => r is "the request's user name is no user's" || r == $"the password of the user \"{User}\" is wrong");

    private static List<string?> SignInAtOnce(Func<int, (string Name, IPAddress Address)> attempt)
    {
        var options = new DashboardBasicAuthOptions { MaxFailedLogins = MaxFailedLogins };
        options.Users.Add(new DashboardBasicAuthUser { Name = User, PasswordHash = Hash.Value, Permission = DashboardPermission.Operate });
        var basicAuth = DashboardBasicAuth.Create(options, "/jobs", new FakeTimeProvider(), NullLogger.Instance);

        var refusals = new string?[Parallel];
        using var start = new Barrier(Parallel);
        var threads = Enumerable.Range(0, Parallel).Select(i => new Thread(() =>
        {
            var (name, address) = attempt(i);
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = address;
            context.Request.Headers.Authorization =
                "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{name}:{WrongPassword}"));
            start.SignalAndWait(TestContext.Current.CancellationToken);
            refusals[i] = basicAuth.SignIn(context, out _, out var refusal) is null ? refusal : null;
        })).ToList();

        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        return [.. refusals];
    }
}
