using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Execution;

namespace Bellhop.Tests.Storage;

/// <summary>The store's failure write on the in-memory store, and the exception details it keeps.</summary>
public sealed class FailureStoreTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JobFailure Failure(string message = "it failed") => new("System.InvalidOperationException", message, $"System.InvalidOperationException: {message}");

    private static async Task<(InMemoryJobStore Store, ManualClock Clock, ClaimedJob Claimed)> ClaimedAsync(int maxAttempts = 5)
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var store = new InMemoryJobStore(clock);
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: maxAttempts), "client", Ct);
        var claimed = (await store.ClaimJobAsync(new JobClaim("runner", ["default"], ["PlainJob"], _lease), Ct))!;
        return (store, clock, claimed);
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "INV-117")]
    public async Task FailureWithADelay_MarksTheJobFailed_DueAtTheStoresTimePlusTheDelay_AndKeepsTheAttempt()
    {
        var (store, clock, claimed) = await ClaimedAsync();
        clock.Now = ConformanceTime.Start.AddMinutes(2);
        var failure = Failure();

        (await store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, "runner", RunOutcome.Failed(failure, TimeSpan.FromSeconds(10), JobTransitionReason.Failed), Ct))
            .Should().NotBeNull();

        var job = store.Job(claimed.Job.Id);
        (job.State, job.Attempt, job.RetryAt, job.LeaseOwner, job.LeaseExpiresAt).Should().Be(
            (JobState.Failed, 1, clock.Now.AddSeconds(10), (string?)null, (DateTimeOffset?)null));
        var transition = store.History(claimed.Job.Id)[^1];
        (transition.From, transition.To, transition.At, transition.Node, transition.Reason).Should().Be(
            (JobState.Processing, JobState.Failed, clock.Now, "runner", JobTransitionReason.Failed));
        transition.Failure.Should().BeSameAs(failure);
        (await store.ClaimJobAsync(new JobClaim("other", ["default"], ["PlainJob"], _lease), Ct)).Should().BeNull("a failed job waits for its retryAt");
    }

    [Fact]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "INV-116")]
    public async Task FailureWithoutADelay_DeadLettersTheJob_WithNoRetryAt_AndPromotionNeverMovesIt()
    {
        var (store, clock, claimed) = await ClaimedAsync();

        (await store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, "runner", RunOutcome.Failed(Failure(), null, JobTransitionReason.PermanentFailure), Ct))
            .Should().NotBeNull();
        clock.Now = ConformanceTime.Start.AddYears(1);

        (await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().BeEmpty();
        (await store.ClaimJobAsync(new JobClaim("other", ["default"], ["PlainJob"], _lease), Ct)).Should().BeNull();
        var job = store.Job(claimed.Job.Id);
        (job.State, job.RetryAt, job.Attempt).Should().Be((JobState.DeadLettered, (DateTimeOffset?)null, 1));
        store.History(claimed.Job.Id)[^1].Reason.Should().Be(JobTransitionReason.PermanentFailure);
    }

    [Fact]
    [Trait("Req", "REQ-130")]
    [Trait("Req", "INV-116")]
    public async Task FailedJob_IsPromotedOnceItsRetryAtPasses_AndItsNextClaimIsTheNextAttempt()
    {
        var (store, clock, claimed) = await ClaimedAsync();
        await store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, "runner", RunOutcome.Failed(Failure(), TimeSpan.FromSeconds(10), JobTransitionReason.Failed), Ct);

        clock.Now = ConformanceTime.Start.AddSeconds(9);
        (await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().BeEmpty();
        clock.Now = ConformanceTime.Start.AddSeconds(10);
        (await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "promoter", Ct)).Promoted.Should().Equal(claimed.Job.Id);

        var job = store.Job(claimed.Job.Id);
        (job.State, job.Attempt, job.RetryAt).Should().Be((JobState.Enqueued, 1, (DateTimeOffset?)null));
        store.History(claimed.Job.Id)[^1].Should().BeEquivalentTo(new JobTransition
        {
            From = JobState.Failed, To = JobState.Enqueued, At = clock.Now, Node = "promoter", Reason = JobTransitionReason.Promoted,
        });
        (await store.ClaimJobAsync(new JobClaim("runner", ["default"], ["PlainJob"], _lease), Ct))!.Job.Attempt.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "TECH-30")]
    public async Task FailureWrite_StoresTheRunsParameters_OrLeavesThemWhenNoneAreGiven()
    {
        var (store, _, claimed) = await ClaimedAsync();
        await store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, "runner", RunOutcome.Failed(Failure(), TimeSpan.Zero, JobTransitionReason.Failed, new Dictionary<string, string> { ["cursor"] = "41" }), Ct);
        await store.PromoteDueJobsAsync(1, TimeSpan.FromSeconds(1), "promoter", Ct);
        var again = (await store.ClaimJobAsync(new JobClaim("runner", ["default"], ["PlainJob"], _lease), Ct))!;
        again.Job.Parameters.Should().Equal(new Dictionary<string, string> { ["cursor"] = "41" });

        await store.EndRunAsync(again.Job.Id, again.LeaseToken, "runner", RunOutcome.Failed(Failure(), null, JobTransitionReason.AttemptsExhausted), Ct);

        store.Job(again.Job.Id).Parameters.Should().Equal(new Dictionary<string, string> { ["cursor"] = "41" });
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "INV-117")]
    public async Task FailureWrite_IsRefused_UnderAnotherToken_OrForAJobNotProcessing_AndRepeatingItChangesNothing()
    {
        var (store, _, claimed) = await ClaimedAsync();
        var id = claimed.Job.Id;

        (await store.EndRunAsync(id, "another-token", "runner", RunOutcome.Failed(Failure(), TimeSpan.Zero, JobTransitionReason.Failed), Ct)).Should().BeNull();
        store.Job(id).State.Should().Be(JobState.Processing);
        (await store.EndRunAsync(id, claimed.LeaseToken, "runner", RunOutcome.Failed(Failure("first"), TimeSpan.FromMinutes(1), JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        (await store.EndRunAsync(id, claimed.LeaseToken, "runner", RunOutcome.Failed(Failure("second"), null, JobTransitionReason.AttemptsExhausted), Ct)).Should().BeNull();
        (await store.EndRunAsync(new JobId("nobody"), claimed.LeaseToken, "runner", RunOutcome.Failed(Failure(), null, JobTransitionReason.AttemptsExhausted), Ct)).Should().BeNull();

        store.Job(id).State.Should().Be(JobState.Failed);
        store.Failures(id).Should().ContainSingle().Which.Failure!.Message.Should().Be("first");
    }

    [Fact]
    [Trait("Req", "REQ-129")]
    [Trait("Req", "REQ-131")]
    public async Task FailureWrite_RejectsInvalidArguments_ChangingNothing_AndHonoursCancellation()
    {
        var (store, _, claimed) = await ClaimedAsync();
        var id = claimed.Job.Id;
        var token = claimed.LeaseToken;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.EndRunAsync(id, token, "runner", RunOutcome.Failed(Failure(), TimeSpan.FromTicks(-1), JobTransitionReason.Failed), Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, token, "runner", RunOutcome.Failed(Failure(), TimeSpan.MaxValue, JobTransitionReason.Failed), Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("*plus the retry delay*");
        foreach (var reason in new[] { JobTransitionReason.Created, JobTransitionReason.Promoted, JobTransitionReason.Claimed, JobTransitionReason.Succeeded, JobTransitionReason.Unroutable, JobTransitionReason.HandlerRegistered, (JobTransitionReason)99 })
        {
            await FluentActions.Awaiting(() => store.EndRunAsync(id, token, "runner", RunOutcome.Failed(Failure(), null, reason), Ct))
                .Should().ThrowAsync<ArgumentOutOfRangeException>();
        }

        await FluentActions.Awaiting(() => store.EndRunAsync(id, token, "runner", RunOutcome.Failed(null!, null, JobTransitionReason.RetryDeclined), Ct))
            .Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, token, "bad\nnode", RunOutcome.Failed(Failure(), null, JobTransitionReason.RetryDeclined), Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, token, "runner", RunOutcome.Failed(Failure(), null, JobTransitionReason.RetryDeclined, new Dictionary<string, string> { [" padded"] = "1" }), Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.EndRunAsync(id, token, "runner", RunOutcome.Failed(Failure(), null, JobTransitionReason.RetryDeclined), cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        var job = store.Job(id);
        (job.State, job.LeaseOwner).Should().Be((JobState.Processing, "runner"), "a rejected call changes nothing");
        store.Failures(id).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-117")]
    public void Failure_KeepsTheExceptionsTypeMessageAndText_WithItsInnerExceptions()
    {
        Exception thrown;
        try
        {
            ThrowNested();
            throw new UnreachableException();
        }
        catch (InvalidOperationException exception)
        {
            thrown = exception;
        }

        var failure = JobFailure.From(thrown);

        failure.ExceptionType.Should().Be("System.InvalidOperationException");
        failure.Message.Should().Be("outer failure");
        failure.StackTrace.Should().Contain("outer failure").And.Contain(nameof(ThrowNested))
            .And.Contain("System.IO.IOException: inner failure", "the inner exception usually says where the failure began");
    }

    [Fact]
    [Trait("Req", "INV-117")]
    public void Failure_OfAnyException_CanBeStored_LongTextsShortened_AndCharactersNoStoreCanKeepReplaced()
    {
        var failure = JobFailure.From(new InvalidOperationException("a\0b\uD800c" + new string('x', JobFailure.MaxMessageLength)));

        failure.Message.Should().StartWith("a\uFFFDb\uFFFDc").And.EndWith(" [truncated]");
        failure.Message.Length.Should().Be(JobFailure.MaxMessageLength);
        failure.StackTrace.Length.Should().BeLessThanOrEqualTo(JobFailure.MaxStackTraceLength);
        FluentActions.Invoking(() => new JobFailure(failure.ExceptionType, failure.Message, failure.StackTrace)).Should().NotThrow();

        // A pair at the cut stays whole: the cut moves before it.
        var paired = JobFailure.From(new InvalidOperationException(new string('x', JobFailure.MaxMessageLength - 13) + "\uD83D\uDE00" + new string('y', 50)));
        paired.Message.Should().EndWith("x [truncated]");
    }

    [Fact]
    [Trait("Req", "INV-117")]
    public void Failure_OfAnExceptionWhoseMembersThrow_IsStillStored_SayingWhatCouldNotBeRead()
    {
        var failure = JobFailure.From(new UnreadableException());

        failure.ExceptionType.Should().Be(typeof(UnreadableException).FullName);
        failure.Message.Should().Be("(The exception's message could not be read: System.InvalidOperationException.)");
        failure.StackTrace.Should().Be("(The exception's text could not be read: System.InvalidOperationException.)");
    }

    [Fact]
    [Trait("Req", "INV-117")]
    public void Failure_RefusesWhatNoStoreCanKeep()
    {
        FluentActions.Invoking(() => new JobFailure(" ", "m", "s")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new JobFailure("T", "a\0b", "s")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new JobFailure("T", "m", new string('s', JobFailure.MaxStackTraceLength + 1))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new JobFailure("T", null!, "s")).Should().Throw<ArgumentNullException>();
        new JobFailure("T", string.Empty, string.Empty).Message.Should().BeEmpty("an exception may have no message");
    }

    private static void ThrowNested()
    {
        try
        {
            throw new IOException("inner failure");
        }
        catch (IOException inner)
        {
            throw new InvalidOperationException("outer failure", inner);
        }
    }

    private sealed class UnreadableException : Exception
    {
        public override string Message => throw new InvalidOperationException("no message");

        public override string ToString() => throw new InvalidOperationException("no text");
    }
}
