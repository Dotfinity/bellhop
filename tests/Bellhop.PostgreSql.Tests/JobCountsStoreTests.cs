using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store's job counts, which the dashboard's overview reads: every state's count, and the successes and
/// failed attempts of the window before the database's now(), with jobs moved through the store's own operations.
/// </summary>
public sealed class JobCountsStoreTests(PostgresServer server)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Microsecond = TimeSpan.FromMicroseconds(1);
    private static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-37")]
    public async Task EmptyStore_CountsEveryStateAsZero_AtTheDatabasesTime()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var before = await db.NowAsync();

        var counts = await store.GetJobCountsAsync(Window, Ct);

        counts.ByState.Keys.Should().BeEquivalentTo(Enum.GetValues<JobState>(), "a missing state never stands for none");
        counts.ByState.Values.Should().AllSatisfy(count => count.Should().Be(0));
        (counts.Succeeded, counts.FailedAttempts, counts.Window).Should().Be((0L, 0L, Window));
        counts.At.Should().BeOnOrAfter(before).And.BeOnOrBefore(await db.NowAsync());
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

        var counts = await store.GetJobCountsAsync(Window, Ct);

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
        (await frozen.CountsAtAsync(succeededAt + Window - Microsecond)).Succeeded.Should().Be(1, "still later than the window's start");
        (await frozen.CountsAtAsync(succeededAt + Window)).Succeeded.Should().Be(0, "exactly at the window's start is out");
        (await frozen.CountsAtAsync(succeededAt - Microsecond)).Succeeded.Should().Be(0, "a transition later than now() is out");

        (await frozen.CountsAtAsync(failedAt + Window - Microsecond)).FailedAttempts.Should().Be(1);
        (await frozen.CountsAtAsync(failedAt + Window)).FailedAttempts.Should().Be(0, "exactly at the window's start is out");
        (await frozen.CountsAtAsync(failedAt + Window)).At.Should().Be(failedAt + Window, "the counts carry the database's now()");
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
            (await store.MarkJobFailedAsync(id, leaseToken, "node-a", Failure, retryDelay, reason, null, Ct)).Should().NotBeNull();
        }

        (await store.GetJobHistoryAsync(id, Ct))![^1].Reason.Should().Be(reason, "the attempt ended for that reason");

        var counts = await store.GetJobCountsAsync(Window, Ct);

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

        var count = () => store.GetJobCountsAsync(Window, cancelled.Token);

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

    /// <summary>
    /// A store whose sessions see a now() the test sets: a function of the public schema, searched before pg_catalog
    /// for these sessions only, answers it. The counts read only now(), so the window's edges can be hit exactly.
    /// </summary>
    private static async Task<FrozenStore> FrozenStoreAsync(TestDatabase db)
    {
        await db.ExecuteAsync(
            """
            CREATE TABLE public.frozen_now (at timestamptz NOT NULL);
            INSERT INTO public.frozen_now VALUES (pg_catalog.now());
            CREATE FUNCTION public.now() RETURNS timestamptz LANGUAGE sql STABLE AS 'SELECT at FROM public.frozen_now';
            """);
        var connectionString = new NpgsqlConnectionStringBuilder(db.ConnectionString) { SearchPath = "public, pg_catalog" }.ConnectionString;
        return new FrozenStore(db, new PostgreSqlJobStore(connectionString, new PostgreSqlStoreOptions(), NullLoggerFactory.Instance));
    }

    private sealed class FrozenStore(TestDatabase db, PostgreSqlJobStore store) : IAsyncDisposable
    {
        public async Task<JobCounts> CountsAtAsync(DateTimeOffset now)
        {
            await db.ExecuteAsync(string.Create(CultureInfo.InvariantCulture, $"UPDATE public.frozen_now SET at = '{now.UtcDateTime:yyyy-MM-dd HH:mm:ss.ffffff}+00'"));
            return await store.GetJobCountsAsync(Window, Ct);
        }

        public ValueTask DisposeAsync() => store.DisposeAsync();
    }
}
