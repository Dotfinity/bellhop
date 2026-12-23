using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Retention cleanup on the PostgreSQL store: a finished job past its state's retention goes with its history and index
/// entries, judged by the database's clock; a job in any other state, or one another session holds, stays; and callers
/// cleaning up at once remove each job once.
/// </summary>
public sealed class RetentionStoreTests(PostgresServer server)
{
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _week = TimeSpan.FromDays(7);
    private static readonly TimeSpan _month = TimeSpan.FromDays(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> FinishedStates => new(JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered);

    public static TheoryData<JobState> UnfinishedStates => new(
        JobState.Scheduled, JobState.Enqueued, JobState.Processing, JobState.Failed, JobState.Unroutable, JobState.Awaiting);

    [Theory]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "INV-119")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(FinishedStates))]
    public async Task ExpiredJob_IsRemovedWithItsHistoryAndIndexEntries_WhileOneShortOfItsRetentionStays(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var expired = await FinishedAsync(db, store, state, RetentionOf(state) + TimeSpan.FromMinutes(1));
        var kept = await FinishedAsync(db, store, state, RetentionOf(state) - TimeSpan.FromMinutes(1));
        await store.AddAsync(expired, IJobIndex.TagIndex, "team:billing", Ct);
        await store.AddAsync(expired, "correlation", "order-7", Ct);
        await store.AddAsync(kept, IJobIndex.TagIndex, "team:billing", Ct);
        var before = (await store.GetJobAsync(expired, Ct))!;

        var removed = await RemoveAsync(store);

        removed.Should().ContainSingle().Which.Should().BeEquivalentTo(before, "the call answers the job as it found it");
        (await store.GetJobAsync(expired, Ct)).Should().BeNull();
        (await store.GetJobHistoryAsync(expired, Ct)).Should().BeNull();
        (await db.ScalarAsync<long>(FormattableString.Invariant($"SELECT count(*) FROM bellhop.job_transitions WHERE job_id = {Number(expired)}"))).Should().Be(0);
        (await store.CountAsync("correlation", "order-7", Ct)).Should().Be(0);
        (await store.QueryAsync(IJobIndex.TagIndex, "team:billing", new JobIndexPage(10), Ct)).Should().Equal(kept);
        (await store.GetJobAsync(kept, Ct))!.State.Should().Be(state);
        (await RemoveAsync(store)).Should().BeEmpty("a job is removed once");
    }

    [Theory]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "INV-118")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(UnfinishedStates))]
    public async Task JobInAnyOtherState_IsNeverRemoved_HoweverOld(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = await InStateAsync(db, store, state);
        await db.ExecuteAsync("UPDATE bellhop.job_transitions SET at = at - interval '3000 days'");
        await db.ExecuteAsync("UPDATE bellhop.jobs SET created_at = created_at - interval '3000 days'");
        var before = (await store.GetJobAsync(id, Ct))!;

        (await store.RemoveExpiredJobsAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 100, "cleaner", Ct)).Jobs.Should().BeEmpty();

        (await store.GetJobAsync(id, Ct)).Should().BeEquivalentTo(before);
    }

    [Theory]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-104")]
    [Trait("Req", "TECH-37")]
    [MemberData(nameof(FinishedStates))]
    public async Task EachState_IsJudgedByItsOwnRetention(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var jobs = new Dictionary<JobState, JobId>();
        foreach (var finished in new[] { JobState.Succeeded, JobState.Cancelled, JobState.DeadLettered })
        {
            jobs[finished] = await FinishedAsync(db, store, finished, TimeSpan.FromDays(2));
        }

        var oneDay = TimeSpan.FromDays(1);
        var removed = (await store.RemoveExpiredJobsAsync(
            state == JobState.Succeeded ? oneDay : _week,
            state == JobState.Cancelled ? oneDay : _week,
            state == JobState.DeadLettered ? oneDay : _month,
            100,
            "cleaner",
            Ct)).Jobs;

        removed.Select(j => j.Id).Should().Equal(jobs[state]);
        foreach (var (other, id) in jobs.Where(pair => pair.Key != state))
        {
            (await store.GetJobAsync(id, Ct))!.State.Should().Be(other);
        }
    }

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "TECH-37")]
    public async Task RequeuedDeadLetterThatFailedAgain_CountsItsRetentionFromWhenItWasDeadLetteredLast()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = await FinishedAsync(db, store, JobState.DeadLettered, _month + TimeSpan.FromDays(5));
        (await store.RequeueJobAsync(id, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Failed(Failure(), null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();

        (await RemoveAsync(store)).Should().BeEmpty("it was dead-lettered again just now");

        await db.ExecuteAsync(FormattableString.Invariant(
            $"UPDATE bellhop.job_transitions SET at = at - interval '31 days' WHERE job_id = {Number(id)}"));
        (await RemoveAsync(store)).Select(j => j.Id).Should().Equal(id);
    }

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "TECH-37")]
    public async Task Call_RemovesAtMostMaxCount_ThoseThatFinishedLongestAgoFirst_WhateverTheirState_AndTheRestOnTheNextCalls()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        // Removal follows the finished-transitions index, oldest finish first across the states, so the order is by
        // finish time and no longer by id: walking ids made each pass read every job still kept.
        var succeededEightDaysAgo = await FinishedAsync(db, store, JobState.Succeeded, _week + TimeSpan.FromDays(1));
        var cancelledNineDaysAgo = await FinishedAsync(db, store, JobState.Cancelled, _week + TimeSpan.FromDays(2));
        var succeededTenDaysAgo = await FinishedAsync(db, store, JobState.Succeeded, _week + TimeSpan.FromDays(3));
        var deadLetteredThirtyOneDaysAgo = await FinishedAsync(db, store, JobState.DeadLettered, _month + TimeSpan.FromDays(1));
        var succeededElevenDaysAgo = await FinishedAsync(db, store, JobState.Succeeded, _week + TimeSpan.FromDays(4));

        (await store.RemoveExpiredJobsAsync(_week, _week, _month, 2, "cleaner", Ct)).Jobs.Select(j => j.Id)
            .Should().BeEquivalentTo([deadLetteredThirtyOneDaysAgo, succeededElevenDaysAgo]);
        (await store.RemoveExpiredJobsAsync(_week, _week, _month, 2, "cleaner", Ct)).Jobs.Select(j => j.Id)
            .Should().BeEquivalentTo([succeededTenDaysAgo, cancelledNineDaysAgo]);
        (await store.RemoveExpiredJobsAsync(_week, _week, _month, 2, "cleaner", Ct)).Jobs.Select(j => j.Id)
            .Should().Equal(succeededEightDaysAgo);
        (await store.RemoveExpiredJobsAsync(_week, _week, _month, 2, "cleaner", Ct)).Jobs.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    public async Task ExpiredJobAnotherSessionHolds_IsSkippedWithoutWaiting_AndStaysOnceThatSessionRequeuesIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var held = await FinishedAsync(db, store, JobState.DeadLettered, _month + TimeSpan.FromDays(1));
        var free = await FinishedAsync(db, store, JobState.DeadLettered, _month + TimeSpan.FromDays(1));
        await using var other = await db.OpenAsync();
        await using var change = await other.BeginTransactionAsync(Ct);
        await ExecuteAsync(other, FormattableString.Invariant($"SELECT id FROM bellhop.jobs WHERE id = {Number(held)} FOR UPDATE"));

        var removed = await RemoveAsync(store).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        removed.Select(j => j.Id).Should().Equal([free], "the held row is skipped, not waited for");
        await ExecuteAsync(other, FormattableString.Invariant(
            $"UPDATE bellhop.jobs SET state = {(int)JobState.Enqueued}, attempt = 0, enqueued_at = now() WHERE id = {Number(held)}"));
        await ExecuteAsync(other, FormattableString.Invariant(
            $"INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason) VALUES ({Number(held)}, {(int)JobState.DeadLettered}, {(int)JobState.Enqueued}, now(), 'operator', {(int)JobTransitionReason.Requeued})"));
        await change.CommitAsync(Ct);

        (await RemoveAsync(store)).Should().BeEmpty("a requeued job is never removed");
        (await store.GetJobAsync(held, Ct))!.State.Should().Be(JobState.Enqueued);
    }

    // A job requeued and finished again between the locking statement's snapshot and its lock is locked in its new
    // version, by its old history. No session can be held in that window, so the removing statement is given such ids
    // directly: it must decide on what is committed, not on what the locking statement saw.
    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    public async Task RemovingStatement_DecidesAgain_SoALockedJobThatIsNoLongerExpiredStays()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var expired = await FinishedAsync(db, store, JobState.Succeeded, _week + TimeSpan.FromDays(1));
        var finishedAgain = await FinishedAsync(db, store, JobState.Succeeded, TimeSpan.FromMinutes(1));
        var requeued = await FinishedAsync(db, store, JobState.DeadLettered, _month + TimeSpan.FromDays(1));
        (await store.RequeueJobAsync(requeued, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        await db.ExecuteAsync("UPDATE bellhop.jobs SET created_at = created_at - interval '60 days'");
        var sql = new StoreSql("bellhop");

        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand(sql.RemoveExpiredJobs, connection);
        command.Parameters.AddWithValue("succeeded_retention", _week);
        command.Parameters.AddWithValue("cancelled_retention", _week);
        command.Parameters.AddWithValue("dead_lettered_retention", _month);
        command.Parameters.AddWithValue("namespace", "default");
        command.Parameters.AddWithValue("ids", new[] { expired, finishedAgain, requeued }.Select(id => long.Parse(id.Value, CultureInfo.InvariantCulture)).ToArray());
        var removed = new List<long>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                removed.Add(reader.GetInt64(0));
            }
        }

        removed.Should().Equal(long.Parse(expired.Value, CultureInfo.InvariantCulture));
        (await store.GetJobAsync(finishedAgain, Ct))!.State.Should().Be(JobState.Succeeded, "it finished again a minute ago");
        (await store.GetJobAsync(requeued, Ct))!.State.Should().Be(JobState.Enqueued, "a requeued job is never removed");
    }

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "INV-118")]
    [Trait("Req", "REQ-164")]
    [Trait("Req", "TECH-37")]
    public async Task CallersOnSeveralNodesAtOnce_RemoveEachExpiredJobExactlyOnce()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var ids = new HashSet<JobId>();
        for (var i = 0; i < 60; i++)
        {
            ids.Add((await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId);
        }

        // Each job's one transition becomes its finish, as a run would record it.
        await db.ExecuteAsync(FormattableString.Invariant($"UPDATE bellhop.jobs SET state = {(int)JobState.Succeeded}"));
        await db.ExecuteAsync(FormattableString.Invariant(
            $"UPDATE bellhop.job_transitions SET to_state = {(int)JobState.Succeeded}, at = at - interval '8 days'"));
        await using var second = db.CreateStore();
        await using var third = db.CreateStore();
        IJobStore[] stores = [store, second, third];
        using var start = new ManualResetEventSlim();

        var callers = stores.Select(caller => Task.Run(
            async () =>
            {
                start.Wait(Ct);
                var mine = new List<JobId>();
                while (await caller.RemoveExpiredJobsAsync(_week, _week, _month, 4, "cleaner", Ct) is { Jobs: { Count: > 0 } batch })
                {
                    mine.AddRange(batch.Select(j => j.Id));
                }

                return mine;
            },
            Ct)).ToList();
        start.Set();
        var removed = (await Task.WhenAll(callers)).SelectMany(mine => mine).ToList();

        removed.Should().OnlyHaveUniqueItems("no job is removed twice").And.BeEquivalentTo(ids);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_transitions")).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-37")]
    public async Task Call_RejectsARetentionThatIsNotPositiveAndACountBelowOne_AndHonoursCancellation()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var id = await FinishedAsync(db, store, JobState.Succeeded, _month);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.RemoveExpiredJobsAsync(TimeSpan.Zero, _week, _month, 1, "cleaner", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredJobsAsync(_week, -_week, _month, 1, "cleaner", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredJobsAsync(_week, _week, TimeSpan.Zero, 1, "cleaner", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredJobsAsync(_week, _week, _month, 0, "cleaner", Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RemoveExpiredJobsAsync(_week, _week, _month, 1, "cleaner", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await store.GetJobAsync(id, Ct)).Should().NotBeNull("a refused or cancelled call removes nothing");
    }

    private static async Task<IReadOnlyList<JobInfo>> RemoveAsync(PostgreSqlJobStore store) => (await store.RemoveExpiredJobsAsync(_week, _week, _month, 100, "cleaner", Ct)).Jobs;

    private static TimeSpan RetentionOf(JobState state) => state == JobState.DeadLettered ? _month : _week;

    private static JobClaim Claim(string queue = "default", string name = "PlainJob") => new("node-a", [queue], [name], _lease);

    private static JobFailure Failure() =>
        new("System.InvalidOperationException", "it failed", "System.InvalidOperationException: it failed\n   at Somewhere()");

    private static string Number(JobId id) => long.Parse(id.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>A job run once into <paramref name="state"/>, with its whole history moved <paramref name="ago"/> back.</summary>
    private static async Task<JobId> FinishedAsync(TestDatabase db, PostgreSqlJobStore store, JobState state, TimeSpan ago)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", maxAttempts: 1), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        claimed.Job.Id.Should().Be(id);
        if (state == JobState.Cancelled)
        {
            await store.CancelJobAsync(id, "operator", Ct);
        }

        var ended = state switch
        {
            JobState.Succeeded => await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct),
            JobState.Cancelled => await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Cancelled(), Ct),
            JobState.DeadLettered => await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Failed(Failure(), null, JobTransitionReason.AttemptsExhausted), Ct),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Not a finished state."),
        };
        ended.Should().NotBeNull();
        await db.ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE bellhop.job_transitions SET at = at - interval '{(long)ago.TotalSeconds} seconds' WHERE job_id = {Number(id)}"));
        return id;
    }

    /// <summary>A job brought into <paramref name="state"/> through the store, or by SQL for Awaiting, which no operation makes yet.</summary>
    private static async Task<JobId> InStateAsync(TestDatabase db, PostgreSqlJobStore store, JobState state)
    {
        switch (state)
        {
            case JobState.Scheduled:
                return (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromDays(1)), "client", Ct)).JobId;
            case JobState.Unroutable:
                var unroutable = (await store.CreateJobAsync(new NewJob("NobodyHandlesThis", "{}", "default"), "client", Ct)).JobId;
                await db.ExecuteAsync("UPDATE bellhop.jobs SET enqueued_at = enqueued_at - interval '1 hour'");
                (await store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), 10, "sweeper", Ct)).Should().ContainSingle();
                return unroutable;
            case JobState.Awaiting:
                var awaiting = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
                await db.ExecuteAsync(FormattableString.Invariant($"UPDATE bellhop.jobs SET state = {(int)JobState.Awaiting} WHERE id = {Number(awaiting)}"));
                return awaiting;
            case JobState.Enqueued:
                return (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        }

        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(Claim(), Ct))!;
        if (state == JobState.Failed)
        {
            (await store.EndRunAsync(id, claimed.LeaseToken, "node-a", RunOutcome.Failed(Failure(), TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        }

        (await store.GetJobAsync(id, Ct))!.State.Should().Be(state);
        return id;
    }
}
