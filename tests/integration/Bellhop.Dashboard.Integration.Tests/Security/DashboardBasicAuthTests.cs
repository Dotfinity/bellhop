using System.Net;
using System.Text;
using Bellhop.Dashboard.Security;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// The check of the options that makes a dashboard's basic authentication, and the parts of its sign-in that need no
/// host: a setting out of bounds, or a user whose name, permission or hash is not valid, is refused with a message that
/// names the user and its configuration path and never quotes a hash; client addresses are counted by IPv4 address or
/// IPv6 /64; and a full table of addresses is reported, not grown.
/// </summary>
public sealed class DashboardBasicAuthTests
{
    private const string _users = "Bellhop:Dashboard:BasicAuth:Users";

    // A hash in the supported form, which the check reads but never derives, so these tests cost no PBKDF2.
    private static readonly string _formHash =
        "$pbkdf2-sha256$i=600000$" + Convert.ToBase64String(new byte[16]).TrimEnd('=') + "$" + Convert.ToBase64String(new byte[32]).TrimEnd('=');

    public static TheoryData<string> ValidNames =>
    [
        "a", "Z", "7", "alice", "Alice.Smith", "ops_team-1", "alice@example.com", "0day", new string('n', 64),
    ];

    public static TheoryData<string> InvalidNames =>
    [
        " ", "alice smith", " alice", "alice ", ".alice", "_alice", "-alice", "@alice", "apikey:k1", "alice:x", "ålice",
        "alice/ops", "alice\\ops", "alice\n", "alice ", new string('n', 65), "alice+1", "\"alice\"",
    ];

    public static TheoryData<string> ReservedNames => ["anonymous", "Anonymous", "ANONYMOUS", "unnamed", "UnNamed"];

