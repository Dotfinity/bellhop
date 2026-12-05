using Bellhop.Dashboard.Tests.TestSupport;


namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// Two dashboard nodes over the SQLite store, on one database file:
/// keys created, revoked and expired on either hold on the other (<see cref="ApiKeyNodeChecks"/>, shared with the
/// other stores' tests).
/// </summary>
public sealed class DashboardApiKeyNodeTests
{
    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "TECH-42")]
    public async Task AKeyCreatedOnOneNode_AuthenticatesOnTheOther_AndOneRevokedOrExpiredOnEitherIsRefusedOnTheOther()
    {
        await using var store = await SqliteConformanceStore.CreateAsync(TestContext.Current.CancellationToken);

        await ApiKeyNodeChecks.AKeyCreatedOnOneNode_AuthenticatesOnTheOther_AndOneRevokedOrExpiredOnEitherIsRefusedOnTheOtherAsync(store);
    }
}
