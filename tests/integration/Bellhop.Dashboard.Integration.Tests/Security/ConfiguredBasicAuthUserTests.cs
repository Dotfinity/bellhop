using Bellhop.Dashboard.Security;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// A user's verified password is kept as a keyed digest only while it is used: a lapsed one is dropped and its digest
/// zeroed, but never one that a newer verification already replaced.
/// </summary>
public sealed class ConfiguredBasicAuthUserTests
{
    private static readonly DateTimeOffset _t0 = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Req", "NFR-41")]
    public void Forget_DropsTheLapsedVerification_AndZeroesItsDigest()
    {
        var user = User();
        var lapsed = new BasicAuthVerification([1, 2, 3], _t0);
        user.Verified = lapsed;

        user.Forget(lapsed);

        user.Verified.Should().BeNull();
        lapsed.Digest.Should().OnlyContain(b => b == 0);
    }

    [Fact]
    [Trait("Req", "NFR-41")]
    public void Forget_KeepsANewerVerification_ThatReplacedTheLapsedOne()
    {
        var user = User();
        var lapsed = new BasicAuthVerification([1, 2, 3], _t0);
        var newer = new BasicAuthVerification([4, 5, 6], _t0.AddMinutes(6));
        user.Verified = newer;

        user.Forget(lapsed);

        user.Verified.Should().BeSameAs(newer);
        newer.Digest.Should().Equal(4, 5, 6);
        lapsed.Digest.Should().Equal([1, 2, 3], "only the verification that was dropped is zeroed");
    }

    private static ConfiguredBasicAuthUser User() =>
        new("alice", DashboardPermission.Operate, new StoredPasswordHash(DashboardPasswordHash.Iterations, new byte[16], new byte[32]));
}
