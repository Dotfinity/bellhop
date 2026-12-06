using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Durations that would put a stored time outside the times .NET represents, on the PostgreSQL store: each call throws
/// and changes nothing, as on the in-memory store.
/// </summary>
public sealed class TimeRangeStoreTests(PostgresServer server)
{
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JobClaim Claim(TimeSpan lease) => new("runner", ["default"], ["PlainJob"], lease);

    [Theory]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-121")]
    [InlineData(10_675_199)]
    [InlineData(-1_100_000)]
    [InlineData(-10_675_199)]
    public async Task DelayOutsideTheRepresentableTimes_IsRejected_AndNothingIsStored(int days)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        var creating = () => store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromDays(days)), "client", Ct);

        await creating.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("job");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_transitions")).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-126")]
    [Trait("Req", "REQ-129")]
    public async Task LeaseOrRetryDelayPastTheLatestTime_IsRejected_AndTheJobIsUnchanged()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        await FluentActions.Awaiting(() => store.ClaimJobAsync(Claim(TimeSpan.MaxValue), Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("claim", "it throws even with no job waiting");
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        await FluentActions.Awaiting(() => store.ClaimJobAsync(Claim(TimeSpan.MaxValue), Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("claim");
        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, "the claim was not made");

        var claimed = (await store.ClaimJobAsync(Claim(_lease), Ct))!;
        await FluentActions.Awaiting(() => store.RenewLeaseAsync(id, claimed.LeaseToken, TimeSpan.MaxValue, Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("leaseDuration");
        await FluentActions.Awaiting(() => store.MarkJobFailedAsync(
                id, claimed.LeaseToken, "runner", new JobFailure("System.Exception", "failed", "trace"), TimeSpan.MaxValue, JobTransitionReason.Failed, null, Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("retryDelay");

        var job = (await store.GetJobAsync(id, Ct))!;
        (job.State, job.LeaseExpiresAt, job.Attempt).Should().Be((JobState.Processing, claimed.Job.LeaseExpiresAt, 1));
        (await store.GetJobHistoryAsync(id, Ct))!.Should().HaveCount(2, "only the creation and the claim were recorded");
    }
}