    [Theory]
    [MemberData(nameof(ValidNames))]
    [Trait("Req", "REQ-303")]
    public void Create_ANameOf1To64Characters_StartingWithALetterOrDigit_IsAccepted(string name)
    {
        var basicAuth = Create(User(name));

        basicAuth.UserCount.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(InvalidNames))]
    [Trait("Req", "REQ-303")]
    public void Create_AnInvalidName_IsRefused_NamingItsPath(string name)
    {
        var create = () => Create(User("alice"), User(name));

        create.Should().Throw<InvalidOperationException>()
            .WithMessage($"*the user at {_users}:1 has a name that is not 1 to 64 ASCII letters, digits, '.', '_', '-' or '@', starting with a letter or digit*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [Trait("Req", "REQ-303")]
    public void Create_AUserWithNoName_IsRefused(string? name)
    {
        var create = () => Create(new DashboardBasicAuthUser { Name = name, PasswordHash = _formHash });

        create.Should().Throw<InvalidOperationException>().WithMessage($"*the user at {_users}:0 has no name*");
    }

    [Theory]
    [MemberData(nameof(ReservedNames))]
    [Trait("Req", "REQ-303")]
    public void Create_TheDashboardsOwnPrincipalNames_InAnyCase_AreRefused(string name)
    {
        var create = () => Create(User(name));

        create.Should().Throw<InvalidOperationException>().WithMessage($"*the user at {_users}:0 is named \"{name}\"*give it another name*");
    }

    [Theory]
    [InlineData("alice", "alice")]
    [InlineData("alice", "Alice")]
    [InlineData("Ops.Team", "ops.TEAM")]
    [Trait("Req", "REQ-303")]
    public void Create_TwoNamesThatDifferOnlyInCase_AreRefused_NamingBoth(string first, string second)
    {
        var create = () => Create(User(first), User("bob"), User(second));

        create.Should().Throw<InvalidOperationException>()
            .WithMessage($"*the user \"{second}\" ({_users}:2) has the name of the user \"{first}\" ({_users}:0), ignoring case*");
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public void Create_ANullUser_IsRefused()
    {
        var create = () => Create(User("alice"), null!);

        create.Should().Throw<InvalidOperationException>().WithMessage($"*the user at {_users}:1 is null*");
    }

    [Theory]
    [InlineData(DashboardPermission.None)]
    [InlineData((DashboardPermission)7)]
    [Trait("Req", "REQ-303")]
    public void Create_APermissionOtherThanViewOrOperate_IsRefused(DashboardPermission permission)
    {
        var create = () => Create(User("alice", permission));

        create.Should().Throw<InvalidOperationException>().WithMessage($"*the user \"alice\" ({_users}:0) has the permission*give View or Operate*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [Trait("Req", "REQ-334")]
    public void Create_AUserWithoutAPasswordHash_IsRefused_SayingHowToMakeOne(string? hash)
    {
        var create = () => Create(new DashboardBasicAuthUser { Name = "alice", PasswordHash = hash });

        create.Should().Throw<InvalidOperationException>()
            .WithMessage($"*the user \"alice\" ({_users}:0) has no password hash*DashboardPasswordHash.Create(password)*");
    }

    [Theory]
    [InlineData("plain-pw-3e8d1c7a", "plain text")]
    [InlineData("$argon2id$v=19$m=65536,t=3,p=4$c2FsdHNhbHRzYWx0c2FsdA$oO1mVQnHmzEVr1j9ns+e6fFmkzLV6pBLmMqVAn2qMjY", "Argon2")]
    [InlineData("$pbkdf2-sha1$i=600000$AAAAAAAAAAAAAAAAAAAAAA$c2hhMWhhc2hzaGExaGFzaHNoYTE", "PBKDF2-HMAC-SHA1")]
    [InlineData("$pbkdf2-sha256$i=599999$AAAAAAAAAAAAAAAAAAAAAA$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "fewer than 600,000 iterations")]
    [Trait("Req", "REQ-334")]
    [Trait("Req", "NFR-41")]
    public void Create_AnUnsupportedHash_IsRefused_NamingTheUser_SayingHowToMakeOne_AndQuotingNoneOfIt(string hash, string problem)
    {
        var create = () => Create(User("alice"), new DashboardBasicAuthUser { Name = "bob", PasswordHash = hash });

        var message = create.Should().Throw<InvalidOperationException>().Which.Message;

        message.Should().Contain($"the password of the user \"bob\" ({_users}:1) is not a supported salted hash")
            .And.Contain(problem)
            .And.Contain("DashboardPasswordHash.Create(password)")
            .And.Contain("$pbkdf2-sha256$");
        foreach (var part in hash.Split('$').Where(p => p.Length >= 6 && !p.StartsWith("pbkdf2", StringComparison.Ordinal)))
        {
            message.Should().NotContain(part, "the message never quotes the configured text, nor any part of it");
        }
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public void Create_NoUsers_IsRefused_SayingWhereToAddThem()
    {
        var create = () => DashboardBasicAuth.Create(new DashboardBasicAuthOptions(), "/jobs", TimeProvider.System, NullLogger.Instance);

        create.Should().Throw<InvalidOperationException>().WithMessage($"*/jobs*it has no user. Add users under {_users}*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(101)]
    [Trait("Req", "REQ-335")]
    public void Create_MaxFailedLoginsOutside1To100_IsRefused(int max)
    {
        var create = () => Create(o => o.MaxFailedLogins = max, User("alice"));

        create.Should().Throw<InvalidOperationException>().WithMessage($"*MaxFailedLogins (Bellhop:Dashboard:BasicAuth:MaxFailedLogins) is {max}; give 1 to 100*");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [Trait("Req", "REQ-335")]
    public void Create_MaxFailedLoginsFrom1To100_IsAccepted(int max)
    {
        var create = () => Create(o => o.MaxFailedLogins = max, User("alice"));

        create.Should().NotThrow();
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    [InlineData("1.00:00:00.0000001")]
    [InlineData("2.00:00:00")]
    [Trait("Req", "REQ-336")]
    public void Create_ALoginLockoutWindowNotMoreThanZeroAndAtMostADay_IsRefused(string window)
    {
        var create = () => Create(o => o.LoginLockoutWindow = TimeSpan.Parse(window, System.Globalization.CultureInfo.InvariantCulture), User("alice"));

        create.Should().Throw<InvalidOperationException>().WithMessage("*LoginLockoutWindow (Bellhop:Dashboard:BasicAuth:LoginLockoutWindow) is*give more than zero and at most one day*");
    }

    [Theory]
    [InlineData("00:00:00.0000001")]
    [InlineData("00:05:00")]
    [InlineData("1.00:00:00")]
    [Trait("Req", "REQ-336")]
    public void Create_ALoginLockoutWindowAboveZeroUpToADay_IsAccepted(string window)
    {
        var create = () => Create(o => o.LoginLockoutWindow = TimeSpan.Parse(window, System.Globalization.CultureInfo.InvariantCulture), User("alice"));

        create.Should().NotThrow();
    }

    [Fact]
    [Trait("Req", "REQ-303")]
    public void Describe_CountsTheUsersAndTheOperators_NamingNone()
    {
        var two = Create(User("alice", DashboardPermission.Operate), User("bob"));
        var one = Create(User("bob"));

        two.Describe().Should().Be("basic authentication: 2 users, 1 can operate");
        one.Describe().Should().Be("basic authentication: 1 user, none can operate");
    }

    [Theory]
    [InlineData(null, "unknown")]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:ffff:ffff:ffff:ffff", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::/64")]
    [InlineData("fe80::1%3", "fe80::/64")]
    [InlineData("::1", "::/64")]
    [Trait("Req", "REQ-304")]
    public void AddressKey_IsTheIPv4Address_OrTheIPv6Slash64(string? address, string key)
    {
        DashboardBasicAuth.AddressKey(address is null ? null : IPAddress.Parse(address)).Should().Be(key);
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public async Task SignIn_UnreadableCredentialsFromMoreAddressesThanTheTableHolds_ReportTheTableFullOnce_AsEvent3024()
    {
        var logs = new CapturingLoggerProvider();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));
        var basicAuth = DashboardBasicAuth.Create(Options(User("alice")), "/jobs", clock, logs.CreateLogger("Bellhop.Dashboard"));
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("no colon"));

        // Malformed credentials are counted for the address alone, without a password check, so this costs no PBKDF2.
        for (var i = 0; i <= BasicAuthLockout.DefaultCapacity + 1; i++)
        {
            context.Connection.RemoteIpAddress = new IPAddress(0x0A000000u + (uint)i);
            var signIn = await basicAuth.SignInAsync(context);
            signIn.User.Should().BeNull();
            signIn.Presented.Should().BeTrue();
        }

        var full = logs.Entries.Should().ContainSingle(e => e.EventId.Id == 3024).Subject;
        (full.EventId.Name, full.Level, full.Value("Capacity"), full.Value("Tracked"), full.Value("Other"))
            .Should().Be(("DashboardBasicAuthTrackingFull", LogLevel.Warning, (object?)100_000, (object?)"client addresses", (object?)"user names"));
        logs.Entries.Should().NotContain(e => e.EventId.Id == 3023, "one failure per address locks none");
    }

    private static DashboardBasicAuthUser User(string name, DashboardPermission permission = DashboardPermission.View) =>
        new() { Name = name, PasswordHash = _formHash, Permission = permission };

    private static DashboardBasicAuthOptions Options(params DashboardBasicAuthUser[] users)
    {
        var options = new DashboardBasicAuthOptions();
        foreach (var user in users)
        {
            options.Users.Add(user);
        }

        return options;
    }

    private static DashboardBasicAuth Create(params DashboardBasicAuthUser[] users) => Create(null, users);

    private static DashboardBasicAuth Create(Action<DashboardBasicAuthOptions>? change, params DashboardBasicAuthUser[] users)
    {
        var options = Options(users);
        change?.Invoke(options);
        return DashboardBasicAuth.Create(options, "/jobs", TimeProvider.System, NullLogger.Instance);
    }
}
