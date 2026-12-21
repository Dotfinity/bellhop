using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Cancellation on the PostgreSQL store: a job that is not processing is cancelled at once, a processing one has its
/// request recorded, the request decides how its run can end, and an attempt whose handler ran on without its claim is
/// recorded. Times are the database's own; a test moves a stored time back to let the store's time pass.
/// </summary>
public sealed class CancellationStoreTests(PostgresServer server)
{
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _fiveMinutes = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> NotProcessing => new(JobState.Scheduled, JobState.Enqueued, JobState.Awaiting, JobState.Failed, JobState.Unroutable);

    private static JobClaim Claim(string node = "node-a") => new(node, ["default"], ["PlainJob"], _lease);

    private static NewJob Plain(int maxAttempts = 5) => new("PlainJob", "{}", "default", maxAttempts: maxAttempts);

    private static JobFailure Failure() =>
        new("System.InvalidOperationException", "it failed", "System.InvalidOperationException: it failed\n   at Somewhere()");

    [Theory]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(NotProcessing))]
    public async Task Cancel_OfAJobThatIsNotProcessing_CancelsItAtOnce_AndItNeverRuns(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = await InStateAsync(db, store, state);

        var cancellation = (await store.CancelJobAsync(id, "operator", Ct))!;

        (cancellation.PreviousState, cancellation.Changed, cancellation.Job.State, cancellation.Job.CancellationRequested)
            .Should().Be((state, true, JobState.Cancelled, false));
        var job = (await store.GetJobAsync(id, Ct))!;
        cancellation.Job.Should().BeEquivalentTo(job, "the call answers the job as it left it");
        (job.State, job.RetryAt, job.LeaseOwner).Should().Be((JobState.Cancelled, (DateTimeOffset?)null, (string?)null));
        var cancelled = (await store.GetJobHistoryAsync(id, Ct))![^1];
        (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node, cancelled.Failure, cancelled.Detachment).Should().Be(
            (state, JobState.Cancelled, JobTransitionReason.Cancelled, "operator", (JobFailure?)null, (AttemptDetachment?)null));

        await db.ExecuteAsync("UPDATE bellhop.jobs SET scheduled_at = scheduled_at - interval '2 days', retry_at = retry_at - interval '2 days'");
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted.Should().BeEmpty();
        (await store.ReturnUnroutableJobsAsync(new NodeHeartbeat("node-b", ["PlainJob"]), 10, Ct)).Should().BeEmpty();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("a cancelled job is never claimed");

        var again = (await store.CancelJobAsync(id, "operator", Ct))!;
        (again.PreviousState, again.Changed, again.Job.State).Should().Be((JobState.Cancelled, false, JobState.Cancelled));
        (await store.GetJobHistoryAsync(id, Ct))!.Count(t => t.Reason == JobTransitionReason.Cancelled).Should().Be(1, "repeating the cancel records nothing");
    }

    [Fact]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "TECH-37")]
    public async Task Cancel_OfAProcessingJob_RecordsTheRequestOnce_WithNoTransition_AndTheRunningNodeReadsIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var ids = new List<JobId>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add((await store.CreateJobAsync(Plain(), "client", Ct)).JobId);
            await store.ClaimJobAsync(Claim(), Ct);
        }

        var other = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var held = (await store.ClaimJobAsync(Claim("node-b"), Ct))!;
        var transitions = (await store.GetJobHistoryAsync(ids[2], Ct))!.Count;
        (await store.GetCancellationRequestsAsync("node-a", Ct)).Should().BeEmpty();

        var first = (await store.CancelJobAsync(ids[2], "operator", Ct))!;
        var again = (await store.CancelJobAsync(ids[2], "operator", Ct))!;
        await store.CancelJobAsync(ids[0], "operator", Ct);
        await store.CancelJobAsync(other, "operator", Ct);

        (first.PreviousState, first.Changed, first.Job.State, first.Job.CancellationRequested).Should().Be((JobState.Processing, true, JobState.Processing, true));
        (again.PreviousState, again.Changed, again.Job.State, again.Job.CancellationRequested).Should().Be((JobState.Processing, false, JobState.Processing, true));
        (await store.GetJobHistoryAsync(ids[2], Ct))!.Should().HaveCount(transitions, "a request is not a transition");
        (await store.GetCancellationRequestsAsync("node-a", Ct)).Should().Equal(ids[0], ids[2]);
        (await store.GetCancellationRequestsAsync("node-b", Ct)).Should().Equal(other);
        (await store.RenewLeaseAsync(other, held.LeaseToken, _lease, Ct)).Should().NotBeNull("the run still holds the job");

        (await store.MarkJobSucceededAsync(other, held.LeaseToken, "node-b", null, null, Ct)).Should().NotBeNull("a normal return still succeeds");
        (await store.GetCancellationRequestsAsync("node-b", Ct)).Should().BeEmpty();
        var succeeded = (await store.GetJobAsync(other, Ct))!;
        (succeeded.State, succeeded.CancellationRequested).Should().Be((JobState.Succeeded, true), "the request stays recorded");
        var finished = (await store.CancelJobAsync(other, "operator", Ct))!;
        (finished.PreviousState, finished.Changed, finished.Job.State).Should().Be((JobState.Succeeded, false, JobState.Succeeded));
        (await store.CancelJobAsync(new JobId("0000000000000009999"), "operator", Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-136")]
    [Trait("Req", "INV-117")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "TECH-37")]
    public async Task MarkCancelled_LandsOnlyForARequestedJobUnderItsToken_WithItsFailureAndParameters()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        var cursor = new Dictionary<string, string>(StringComparer.Ordinal) { ["cursor"] = "\"42\"" };

        (await store.MarkJobCancelledAsync(id, claimed.LeaseToken, "node-a", null, null, Ct)).Should().BeNull("no cancellation was requested");
        await store.CancelJobAsync(id, "operator", Ct);
        (await store.MarkJobCancelledAsync(id, "another-token", "node-a", null, null, Ct)).Should().BeNull();
        (await store.MarkJobCancelledAsync(id, claimed.LeaseToken, "node-a", Failure(), cursor, Ct)).Should().NotBeNull();
        (await store.MarkJobCancelledAsync(id, claimed.LeaseToken, "node-a", null, null, Ct)).Should().BeNull("repeating it changes nothing");

        var job = (await store.GetJobAsync(id, Ct))!;
        (job.State, job.Attempt, job.LeaseOwner, job.LeaseExpiresAt).Should().Be((JobState.Cancelled, 1, (string?)null, (DateTimeOffset?)null));
        job.Parameters.Should().Equal(cursor);
        var history = (await store.GetJobHistoryAsync(id, Ct))!;
        history.Should().HaveCount(3);
        var cancelled = history[^1];
        (cancelled.From, cancelled.To, cancelled.Reason, cancelled.Node).Should().Be((JobState.Processing, JobState.Cancelled, JobTransitionReason.Cancelled, "node-a"));
        cancelled.Failure.Should().BeEquivalentTo(Failure());
        (await store.RenewLeaseAsync(id, claimed.LeaseToken, _lease, Ct)).Should().BeNull();
        (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().BeNull();
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-131")]
    [Trait("Req", "TECH-37")]
    [InlineData(10, JobTransitionReason.Failed, false)]
    [InlineData(10, JobTransitionReason.Timeout, false)]
    [InlineData(null, JobTransitionReason.Timeout, false)]
    [InlineData(null, JobTransitionReason.AttemptsExhausted, true)]
    [InlineData(null, JobTransitionReason.RetryDeclined, true)]
    [InlineData(null, JobTransitionReason.PermanentFailure, true)]
    public async Task MarkFailed_ForARequestedJob_IsRefusedWhenItWouldRetryOrEndForItsTimeout_AndLandsWhenItDeadLettersOtherwise(
        int? retrySeconds, JobTransitionReason reason, bool lands)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        await store.CancelJobAsync(id, "operator", Ct);
        TimeSpan? delay = retrySeconds is { } s ? TimeSpan.FromSeconds(s) : null;

        var marked = await store.MarkJobFailedAsync(id, claimed.LeaseToken, "node-a", Failure(), delay, reason, null, Ct);

        (marked is not null).Should().Be(lands);
        var job = (await store.GetJobAsync(id, Ct))!;
        job.State.Should().Be(lands ? JobState.DeadLettered : JobState.Processing);
        (await store.GetJobHistoryAsync(id, Ct))!.Should().HaveCount(lands ? 3 : 2);
    }

    [Theory]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "SCN-122")]
    [Trait("Req", "TECH-37")]
    [InlineData(5, false, JobState.Enqueued)]
    [InlineData(5, true, JobState.Cancelled)]
    [InlineData(1, true, JobState.DeadLettered)]
    public async Task LeaseExpiry_CancelsARequestedJobWithAttemptsLeft_AndDeadLettersOneAtItsLastAttempt(int maxAttempts, bool requested, JobState expected)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(maxAttempts), "client", Ct)).JobId;
        await store.ClaimJobAsync(Claim(), Ct);
        if (requested)
        {
            await store.CancelJobAsync(id, "operator", Ct);
        }

        await db.MoveBackAsync(id, "lease_expires_at", 120);

        var recovered = await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);

        recovered.Should().ContainSingle().Which.Should().BeEquivalentTo(await store.GetJobAsync(id, Ct));
        (recovered[0].State, recovered[0].Attempt, recovered[0].LeaseOwner).Should().Be((expected, 1, (string?)null));
        var last = (await store.GetJobHistoryAsync(id, Ct))![^1];
        (last.From, last.To, last.Reason, last.Node).Should().Be((JobState.Processing, expected, JobTransitionReason.Interrupted, "node-b"));
        ((await store.ClaimJobAsync(Claim("node-b"), Ct)) is not null).Should().Be(expected == JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-140")]
    [Trait("Req", "TECH-37")]
    public async Task Release_OfARequestedJob_IsRefused()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        await store.CancelJobAsync(id, "operator", Ct);

        (await store.ReleaseJobAsync(id, claimed.LeaseToken, "node-a", Ct)).Should().BeFalse();

        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Processing);
    }

    [Fact]
    [Trait("Req", "REQ-191")]
    [Trait("Req", "SCN-125")]
    [Trait("Req", "TECH-37")]
    public async Task RecordDetachment_MarksTheClaimedTransitionOfThatAttempt_KeepsTheFirstRecord_AndFindsNothingForAnUnknownClaim()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var first = (await store.ClaimJobAsync(Claim(), Ct))!;
        await store.CancelJobAsync(id, "operator", Ct);
        await db.MoveBackAsync(id, "lease_expires_at", 120);
        await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
        var other = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var second = (await store.ClaimJobAsync(Claim(), Ct))!;
        var before = (await store.GetJobAsync(id, Ct))!;

        (await store.RecordDetachmentAsync(id, first.LeaseToken, AttemptDetachment.LeaseLost, Ct)).Should().BeTrue("found by its claim's token, though the job moved on");
        (await store.RecordDetachmentAsync(id, first.LeaseToken, AttemptDetachment.Abandoned, Ct)).Should().BeTrue();
        (await store.RecordDetachmentAsync(id, second.LeaseToken, AttemptDetachment.Abandoned, Ct)).Should().BeFalse("that claim was another job's");
        (await store.RecordDetachmentAsync(id, "not-a-claim", AttemptDetachment.Abandoned, Ct)).Should().BeFalse();
        (await store.RecordDetachmentAsync(new JobId("0000000000000009999"), first.LeaseToken, AttemptDetachment.Abandoned, Ct)).Should().BeFalse();

        (await store.GetJobAsync(id, Ct)).Should().BeEquivalentTo(before, "the record changes nothing else");
        var history = (await store.GetJobHistoryAsync(id, Ct))!;
        history.Select(t => (t.Reason, t.Detachment)).Should().Equal(
            (JobTransitionReason.Created, null),
            (JobTransitionReason.Claimed, AttemptDetachment.LeaseLost),
            (JobTransitionReason.Interrupted, null));
        (await store.GetJobHistoryAsync(other, Ct))!.Should().OnlyContain(t => t.Detachment == null);
    }

    [Fact]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-135")]
    [Trait("Req", "TECH-37")]
    public async Task CancelRacingTheClaim_EndsCancelledAndNeverClaimed_OrProcessingWithTheRequestRecorded()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        for (var round = 0; round < 30; round++)
        {
            var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
            using var start = new ManualResetEventSlim();

            var claim = Task.Run(() => { start.Wait(Ct); return store.ClaimJobAsync(Claim(), Ct); }, Ct);
            var cancel = Task.Run(() => { start.Wait(Ct); return store.CancelJobAsync(id, "operator", Ct); }, Ct);
            start.Set();
            var (claimed, cancellation) = (await claim, await cancel);

            var job = (await store.GetJobAsync(id, Ct))!;
            var history = (await store.GetJobHistoryAsync(id, Ct))!;
            if (claimed is null)
            {
                (job.State, cancellation!.PreviousState).Should().Be((JobState.Cancelled, JobState.Enqueued), $"round {round}");
                history.Should().NotContain(t => t.Reason == JobTransitionReason.Claimed, $"round {round}");
            }
            else
            {
                (job.State, job.CancellationRequested, cancellation!.PreviousState, cancellation.Job.State)
                    .Should().Be((JobState.Processing, true, JobState.Processing, JobState.Processing), $"round {round}: a held job is never cancelled outright");
                history.Should().NotContain(t => t.To == JobState.Cancelled, $"round {round}");
                (await store.MarkJobSucceededAsync(id, claimed.LeaseToken, "node-a", null, null, Ct)).Should().NotBeNull();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-190")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "TECH-37")]
    public async Task CancelRacingALeaseExpiryRecovery_WithAttemptsLeft_EndsCancelled_EitherWay()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        for (var round = 0; round < 30; round++)
        {
            var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
            await store.ClaimJobAsync(Claim(), Ct);
            await db.MoveBackAsync(id, "lease_expires_at", 120);
            using var start = new ManualResetEventSlim();

            var recover = Task.Run(() => { start.Wait(Ct); return store.RecoverExpiredLeasesAsync(10, "node-b", Ct); }, Ct);
            var cancel = Task.Run(() => { start.Wait(Ct); return store.CancelJobAsync(id, "operator", Ct); }, Ct);
            start.Set();
            var (recovered, cancellation) = (await recover, await cancel);
            if (recovered.Count == 0)
            {
                // The pass skipped the row the cancel had locked; the next pass, a PollInterval later, takes it back.
                cancellation!.PreviousState.Should().Be(JobState.Processing, $"round {round}");
                recovered = await store.RecoverExpiredLeasesAsync(10, "node-b", Ct);
            }

            (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Cancelled, $"round {round}");
            recovered.Should().ContainSingle($"round {round}");
            var last = (await store.GetJobHistoryAsync(id, Ct))![^1];
            (last.Reason, last.Node).Should().Be(
                cancellation!.PreviousState == JobState.Processing ? (JobTransitionReason.Interrupted, "node-b") : (JobTransitionReason.Cancelled, "operator"),
                $"round {round}");
        }
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-37")]
    public async Task CancellationCalls_RejectAnInvalidNodeOrReason_AndHonourCancellation()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.CancelJobAsync(null!, "operator", Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.CancelJobAsync(id, " ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.CancelJobAsync(id, "operator", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetCancellationRequestsAsync(" ", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.MarkJobCancelledAsync(id, claimed.LeaseToken, " ", null, null, Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.RecordDetachmentAsync(id, claimed.LeaseToken, (AttemptDetachment)7, Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();

        var job = (await store.GetJobAsync(id, Ct))!;
        (job.State, job.CancellationRequested).Should().Be((JobState.Processing, false));
    }

    /// <summary>A job brought into <paramref name="state"/> through the store, or by SQL for Awaiting, which no operation makes yet.</summary>
    private static async Task<JobId> InStateAsync(TestDatabase db, PostgreSqlJobStore store, JobState state)
    {
        switch (state)
        {
            case JobState.Scheduled:
                return (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromDays(1)), "client", Ct)).JobId;
            case JobState.Failed:
                var failing = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
                var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
                await store.MarkJobFailedAsync(failing, claimed.LeaseToken, "node-a", Failure(), TimeSpan.FromHours(1), JobTransitionReason.Failed, null, Ct);
                return failing;
            case JobState.Unroutable:
                var unroutable = (await store.CreateJobAsync(new NewJob("NobodyHandlesThis", "{}", "default"), "client", Ct)).JobId;
                await db.ExecuteAsync("UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 hour'");
                (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "sweeper", Ct)).Should().ContainSingle();
                return unroutable;
            case JobState.Awaiting:
                var awaiting = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
                await db.ExecuteAsync(string.Create(
                    CultureInfo.InvariantCulture,
                    $"UPDATE bellhop.jobs SET state = {(int)JobState.Awaiting} WHERE id = {long.Parse(awaiting.Value, CultureInfo.InvariantCulture)}"));
                return awaiting;
            default:
                return (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        }
    }
}
