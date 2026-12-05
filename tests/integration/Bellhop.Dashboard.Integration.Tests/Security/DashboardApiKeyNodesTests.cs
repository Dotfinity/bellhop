using Bellhop.Storage.Conformance;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// Two dashboard nodes over one in-memory store: keys created, revoked and expired on either hold on the other
/// (<see cref="ApiKeyNodeChecks"/>, which every store's tests run).
/// </summary>
public sealed class DashboardApiKeyNodesTests
{
    [Fact]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "REQ-339")]
    public async Task AKeyCreatedOnOneNode_AuthenticatesOnTheOther_AndOneRevokedOrExpiredOnEitherIsRefusedOnTheOther()
    {
        await using var store = new InMemoryConformanceStore();

        await ApiKeyNodeChecks.AKeyCreatedOnOneNode_AuthenticatesOnTheOther_AndOneRevokedOrExpiredOnEitherIsRefusedOnTheOtherAsync(store);
    }
}
