using Bellhop.Redis.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// The runs a store claimed and has not seen end, without a server: remembered by lease token, their deadline moved on
/// only by a later renewal, forgotten by token, and forgotten once their lease ended before a bound, a run renewed
/// past the bound kept, by a walk due at most once a minute.
/// </summary>
public sealed class RedisRunsTests
{
    private const long _deadline = 1_000_000;

    [Fact]
    [Trait("Req", "TECH-130")]
    public void Remember_KeepsTheRunUnderItsToken_UntilItIsForgotten()
    {
        var runs = new RedisRuns();
        var run = Run("0000000000000000001", _deadline);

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
        runs.Remember("token-1", Run("0000000000000000001", _deadline));

        runs.Forget("token-2");

        runs.Count.Should().Be(1);
    }

    [Theory]
    [Trait("Req", "TECH-130")]
    [Trait("Req", "REQ-522")]
    [InlineData(_deadline + 1, _deadline + 1)]
    [InlineData(_deadline, _deadline)]
    [InlineData(_deadline - 1, _deadline)]
    public void Renewed_MovesTheDeadlineOnlyToALaterOne(long renewedTo, long expected)
    {
        var runs = new RedisRuns();
        var run = Run("0000000000000000001", _deadline);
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

        runs.Renewed("token-1", _deadline);

        runs.Count.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-130")]
    public void ForgetLeasesEndedBefore_ForgetsOnlyTheRunsWhoseDeadlineIsEarlier_AndKeepsOneRenewedMeanwhile()
    {
        var runs = new RedisRuns();
        runs.Remember("ended", Run("0000000000000000001", _deadline - 1));
        runs.Remember("at-the-bound", Run("0000000000000000002", _deadline));
        runs.Remember("later", Run("0000000000000000003", _deadline + 1));
        runs.Remember("renewed", Run("0000000000000000004", _deadline - 10));
        runs.Renewed("renewed", _deadline + 10);

        runs.ForgetLeasesEndedBefore(_deadline);

        runs.TryGet("ended", out _).Should().BeFalse("its lease ended before the bound");
        runs.TryGet("at-the-bound", out _).Should().BeTrue("a lease ending at the bound did not end before it");
        runs.TryGet("later", out _).Should().BeTrue();
        runs.TryGet("renewed", out var renewed).Should().BeTrue("its renewal moved its deadline past the bound");
        renewed!.LeaseExpiresAt.Should().Be(_deadline + 10);
        runs.Count.Should().Be(3);
    }

    [Fact]
    [Trait("Req", "TECH-130")]
    public void PruneDue_IsTrueOncePerInterval_AndAgainWhenTheClockMovedBackFurther()
    {
        var runs = new RedisRuns();
        const long Start = 5_000_000_000;

        runs.PruneDue(Start).Should().BeTrue("no walk ran yet");
        runs.PruneDue(Start).Should().BeFalse("the walk at this time took the turn");
        runs.PruneDue(Start + RedisRuns.PruneInterval - 1).Should().BeFalse("less than the interval passed");
        runs.PruneDue(Start + RedisRuns.PruneInterval).Should().BeTrue();
        runs.PruneDue(Start + RedisRuns.PruneInterval).Should().BeFalse();
        runs.PruneDue(Start - 1).Should().BeTrue("a server more than the interval behind would otherwise never walk again");
    }

    [Fact]
    [Trait("Req", "TECH-130")]
    public async Task PruneDue_GivesOneTurn_ToCallersAtOnce()
    {
        var runs = new RedisRuns();
        using var start = new ManualResetEventSlim();
        var turns = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            start.Wait(TestContext.Current.CancellationToken);
            return runs.PruneDue(_deadline);
        })).ToList();

        start.Set();
        var due = await Task.WhenAll(turns);

        due.Count(d => d).Should().Be(1);
    }

    private static RedisRun Run(string id, long deadline) =>
        new(RedisJobRecord.From(id, [new HashEntry("state", "2"), new HashEntry("lease-token", "token")])!, 5, 4, 1, deadline);
}
