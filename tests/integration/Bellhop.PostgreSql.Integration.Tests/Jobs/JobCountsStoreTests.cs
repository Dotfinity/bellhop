using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// The PostgreSQL store's job counts, which the dashboard's overview reads: every state's count, and the successes and
/// failed attempts of the window before the database's now(), with jobs moved through the store's own operations.
/// </summary>
public sealed class JobCountsStoreTests(PostgresServer server)
{
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _microsecond = TimeSpan.FromMicroseconds(1);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-37")]
    public async Task EmptyStore_CountsEveryStateAsZero_AtTheDatabasesTime()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var migrated = await db.CreateMigratedStoreAsync();
        var now = await FrozenNow.InstallAsync(db);
        await using var store = now.CreateStore();

        var counts = await store.GetJobCountsAsync(_window, Ct);

        counts.ByState.Keys.Should().BeEquivalentTo(Enum.GetValues<JobState>(), "a missing state never stands for none");
        counts.ByState.Values.Should().AllSatisfy(count => count.Should().Be(0));
        (counts.Succeeded, counts.FailedAttempts, counts.Window).Should().Be((0L, 0L, _window));
        counts.At.Should().Be(now.At, "the counts carry the database's now()");
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-37")]
    public async Task JobsInEveryState_AreEachCountedInTheirState()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var states = Enum.GetValues<JobState>();

        // A different number of jobs in each state, so a count read from another state shows.
        for (var i = 0; i < states.Length; i++)
        {
            for (var n = 0; n <= i; n++)
            {
                await PostgresJobs.InStateAsync(db, store, states[i]);
            }
        }

        var counts = await store.GetJobCountsAsync(_window, Ct);

        foreach (var (state, i) in states.Select((s, i) => (s, i)))
        {
            counts.ByState[state].Should().Be(i + 1, "{0} jobs were moved to {1}", i + 1, state);
        }

        counts.Succeeded.Should().Be(Array.IndexOf(states, JobState.Succeeded) + 1);
        counts.FailedAttempts.Should().Be(Array.IndexOf(states, JobState.Failed) + Array.IndexOf(states, JobState.DeadLettered) + 2);
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-37")]
    public async Task TheWindow_HoldsTransitionsLaterThanItsStart_AndNotLaterThanNow_SoOneExactlyAtItsStartIsOut()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await PostgresJobs.InStateAsync(db, store, JobState.Succeeded);
        await PostgresJobs.InStateAsync(db, store, JobState.DeadLettered);
        var succeededAt = await db.ScalarAsync<DateTimeOffset>($"SELECT at FROM bellhop.job_transitions WHERE to_state = {(int)JobState.Succeeded}");
        var failedAt = await db.ScalarAsync<DateTimeOffset>($"SELECT at FROM bellhop.job_transitions WHERE to_state = {(int)JobState.DeadLettered}");
        await using var frozen = await FrozenStoreAsync(db);

        (await frozen.CountsAtAsync(succeededAt)).Succeeded.Should().Be(1, "now() itself is in the window");
        (await frozen.CountsAtAsync(succeededAt + _window - _microsecond)).Succeeded.Should().Be(1, "still later than the window's start");
        (await frozen.CountsAtAsync(succeededAt + _window)).Succeeded.Should().Be(0, "exactly at the window's start is out");
        (await frozen.CountsAtAsync(succeededAt - _microsecond)).Succeeded.Should().Be(0, "a transition later than now() is out");

