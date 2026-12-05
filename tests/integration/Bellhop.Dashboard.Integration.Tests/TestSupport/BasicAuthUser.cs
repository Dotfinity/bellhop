using Bellhop.Dashboard.Security;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// A basic-authentication user of the tests, with its password and the hash <see cref="DashboardPasswordHash.Create"/>
/// makes of it. A hash costs 600,000 PBKDF2 iterations, so each is made once per run, when a test first needs it; the
/// password and the hash are added to the secret scan, so no response or log line of any test may hold either.
/// </summary>
internal sealed class BasicAuthUser
{
    /// <summary>A password no user has; a mistyped password is a secret too.</summary>
    public const string WrongPassword = "pw-wrong-8b0d2f41";

    public static readonly BasicAuthUser Alice = new("alice", DashboardPermission.Operate);
    public static readonly BasicAuthUser Bob = new("bob", DashboardPermission.View);
    public static readonly BasicAuthUser Carol = new("carol", DashboardPermission.View);
    public static readonly BasicAuthUser Dave = new("dave", DashboardPermission.Operate);
    public static readonly BasicAuthUser Erin = new("erin", DashboardPermission.View);

    private readonly Lazy<string> _hash;

    static BasicAuthUser() => ApiKeySecrets.AddPassword(WrongPassword, "no user has");

    private BasicAuthUser(string name, DashboardPermission permission)
    {
        Name = name;
        Permission = permission;
        Password = $"pw-{name}-5c1e9a07";
        ApiKeySecrets.AddPassword(Password, $"of the user {name}");
        _hash = new Lazy<string>(() =>
        {
            var hash = DashboardPasswordHash.Create(Password);
            ApiKeySecrets.AddPasswordHash(hash, $"of the user {name}");
            return hash;
        });
    }

    /// <summary>Five users, so that one address can fail once for each of five.</summary>
    public static IReadOnlyList<BasicAuthUser> Five => [Alice, Bob, Carol, Dave, Erin];

    public string Name { get; }

    public DashboardPermission Permission { get; }

    public string Password { get; }

    public string Hash => _hash.Value;

    /// <summary>The user as the options configure it.</summary>
    public DashboardBasicAuthUser Configured => new() { Name = Name, PasswordHash = Hash, Permission = Permission };

    public override string ToString() => Name;
}
