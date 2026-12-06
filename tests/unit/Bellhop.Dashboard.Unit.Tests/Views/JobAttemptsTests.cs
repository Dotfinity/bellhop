using Bellhop.Dashboard.Views;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.Views;

/// <summary>
/// A job's attempts as the detail reads them from its history: one per stay in Processing, numbered as the store counts
/// them, each with how it ended. Histories that are not well formed still give attempts and never throw.
/// </summary>
public sealed class JobAttemptsTests
{
    private static readonly DateTimeOffset _t0 = new(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    [Fact]
    [Trait("Req", "REQ-309")]
    public void ARunThatSucceeded_IsOneSucceededAttempt_FromItsClaimToItsEnd()
    {
        var history = History(Created(), Claimed("node-a", 1), Ended(JobState.Succeeded, JobTransitionReason.Succeeded, "node-a", 2));

        JobAttempts.From(history, JobState.Succeeded).Should().Equal(
            new JobAttempt(1, "node-a", At(1), At(2), "succeeded", JobTransitionReason.Succeeded, null, null));
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void AFailureThenARetry_IsAFailedAttemptWithItsException_ThenTheSecond()
    {
        var history = History(
            Created(),
            Claimed("node-a", 1),
            Ended(JobState.Failed, JobTransitionReason.Failed, "node-a", 2, _failure),
            Change(JobState.Failed, JobState.Enqueued, JobTransitionReason.Promoted, "promoter", 3),
            Claimed("node-b", 4),
            Ended(JobState.Succeeded, JobTransitionReason.Succeeded, "node-b", 5));

        JobAttempts.From(history, JobState.Succeeded).Should().Equal(
            new JobAttempt(1, "node-a", At(1), At(2), "failed", JobTransitionReason.Failed, _failure, null),
            new JobAttempt(2, "node-b", At(4), At(5), "succeeded", JobTransitionReason.Succeeded, null, null));
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void AnInlineRunThatFailed_IsAFailedAttempt()
    {
        var history = History(Created(), Claimed("web-1", 1), Ended(JobState.DeadLettered, JobTransitionReason.InlineFailure, "web-1", 1, _failure));

        JobAttempts.From(history, JobState.DeadLettered).Should().Equal(
            new JobAttempt(1, "web-1", At(1), At(1), "failed", JobTransitionReason.InlineFailure, _failure, null));
    }

    public static TheoryData<JobState> LeaseExpiryEnds => new(JobState.Enqueued, JobState.DeadLettered, JobState.Cancelled);

    [Theory]
    [MemberData(nameof(LeaseExpiryEnds))]
    [Trait("Req", "REQ-309")]
    public void AnAttemptWhoseLeaseExpired_IsInterrupted_WhateverTheJobWentTo(JobState to)
    {
        var history = History(Created(), Claimed("node-a", 1), Ended(to, JobTransitionReason.Interrupted, "sweeper", 2));

        var attempt = JobAttempts.From(history, to).Should().ContainSingle().Subject;

        attempt.Should().Be(new JobAttempt(1, "node-a", At(1), At(2), "interrupted", JobTransitionReason.Interrupted, null, null));
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void ARunReleasedAtShutdown_IsMarkedSo_AndTheNextClaimReusesItsNumber()
    {
        var history = History(
            Created(),
            Claimed("node-a", 1),
            Ended(JobState.Enqueued, JobTransitionReason.Shutdown, "node-a", 2),
            Claimed("node-b", 3),
            Ended(JobState.Enqueued, JobTransitionReason.Shutdown, "node-b", 4),
            Claimed("node-c", 5),
            Ended(JobState.Failed, JobTransitionReason.Failed, "node-c", 6, _failure),
            Change(JobState.Failed, JobState.Enqueued, JobTransitionReason.Promoted, "promoter", 7),
            Claimed("node-d", 8));

        JobAttempts.From(history, JobState.Processing).Select(a => (a.Number, a.Node, a.Outcome)).Should().Equal(
            (1, "node-a", "releasedAtShutdown"), (1, "node-b", "releasedAtShutdown"), (1, "node-c", "failed"), (2, "node-d", "running"));
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void ARequeue_StartsTheNumbersAgain()
    {
        var history = History(
            Created(),
            Claimed("node-a", 1),
            Ended(JobState.Failed, JobTransitionReason.Failed, "node-a", 2, _failure),
            Change(JobState.Failed, JobState.Enqueued, JobTransitionReason.Promoted, "promoter", 3),
            Claimed("node-a", 4),
            Ended(JobState.DeadLettered, JobTransitionReason.AttemptsExhausted, "node-a", 5, _failure),
            Change(JobState.DeadLettered, JobState.Enqueued, JobTransitionReason.Requeued, "operator", 6),
            Claimed("node-b", 7),
            Ended(JobState.Succeeded, JobTransitionReason.Succeeded, "node-b", 8));

        JobAttempts.From(history, JobState.Succeeded).Select(a => (a.Number, a.Outcome)).Should().Equal((1, "failed"), (2, "failed"), (1, "succeeded"));
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void AnAttemptStillInProcessing_IsRunning_WithNoEnd()
    {
        var history = History(Created(), Claimed("node-a", 1));

        JobAttempts.From(history, JobState.Processing).Should().Equal(new JobAttempt(1, "node-a", At(1), null, "running", null, null, null));
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void AnAttemptWhoseEndIsMissing_WhileTheJobIsNotProcessing_HasEnded_WithNoEndTime()
    {
        var history = History(Created(), Claimed("node-a", 1));

        JobAttempts.From(history, JobState.Enqueued).Should().Equal(new JobAttempt(1, "node-a", At(1), null, "ended", null, null, null));
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void TheDetachmentOfAnAttempt_IsTheOneRecordedOnItsClaim()
    {
        var claimed = Claimed("node-a", 1, AttemptDetachment.LeaseLost);
        var history = History(Created(), claimed, Ended(JobState.Enqueued, JobTransitionReason.Interrupted, "sweeper", 2));

        JobAttempts.From(history, JobState.Enqueued).Should().ContainSingle().Which.Detachment.Should().Be(AttemptDetachment.LeaseLost);
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void AnEndWithoutAStart_IsAnAttemptByTheEndingNode_WithNoStartTime()
    {
        var history = History(Created(), Ended(JobState.Succeeded, JobTransitionReason.Succeeded, "node-b", 2), Claimed("node-c", 3));

        JobAttempts.From(history, JobState.Processing).Should().Equal(
            new JobAttempt(1, "node-b", null, At(2), "succeeded", JobTransitionReason.Succeeded, null, null),
            new JobAttempt(2, "node-c", At(3), null, "running", null, null, null));
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void TwoStartsInARow_EndTheFirstWithNoEndTime()
    {
        var history = History(Created(), Claimed("node-a", 1), Claimed("node-b", 2), Ended(JobState.Succeeded, JobTransitionReason.Succeeded, "node-b", 3));

        JobAttempts.From(history, JobState.Succeeded).Should().Equal(
            new JobAttempt(1, "node-a", At(1), null, "ended", null, null, null),
            new JobAttempt(2, "node-b", At(2), At(3), "succeeded", JobTransitionReason.Succeeded, null, null));
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void AnEmptyHistory_OrOneWithoutProcessing_HasNoAttempt()
    {
        JobAttempts.From([], JobState.Enqueued).Should().BeEmpty();
        JobAttempts.From(History(Created(), Change(JobState.Enqueued, JobState.Cancelled, JobTransitionReason.Cancelled, "operator", 1)), JobState.Cancelled)
            .Should().BeEmpty();
    }

    /// <summary>How an attempt ended, by the reason of the transition that took the job out of Processing.</summary>
    public static TheoryData<JobTransitionReason, string> Outcomes
    {
        get
        {
            var outcomes = new TheoryData<JobTransitionReason, string>();
            foreach (var reason in Enum.GetValues<JobTransitionReason>())
            {
                outcomes.Add(reason, reason switch
                {
                    JobTransitionReason.Succeeded => "succeeded",
                    JobTransitionReason.Failed or JobTransitionReason.AttemptsExhausted or JobTransitionReason.RetryDeclined
                        or JobTransitionReason.PermanentFailure or JobTransitionReason.InlineFailure => "failed",
                    JobTransitionReason.Timeout => "timedOut",
                    JobTransitionReason.Interrupted => "interrupted",
                    JobTransitionReason.Shutdown => "releasedAtShutdown",
                    JobTransitionReason.Cancelled => "cancelled",
                    _ => "ended",
                });
            }

            return outcomes;
        }
    }

    [Theory]
    [MemberData(nameof(Outcomes))]
    [Trait("Req", "REQ-309")]
    public void EachReasonAnAttemptCanEndWith_GivesItsOutcome(JobTransitionReason reason, string outcome)
    {
        var history = History(Created(), Claimed("node-a", 1), Ended(JobState.Failed, reason, "node-a", 2));

        var attempt = JobAttempts.From(history, JobState.Failed).Should().ContainSingle().Subject;

        (attempt.Outcome, attempt.Reason).Should().Be((outcome, reason));
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public void ForGeneratedHistories_ReadingTheAttemptsNeverThrows_AndEachStayInProcessingIsOne() =>
        RandomCases.ForAll(500, random =>
        {
            var states = Enum.GetValues<JobState>();
            var reasons = Enum.GetValues<JobTransitionReason>();
            var history = new List<JobTransition>();
            for (var i = random.Next(12); i > 0; i--)
            {
                var from = random.Next(5) == 0 ? (JobState?)null : random.Pick(states);
                history.Add(Change(from, random.Pick(states), random.Pick(reasons), $"node-{random.Next(3)}", history.Count));
            }

            var attempts = JobAttempts.From(history, random.Pick(states));

            var stays = history.Count(t => t.To == JobState.Processing)
                + history.Where((t, i) => t.From == JobState.Processing && !OpenAt(history, i)).Count();
            attempts.Should().HaveCount(stays, "one attempt for each claim, and one for each end without its claim");
            attempts.Should().OnlyContain(a => a.Number >= 1);
            attempts.Select(a => a.Outcome).Should().BeSubsetOf(["running", "succeeded", "failed", "timedOut", "interrupted", "releasedAtShutdown", "cancelled", "ended"]);
        });

    /// <summary>Whether an entry into Processing is still open when the transition at <paramref name="index"/> happens.</summary>
    private static bool OpenAt(List<JobTransition> history, int index)
    {
        var open = false;
        for (var i = 0; i < index; i++)
        {
            if (history[i].From == JobState.Processing)
            {
                open = false;
            }

            if (history[i].To == JobState.Processing)
            {
                open = true;
            }
        }

        return open;
    }

    private static DateTimeOffset At(int seconds) => _t0.AddSeconds(seconds);

    private static List<JobTransition> History(params JobTransition[] transitions) => [.. transitions];

    private static JobTransition Created() => Change(null, JobState.Enqueued, JobTransitionReason.Created, "client", 0);

    private static JobTransition Claimed(string node, int seconds, AttemptDetachment? detachment = null) => new()
    {
        From = JobState.Enqueued,
        To = JobState.Processing,
        At = At(seconds),
        Node = node,
        Reason = JobTransitionReason.Claimed,
        Detachment = detachment,
    };

    private static JobTransition Ended(JobState to, JobTransitionReason reason, string node, int seconds, JobFailure? failure = null) => new()
    {
        From = JobState.Processing,
        To = to,
        At = At(seconds),
        Node = node,
        Reason = reason,
        Failure = failure,
    };

    private static JobTransition Change(JobState? from, JobState to, JobTransitionReason reason, string node, int seconds) => new()
    {
        From = from,
        To = to,
        At = At(seconds),
        Node = node,
        Reason = reason,
    };
}
