using Bellhop.Sqlite.Storage;

namespace Bellhop.Sqlite.Tests.Performance;

/// <summary>
/// The read a node with running jobs makes every poll interval for the cancellation requests of the jobs it holds: its
/// plan goes through a partial index of the processing jobs, so a long history is not read at each check.
/// </summary>
public sealed class CancellationRequestPlanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-13")]
    public async Task TheCancellationCheck_ReadsAPartialIndexOfTheProcessingJobs_AndNeverScansTheJobsTable()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);

        var plan = await QueryPlan.ExplainAsync(db, new SqliteStoreSql("bellhop").GetCancellationRequests);

        plan.Should().NotContain("SCAN bellhop_jobs", "a scan of the jobs table reads every finished job at each check");
        plan.Should().Contain(step => step.Contains(" INDEX bellhop_jobs_processing", StringComparison.Ordinal));
    }
}
