using Bellhop.Jobs;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// The far edge of the job counts' window on PostgreSQL, which needs the database's now() set back to before a transition,
/// as no store member does; the rest is <see cref="Bellhop.Storage.Conformance.Jobs.JobCountsConformance"/>'s.
/// </summary>
public sealed class JobCountsStoreTests(PostgresServer server)
{
    private static readonly TimeSpan _window = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-37")]
    public async Task TheWindow_HoldsATransitionAtNow_AndNoneLaterThanIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var migrated = await db.CreateMigratedStoreAsync();
        await PostgresJobs.InStateAsync(db, migrated, JobState.Succeeded);
        var succeededAt = await db.ScalarAsync<DateTimeOffset>($"SELECT at FROM bellhop.job_transitions WHERE to_state = {(int)JobState.Succeeded}");
        var now = await FrozenNow.InstallAsync(db);
        await using var store = now.CreateStore();

        await now.SetAsync(succeededAt);
        (await store.GetJobCountsAsync(_window, Ct)).Succeeded.Should().Be(1, "now() itself is in the window");
        await now.SetAsync(succeededAt - TimeSpan.FromMicroseconds(1));
        (await store.GetJobCountsAsync(_window, Ct)).Succeeded.Should().Be(0, "a transition later than now() is out");
    }
}
