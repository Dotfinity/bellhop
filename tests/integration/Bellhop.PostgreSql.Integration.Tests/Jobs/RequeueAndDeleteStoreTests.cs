using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Requeue and delete on the PostgreSQL store: a finished job is requeued as a fresh start and anything else refused,
/// the dead letters a bulk requeue matches are read page by page, and a job in any state but processing is deleted with
/// its history and index entries. Each call locks the row first, so a call that waits behind another session's change
/// to the row decides on the row as that change left it. Times are the database's own.
/// </summary>
public sealed class RequeueAndDeleteStoreTests(PostgresServer server)
{
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _fiveMinutes = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> FinishedStates => new(JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled);

    public static TheoryData<JobState> UnfinishedStates => new(
        JobState.Scheduled, JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.Unroutable, JobState.Awaiting);

    public static TheoryData<JobState> Deletable => new(
        JobState.Scheduled, JobState.Enqueued, JobState.Failed, JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled,
        JobState.Unroutable, JobState.Awaiting);

    private static JobClaim Claim(string node = "node-a", string queue = "default", string name = "PlainJob") => new(node, [queue], [name], _lease);

    private static NewJob Plain(int maxAttempts = 5) => new("PlainJob", "{}", "default", maxAttempts: maxAttempts);

    private static JobFailure Failure() =>
        new("System.InvalidOperationException", "it failed", "System.InvalidOperationException: it failed\n   at Somewhere()");