        (await frozen.CountsAtAsync(failedAt + _window - _microsecond)).FailedAttempts.Should().Be(1);
        (await frozen.CountsAtAsync(failedAt + _window)).FailedAttempts.Should().Be(0, "exactly at the window's start is out");
        (await frozen.CountsAtAsync(failedAt + _window)).At.Should().Be(failedAt + _window, "the counts carry the database's now()");
    }

    public static TheoryData<JobTransitionReason> FailedAttemptReasons =>
    [
        JobTransitionReason.Failed,
        JobTransitionReason.AttemptsExhausted,
        JobTransitionReason.RetryDeclined,
        JobTransitionReason.PermanentFailure,
        JobTransitionReason.Timeout,
        JobTransitionReason.InlineFailure,
        JobTransitionReason.Interrupted,
    ];

    [Theory]
    [MemberData(nameof(FailedAttemptReasons))]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-37")]
    public async Task FailedAttempts_CountsAnAttemptEndedFor(JobTransitionReason reason)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var (id, leaseToken) = await ClaimedAsync(store);
        if (reason == JobTransitionReason.Interrupted)
        {
            await db.MoveBackAsync(id, "lease_expires_at", 120);
            (await store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Should().ContainSingle();
        }
        else
        {
            var retryDelay = reason is JobTransitionReason.Failed or JobTransitionReason.Timeout ? TimeSpan.FromHours(1) : (TimeSpan?)null;
            (await store.MarkJobFailedAsync(id, leaseToken, "node-a", _failure, retryDelay, reason, null, Ct)).Should().NotBeNull();
        }

        (await store.GetJobHistoryAsync(id, Ct))![^1].Reason.Should().Be(reason, "the attempt ended for that reason");

        var counts = await store.GetJobCountsAsync(_window, Ct);

        (counts.FailedAttempts, counts.Succeeded).Should().Be((1L, 0L));
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-37")]
    public async Task FailedAttempts_LeavesOutAttemptsGivenBackAtShutdown_AndCancellations()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var (id, leaseToken) = await ClaimedAsync(store);
        (await store.ReleaseJobAsync(id, leaseToken, "node-a", Ct)).Should().BeTrue();
        var again = (await store.ClaimJobAsync(new JobClaim("node-a", ["counted"], ["PlainJob"], PostgresJobs.Lease), Ct))!;
        (await store.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
        (await store.MarkJobCancelledAsync(id, again.LeaseToken, "node-a", null, null, Ct)).Should().NotBeNull();
        await PostgresJobs.InStateAsync(db, store, JobState.Cancelled);
        await PostgresJobs.InStateAsync(db, store, JobState.Unroutable);
        (await store.GetJobHistoryAsync(id, Ct))!.Select(t => t.Reason).Should().Contain([JobTransitionReason.Shutdown, JobTransitionReason.Cancelled]);

        var counts = await store.GetJobCountsAsync(TimeSpan.FromDays(1), Ct);

        (counts.FailedAttempts, counts.Succeeded).Should().Be((0L, 0L));
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-37")]
    public async Task AWindowLongerThanTheWholeHistory_CountsAllOfIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await PostgresJobs.InStateAsync(db, store, JobState.Succeeded);
        await PostgresJobs.InStateAsync(db, store, JobState.DeadLettered);
        await db.ExecuteAsync("UPDATE bellhop.job_transitions SET at = at - interval '100 years'");

        var counts = await store.GetJobCountsAsync(TimeSpan.MaxValue, Ct);

        (counts.Succeeded, counts.FailedAttempts, counts.Window).Should().Be((1L, 1L, TimeSpan.MaxValue));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [Trait("Req", "REQ-307")]
    public async Task AWindowThatIsNotPositive_IsRefused(long ticks)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        var count = () => store.GetJobCountsAsync(TimeSpan.FromTicks(ticks), Ct);

        await count.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("window");
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task ACancelledCall_Throws()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var count = () => store.GetJobCountsAsync(_window, cancelled.Token);

        await count.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>A job created and claimed in the queue "counted", which no other job of the test uses.</summary>
    private static async Task<(JobId Id, string LeaseToken)> ClaimedAsync(PostgreSqlJobStore store)
    {
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", PostgresJobs.Payload, "counted", maxAttempts: 5), "client", Ct)).JobId;
        var claimed = (await store.ClaimJobAsync(new JobClaim("node-a", ["counted"], ["PlainJob"], PostgresJobs.Lease), Ct))!;
        claimed.Job.Id.Should().Be(id);
        return (id, claimed.LeaseToken);
    }

    /// <summary>A store whose sessions see a now() the test sets. The counts read only now(), so the window's edges can be hit exactly.</summary>
    private static async Task<FrozenStore> FrozenStoreAsync(TestDatabase db)
    {
        var now = await FrozenNow.InstallAsync(db);
        return new FrozenStore(now, now.CreateStore());
    }

    private sealed class FrozenStore(FrozenNow now, PostgreSqlJobStore store) : IAsyncDisposable
    {
        public async Task<JobCounts> CountsAtAsync(DateTimeOffset at)
        {
            await now.SetAsync(at);
            return await store.GetJobCountsAsync(_window, Ct);
        }

        public ValueTask DisposeAsync() => store.DisposeAsync();
    }
}
