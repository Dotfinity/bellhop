using System.Reflection;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// The dashboard's auth behaviour has no document to compare with the last release's: its contract is the test classes
/// below, which pin who may sign in, with which permission, what each refusal answers, the lockout, API keys and the start
/// rules of an unprotected dashboard. Within a major version they may grow but not shrink, so each must keep at least
/// the tests it has now, none of them skipped outright; a test that changes what it expects is a breaking change the
/// review catches.
/// </summary>
public sealed class AuthContractTests
{
    // The floor of each contract class: its test methods ([Fact] or [Theory]) when the contract was recorded. Raise a floor
    // when tests are added; lowering one, or removing a class, needs a new major version.
    private static readonly IReadOnlyDictionary<Type, int> Contract = new Dictionary<Type, int>
    {
        [typeof(DashboardAccessTests)] = 12,
        [typeof(DashboardGrantTests)] = 4,
        [typeof(DashboardRoleAndClaimTests)] = 18,
        [typeof(DashboardStartupTests)] = 33,
        [typeof(DashboardBasicAuthTests)] = 17,
        [typeof(DashboardBasicAuthSignInTests)] = 14,
        [typeof(DashboardBasicAuthLockoutTests)] = 10,
        [typeof(DashboardBasicAuthOptionsTests)] = 5,
        [typeof(DashboardBasicAuthStartupTests)] = 13,
        [typeof(BasicAuthLockoutTests)] = 20,
        [typeof(BasicAuthCredentialsTests)] = 6,
        [typeof(BasicAuthConcurrentSignInTests)] = 4,
        [typeof(BasicAuthPropertyTests)] = 1,
        [typeof(ConfiguredBasicAuthUserTests)] = 2,
        [typeof(DashboardPasswordHashTests)] = 12,
        [typeof(PasswordCheckSlotsTests)] = 3,
        [typeof(DashboardApiKeyAuthenticationTests)] = 19,
        [typeof(DashboardApiKeyBindingTests)] = 5,
        [typeof(DashboardApiKeyCreateTests)] = 13,
        [typeof(DashboardApiKeyExpiryTests)] = 4,
        [typeof(DashboardApiKeyMintingTests)] = 3,
        [typeof(DashboardApiKeyRevokeTests)] = 8,
        [typeof(DashboardApiKeyStartupTests)] = 7,
        [typeof(DashboardApiKeyNodesTests)] = 1,
        [typeof(ApiKeyPropertyTests)] = 2,
        [typeof(ApiKeyTextTests)] = 7,
    };

    [Fact]
    [Trait("Req", "NFR-20")]
    public void EveryAuthContractClass_KeepsAtLeastItsTests()
    {
        var shrunk = Contract
            .Select(entry => (Class: entry.Key.Name, Floor: entry.Value, Now: Tests(entry.Key)))
            .Where(c => c.Now < c.Floor)
            .Select(c => $"{c.Class} has {c.Now} tests, fewer than the {c.Floor} of the dashboard's auth contract");

        string.Join(Environment.NewLine, shrunk).Should().BeEmpty("the dashboard's auth behaviour may not lose a test within a major version");
    }

    // The tests of a class and of the classes nested in it, but none skipped with no condition that could run it.
    private static int Tests(Type type) =>
        type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(m => m.GetCustomAttribute<FactAttribute>(inherit: true))
            .Count(fact => fact is not null && (fact.Skip is null || fact.SkipUnless is not null || fact.SkipWhen is not null))
        + type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).Sum(Tests);
}