    [Theory]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-143")]
    [Trait("Req", "SCN-112")]
    [Trait("Req", "INV-116")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(FinishedStates))]
    public async Task Requeue_OfAFinishedJob_EnqueuesItAgainAtAttemptZero_WithTheRequestCleared_AfterItsHistory_AndItIsClaimedAtAttemptOne(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = await InStateAsync(db, store, state);
        var before = (await store.GetJobAsync(id, Ct))!;
        var history = (await store.GetJobHistoryAsync(id, Ct))!;
        before.CancellationRequested.Should().BeTrue("the request was recorded during the last run");

        var requeue = (await store.RequeueJobAsync(id, "operator", null, Ct))!;

        (requeue.Outcome, requeue.PreviousState, requeue.KeyHolderId).Should().Be((JobRequeueOutcome.Requeued, state, (JobId?)null));
        var job = (await store.GetJobAsync(id, Ct))!;
        requeue.Job.Should().BeEquivalentTo(job, "the call answers the job as it left it");
        (job.State, job.Attempt, job.CancellationRequested, job.RetryAt, job.LeaseOwner, job.LeaseExpiresAt)
            .Should().Be((JobState.Enqueued, 0, false, (DateTimeOffset?)null, (string?)null, (DateTimeOffset?)null));
        job.Should().BeEquivalentTo(before, o => o.Excluding(j => j.State).Excluding(j => j.Attempt).Excluding(j => j.CancellationRequested));
        var after = (await store.GetJobHistoryAsync(id, Ct))!;
        after.Take(history.Count).Should().BeEquivalentTo(history, o => o.WithStrictOrdering());
        var requeued = after.Should().HaveCount(history.Count + 1).And.Subject.Last();
        (requeued.From, requeued.To, requeued.Reason, requeued.Node).Should().Be((state, JobState.Enqueued, JobTransitionReason.Requeued, "operator"));

        var claimed = (await store.ClaimJobAsync(Claim("node-b"), Ct))!;
        (claimed.Job.Id, claimed.Job.Attempt, claimed.Job.CancellationRequested).Should().Be((id, 1, false));
        (await store.GetCancellationRequestsAsync("node-b", Ct)).Should().BeEmpty("the earlier request is gone");
    }

    [Theory]
    [Trait("Req", "INV-129")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(UnfinishedStates))]
    public async Task Requeue_OfAJobThatIsNotFinished_IsRefused_AndLeavesItUnchanged(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = await InStateAsync(db, store, state);
        var before = (await store.GetJobAsync(id, Ct))!;
        var transitions = (await store.GetJobHistoryAsync(id, Ct))!.Count;

        var requeue = (await store.RequeueJobAsync(id, "operator", null, Ct))!;

        (requeue.Outcome, requeue.PreviousState).Should().Be((JobRequeueOutcome.StateRefused, state));
        requeue.Job.Should().BeEquivalentTo(before);
        (await store.GetJobAsync(id, Ct)).Should().BeEquivalentTo(before);
        (await store.GetJobHistoryAsync(id, Ct))!.Should().HaveCount(transitions);
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "INV-129")]
    [Trait("Req", "TECH-37")]
    public async Task Requeue_WithARequiredState_RefusesAnotherFinishedState_AndAnUnknownIdIsNull()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var succeeded = await InStateAsync(db, store, JobState.Succeeded);

        var refused = (await store.RequeueJobAsync(succeeded, "operator", JobState.DeadLettered, Ct))!;

        (refused.Outcome, refused.PreviousState, refused.Job.State).Should().Be((JobRequeueOutcome.StateRefused, JobState.Succeeded, JobState.Succeeded));
        (await store.RequeueJobAsync(succeeded, "operator", JobState.Succeeded, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await store.RequeueJobAsync(new JobId("0000000000000009999"), "operator", null, Ct)).Should().BeNull();
        (await store.RequeueJobAsync(new JobId("not-a-number"), "operator", null, Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-37")]
    public async Task RequeueAndDelete_RejectInvalidArguments_AndHonourCancellation()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = await InStateAsync(db, store, JobState.DeadLettered);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.RequeueJobAsync(null!, "operator", null, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.RequeueJobAsync(id, " ", null, Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.RequeueJobAsync(id, "operator", JobState.Failed, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RequeueJobAsync(id, "operator", null, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.QueryDeadLetteredJobsAsync(null!, new JobIndexPage(10), Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(10), cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.DeleteJobAsync(null!, "operator", Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.DeleteJobAsync(id, "operator", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.DeadLettered);
    }

    [Fact]
    [Trait("Req", "INV-129")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "TECH-37")]
    public async Task RequeuesOfOneJobAtOnce_RequeueItOnce_AndRefuseTheRest()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        for (var round = 0; round < 20; round++)
        {
            var id = await DeadLetterAsync(db, store);
            using var start = new ManualResetEventSlim();

            var requeues = Enumerable.Range(0, 3)
                .Select(n => Task.Run(() => { start.Wait(Ct); return store.RequeueJobAsync(id, $"node-{n}", null, Ct); }, Ct))
                .ToList();
            start.Set();
            var results = await Task.WhenAll(requeues);

            results.Count(r => r!.Outcome == JobRequeueOutcome.Requeued).Should().Be(1, $"round {round}");
            results.Where(r => r!.Outcome != JobRequeueOutcome.Requeued).Should().AllSatisfy(r => r!.PreviousState.Should().Be(JobState.Enqueued));
            (await store.GetJobHistoryAsync(id, Ct))!.Count(t => t.Reason == JobTransitionReason.Requeued).Should().Be(1, $"round {round}");
            (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(id);
        }
    }

    [Fact]
    [Trait("Req", "INV-129")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "TECH-37")]
    public async Task Requeue_WaitingBehindAnotherSessionsChangeToTheRow_DecidesOnTheRowAsThatChangeLeftIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = await DeadLetterAsync(db, store);
        await using var other = await db.OpenAsync();
        await using var change = await other.BeginTransactionAsync(Ct);
        await ExecuteAsync(other, FormattableString.Invariant($"UPDATE bellhop.jobs SET state = {(int)JobState.Enqueued}, attempt = 0 WHERE id = {Number(id)}"));

        var requeue = Task.Run(() => store.RequeueJobAsync(id, "operator", JobState.DeadLettered, Ct), Ct);
        await WaitUntilBlockedAsync(db, "the requeue waits for the other session's row lock");
        await change.CommitAsync(Ct);
        var result = (await requeue)!;

        (result.Outcome, result.PreviousState).Should().Be((JobRequeueOutcome.StateRefused, JobState.Enqueued), "the row was no longer dead-lettered");
        (await store.GetJobHistoryAsync(id, Ct))!.Should().NotContain(t => t.Reason == JobTransitionReason.Requeued);
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "TECH-37")]
    public async Task QueryDeadLettered_ReadsOnlyTheDeadLettersThatMatchEveryCriterion_InAscendingIdPages()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var a = await DeadLetterAsync(db, store, tag: "team:billing", hoursAgo: 4);
        var b = await DeadLetterAsync(db, store, name: "send-welcome-email", queue: "mail", hoursAgo: 3);
        var c = await DeadLetterAsync(db, store, name: "welcome-email", tag: "team:billing", hoursAgo: 2);
        var d = await DeadLetterAsync(db, store, queue: "mail", tag: "team:ops", hoursAgo: 1);
        var succeeded = await InStateAsync(db, store, JobState.Succeeded);
        await store.AddAsync(succeeded, IJobIndex.TagIndex, "team:billing", Ct);
        await store.AddAsync(b, "correlation", "team:billing", Ct);
        var now = await db.NowAsync();

        (await QueryAsync(store, new DeadLetterQuery())).Should().Equal(a, b, c, d);
        (await QueryAsync(store, new DeadLetterQuery(deadLetteredFrom: DateTimeOffset.MinValue, deadLetteredBefore: DateTimeOffset.MaxValue)))
            .Should().Equal([a, b, c, d], "the widest range, which the client's documented requeue-all filter uses, matches them all");
        (await QueryAsync(store, new DeadLetterQuery(names: ["PlainJob"]))).Should().Equal(a, d);
        (await QueryAsync(store, new DeadLetterQuery(names: ["send-welcome-email", "welcome-email"]))).Should().Equal(b, c);
        (await QueryAsync(store, new DeadLetterQuery(queue: "mail"))).Should().Equal(b, d);
        (await QueryAsync(store, new DeadLetterQuery(tag: "team:billing"))).Should().Equal(a, c);
        (await QueryAsync(store, new DeadLetterQuery(tag: "team"))).Should().BeEmpty();
        (await QueryAsync(store, new DeadLetterQuery(deadLetteredFrom: now.AddHours(-2.5)))).Should().Equal(c, d);
        (await QueryAsync(store, new DeadLetterQuery(deadLetteredBefore: now.AddHours(-2.5)))).Should().Equal(a, b);
        (await QueryAsync(store, new DeadLetterQuery(queue: "default", tag: "team:billing", deadLetteredFrom: now.AddHours(-3)))).Should().Equal(c);

        var first = await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(3), Ct);
        var second = await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(3, first[^1]), Ct);
        first.Should().Equal(a, b, c);
        second.Should().Equal([d], "fewer than the page size, so no more follow");
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "REQ-101")]
    [Trait("Req", "TECH-37")]
    public async Task BulkRequeueThroughTheClient_RequeuesEveryMatchingDeadLetter_ByAnyOfItsNames_AndCountsThem()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var welcome = await DeadLetterAsync(db, store, name: "send-welcome-email");
        var alias = await DeadLetterAsync(db, store, name: "welcome-email");
        var plain = await DeadLetterAsync(db, store);
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());

        var result = await node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Name = "SendWelcome" }, Ct);

        result.Should().Be(new DeadLetterRequeueResult(2, 0, 0));
        (await store.GetJobAsync(welcome, Ct))!.State.Should().Be(JobState.Enqueued);
        (await store.GetJobAsync(alias, Ct))!.State.Should().Be(JobState.Enqueued);
        (await store.GetJobAsync(plain, Ct))!.State.Should().Be(JobState.DeadLettered);
        (await node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Name = "SendWelcome" }, Ct))
            .Should().Be(new DeadLetterRequeueResult(0, 0, 0), "requeued jobs are no longer dead-lettered");
    }

    [Theory]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(Deletable))]
    public async Task Delete_OfAJobInAnyStateButProcessing_RemovesItWithItsHistoryAndIndexEntries(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = await InStateAsync(db, store, state);
        var bystander = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "elsewhere"), "client", Ct)).JobId;
        await store.AddAsync(id, IJobIndex.TagIndex, "team:billing", Ct);
        await store.AddAsync(id, "correlation", "order-7", Ct);
        await store.AddAsync(bystander, IJobIndex.TagIndex, "team:billing", Ct);
        var before = (await store.GetJobAsync(id, Ct))!;

        var found = (await store.DeleteJobAsync(id, "operator", Ct))?.Job;

        found.Should().BeEquivalentTo(before, "the call answers the job as it found it");
        (await store.GetJobAsync(id, Ct)).Should().BeNull();
        (await store.GetJobHistoryAsync(id, Ct)).Should().BeNull();
        (await db.ScalarAsync<long>(FormattableString.Invariant($"SELECT count(*) FROM bellhop.job_transitions WHERE job_id = {Number(id)}"))).Should().Be(0);
        (await store.QueryAsync(IJobIndex.TagIndex, "team:billing", new JobIndexPage(10), Ct)).Should().Equal(bystander);
        (await store.CountAsync("correlation", "order-7", Ct)).Should().Be(0);
        (await store.GetJobAsync(bystander, Ct)).Should().NotBeNull();
        (await store.DeleteJobAsync(id, "operator", Ct)).Should().BeNull("repeating the delete finds no job");

        await db.ExecuteAsync("UPDATE bellhop.jobs SET scheduled_at = scheduled_at - interval '2 days', retry_at = retry_at - interval '2 days'");
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted.Should().BeEmpty("nothing is left to promote");
        (await store.ReturnUnroutableJobsAsync(new NodeHeartbeat("node-b", ["PlainJob", "NobodyHandlesThis"]), 10, Ct)).Should().BeEmpty();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("nothing is left to claim");
        (await store.CreateJobAsync(Plain(), "client", Ct)).JobId.Should().NotBe(id, "a deleted job's id is never given to another job");
    }

    [Theory]
    [Trait("Req", "INV-130")]
    [Trait("Req", "TECH-37")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_OfAProcessingJob_LeavesItUnchanged_AndItsRunEndsAsUsual(bool requested)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        await store.AddAsync(id, IJobIndex.TagIndex, "team:billing", Ct);
        if (requested)
        {
            await store.CancelJobAsync(id, "operator", Ct);
        }

        var before = (await store.GetJobAsync(id, Ct))!;
        var transitions = (await store.GetJobHistoryAsync(id, Ct))!.Count;

        var found = (await store.DeleteJobAsync(id, "operator", Ct))!.Job;

        found.State.Should().Be(JobState.Processing);
        (await store.GetJobAsync(id, Ct)).Should().BeEquivalentTo(before);
        (await store.GetJobHistoryAsync(id, Ct))!.Should().HaveCount(transitions);
        (await store.CountAsync(IJobIndex.TagIndex, "team:billing", Ct)).Should().Be(1, "the job's index entries stay with it");
        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull("its handler's outcome is written as usual");
        (await store.DeleteJobAsync(id, "operator", Ct))!.Job.State.Should().Be(JobState.Succeeded, "once it has left processing it is deleted");
        (await store.GetJobAsync(id, Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "INV-130")]
    [Trait("Req", "TECH-37")]
    public async Task DeleteRacingTheClaim_EndsRemovedAndNeverClaimed_OrProcessingAndRefused()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        for (var round = 0; round < 30; round++)
        {
            var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
            using var start = new ManualResetEventSlim();

            var claim = Task.Run(() => { start.Wait(Ct); return store.ClaimJobAsync(Claim(), Ct); }, Ct);
            var delete = Task.Run(() => { start.Wait(Ct); return store.DeleteJobAsync(id, "operator", Ct); }, Ct);
            start.Set();
            var (claimed, found) = (await claim, await delete);

            if (claimed is null)
            {
                found!.Job.State.Should().Be(JobState.Enqueued, $"round {round}");
                (await store.GetJobAsync(id, Ct)).Should().BeNull($"round {round}");
            }
            else
            {
                (claimed.Job.Id, found!.Job.State).Should().Be((id, JobState.Processing), $"round {round}: a claimed job is never removed");
                (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull($"round {round}");
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-130")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-37")]
    public async Task Delete_WaitingBehindAClaimThatLocksTheRow_IsRefused_OnceTheClaimCommits()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        await using var claimer = await db.OpenAsync();
        await using var claim = await claimer.BeginTransactionAsync(Ct);
        await ExecuteAsync(claimer, FormattableString.Invariant($"UPDATE bellhop.jobs SET state = {(int)JobState.Processing}, attempt = 1 WHERE id = {Number(id)}"));

        var delete = Task.Run(() => store.DeleteJobAsync(id, "operator", Ct), Ct);
        await WaitUntilBlockedAsync(db, "the delete waits for the claim's row lock");
        await claim.CommitAsync(Ct);
        var found = (await delete)!.Job;

        found.State.Should().Be(JobState.Processing, "the delete decides on the row as the committed claim left it");
        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Processing);
        (await store.GetJobHistoryAsync(id, Ct)).Should().NotBeNull();
    }

    [Fact]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-37")]
    public async Task Delete_WaitingBehindAChangeThatRollsBack_RemovesTheJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        await using var claimer = await db.OpenAsync();
        await using var claim = await claimer.BeginTransactionAsync(Ct);
        await ExecuteAsync(claimer, FormattableString.Invariant($"UPDATE bellhop.jobs SET state = {(int)JobState.Processing}, attempt = 1 WHERE id = {Number(id)}"));

        var delete = Task.Run(() => store.DeleteJobAsync(id, "operator", Ct), Ct);
        await WaitUntilBlockedAsync(db, "the delete waits for the row lock");
        await claim.RollbackAsync(Ct);
        var found = (await delete)!.Job;

        found.State.Should().Be(JobState.Enqueued);
        (await store.GetJobAsync(id, Ct)).Should().BeNull();
    }

    private static Task<IReadOnlyList<JobId>> QueryAsync(PostgreSqlJobStore store, DeadLetterQuery query) =>
        store.QueryDeadLetteredJobsAsync(query, new JobIndexPage(JobIndexPage.MaxSize), Ct);

    private static string Number(JobId id) => long.Parse(id.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Waits until a session of the test's database waits for a lock.</summary>
    private static Task WaitUntilBlockedAsync(TestDatabase db, string what) =>
        Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            what);

    /// <summary>
    /// A job dead-lettered at its only attempt, with a cancellation request recorded during that run, whose latest
    /// transition is moved <paramref name="hoursAgo"/> hours back.
    /// </summary>
    private static async Task<JobId> DeadLetterAsync(
        TestDatabase db, PostgreSqlJobStore store, string name = "PlainJob", string queue = "default", string? tag = null, int hoursAgo = 0)
    {
        var id = (await store.CreateJobAsync(new NewJob(name, "{}", queue, maxAttempts: 1), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(queue: queue, name: name), Ct))!;
        claimed.Job.Id.Should().Be(id);
        await store.CancelJobAsync(id, "operator", Ct);
        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Failed(Failure(), null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
        if (tag is not null)
        {
            await store.AddAsync(id, IJobIndex.TagIndex, tag, Ct);
        }

        if (hoursAgo > 0)
        {
            await db.ExecuteAsync(FormattableString.Invariant(
                $"UPDATE bellhop.job_transitions SET at = at - interval '{hoursAgo} hours' WHERE job_id = {Number(id)}"));
        }

        return id;
    }

    /// <summary>
    /// A job brought into <paramref name="state"/> through the store, or by SQL for Awaiting, which no operation makes
    /// yet. A finished job has a cancellation request recorded during its last run.
    /// </summary>
    private static async Task<JobId> InStateAsync(TestDatabase db, PostgreSqlJobStore store, JobState state)
    {
        switch (state)
        {
            case JobState.Scheduled:
                return (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromDays(1)), "client", Ct)).JobId;
            case JobState.Unroutable:
                var unroutable = (await store.CreateJobAsync(new NewJob("NobodyHandlesThis", "{}", "default"), "client", Ct)).JobId;
                await db.ExecuteAsync("UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 hour'");
                (await store.MarkUnroutableJobsAsync(_fiveMinutes, _fiveMinutes, 10, "sweeper", Ct)).Should().ContainSingle();
                return unroutable;
            case JobState.Awaiting:
                var awaiting = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
                await db.ExecuteAsync(FormattableString.Invariant($"UPDATE bellhop.jobs SET state = {(int)JobState.Awaiting} WHERE id = {Number(awaiting)}"));
                return awaiting;
            case JobState.Enqueued:
                return (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
            case JobState.DeadLettered:
                return await DeadLetterAsync(db, store);
        }

        var id = (await store.CreateJobAsync(Plain(), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        if (state is JobState.Succeeded or JobState.Cancelled)
        {
            await store.CancelJobAsync(id, "operator", Ct);
        }

        var ended = state switch
        {
            JobState.Processing => true,
            JobState.Failed => await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Failed(Failure(), TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct) is not null,
            JobState.Succeeded => await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct) is not null,
            JobState.Cancelled => await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Cancelled(), Ct) is not null,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "No run ends in this state."),
        };
        ended.Should().BeTrue();
        (await store.GetJobAsync(id, Ct))!.State.Should().Be(state);
        return id;
    }
}
