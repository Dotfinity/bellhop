using StackExchange.Redis;

namespace Bellhop.Redis.Tests;

/// <summary>
/// The runs a store claimed and has not seen end, without a server: remembered by lease token, their deadline moved on
/// only by a later renewal, forgotten by token, and forgotten once their lease ended before a bound, a run renewed
/// past the bound kept.
/// </summary>
public sealed class RedisRunsTests
{
    private const long Deadline = 1_000_000;

    [Fact]
    [Trait("Req", "TECH-130")]
    public void Remember_KeepsTheRunUnderItsToken_UntilItIsForgotten()
    {
        var runs = new RedisRuns();
        var run = Run("0000000000000000001", Deadline);

        runs.Remember("token-1", run);

        runs.TryGet("token-1", out var found).Should().BeTrue();
        found.Should().BeSameAs(run);
        found!.JobId.Should().Be("0000000000000000001");
        runs.TryGet("token-2", out _).Should().BeFalse("only the claim's own token names the run");
        runs.Count.Should().Be(1);

        runs.Forget("token-1");

        runs.TryGet("token-1", out _).Should().BeFalse();
        runs.Count.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-130")]
    public void Forget_OfATokenNotRemembered_ChangesNothing()
    {
        var runs = new RedisRuns();
        runs.Remember("token-1", Run("0000000000000000001", Deadline));

        runs.Forget("token-2");

        runs.Count.Should().Be(1);
    }

    [Theory]
    [Trait("Req", "TECH-130")]
    [Trait("Req", "REQ-522")]
    [InlineData(Deadline + 1, Deadline + 1)]
    [InlineData(Deadline, Deadline)]
    [InlineData(Deadline - 1, Deadline)]
    public void Renewed_MovesTheDeadlineOnlyToALaterOne(long renewedTo, long expected)
    {
        var runs = new RedisRuns();
        var run = Run("0000000000000000001", Deadline);
        runs.Remember("token-1", run);

        runs.Renewed("token-1", renewedTo);

        runs.TryGet("token-1", out var found).Should().BeTrue();
        found!.LeaseExpiresAt.Should().Be(expected, "a renewal never shortens a lease");
        found.Claim.Should().BeSameAs(run.Claim, "only the deadline moves");
        (found.ClaimMarker, found.ClaimLastReset, found.Epoch).Should().Be((run.ClaimMarker, run.ClaimLastReset, run.Epoch));
    }

    [Fact]
    [Trait("Req", "TECH-130")]
    public void Renewed_OfATokenNotRemembered_RemembersNothing()
    {
        var runs = new RedisRuns();

        runs.Renewed("token-1", Deadline);

        runs.Count.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-130")]
    public void ForgetLeasesEndedBefore_ForgetsOnlyTheRunsWhoseDeadlineIsEarlier_AndKeepsOneRenewedMeanwhile()
    {
        var runs = new RedisRuns();
        runs.Remember("ended", Run("0000000000000000001", Deadline - 1));
        runs.Remember("at-the-bound", Run("0000000000000000002", Deadline));
        runs.Remember("later", Run("0000000000000000003", Deadline + 1));
        runs.Remember("renewed", Run("0000000000000000004", Deadline - 10));
        runs.Renewed("renewed", Deadline + 10);

        runs.ForgetLeasesEndedBefore(Deadline);

        runs.TryGet("ended", out _).Should().BeFalse("its lease ended before the bound");
        runs.TryGet("at-the-bound", out _).Should().BeTrue("a lease ending at the bound did not end before it");
        runs.TryGet("later", out _).Should().BeTrue();
        runs.TryGet("renewed", out var renewed).Should().BeTrue("its renewal moved its deadline past the bound");
        renewed!.LeaseExpiresAt.Should().Be(Deadline + 10);
        runs.Count.Should().Be(3);
    }

    private static RedisRun Run(string id, long deadline) =>
        new(RedisJobRecord.From(id, [new HashEntry("state", "2"), new HashEntry("lease-token", "token")])!, 5, 4, 1, deadline);
}
