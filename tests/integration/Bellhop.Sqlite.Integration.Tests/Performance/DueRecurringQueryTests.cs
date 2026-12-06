using System.Globalization;
using Bellhop.Scheduling;
using Bellhop.Sqlite.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests.Performance;

/// <summary>
/// How the SQLite store finds the due recurring jobs a trigger pass starts: one statement, which SQLite's plan reads as
/// a range of the partial NextRunAt index of the active recurring jobs.
/// </summary>
public sealed class DueRecurringQueryTests
{
    private static readonly DateTimeOffset _start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-14")]
    [Trait("Req", "TECH-45")]
    public async Task TheDueQuery_IsPlannedAsARangeOfTheNextRunIndex_WithoutAScanOrASort()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);

        var plan = await QueryPlan.ExplainAsync(db, new SqliteStoreSql("bellhop").GetDueRecurringJobs);

        plan.Should().Equal(
            ["SEARCH bellhop_recurring_jobs USING INDEX bellhop_recurring_jobs_next_run (next_run_at<?)"],
            "the due jobs are a range of the index of the active jobs' NextRunAt, read in the index's order");
    }

    [Fact]
    [Trait("Req", "NFR-14")]
    [Trait("Req", "TECH-45")]
    public async Task ADueRead_IsOneStatement_WhetherNoneOrSomeAreDue_AndAnswersTheDueActiveJobsInNextRunOrder()
    {
        await using var db = SqliteTestDatabase.Create();
        var clock = new FakeTimeProvider(_start);
        var store = db.CreateStore(clock: clock);
        await store.MigrateAsync(Ct);
        for (var i = 0; i < 40; i++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"report-{i:D2}");
            (await store.AddRecurringJobAsync(Hourly(name, _start.AddMinutes(10 + i)), Ct)).Should().BeTrue();
        }

        var trace = await SqliteStatementTrace.AttachAsync(db.ConnectionString, connections: 2);
        IReadOnlyList<RecurringJobRecord> none = [];
        var noneStatements = await trace.RecordAsync(async () => none = await store.GetDueRecurringJobsAsync(100, Ct));
        clock.Advance(TimeSpan.FromMinutes(14));
        IReadOnlyList<RecurringJobRecord> some = [];
        var someStatements = await trace.RecordAsync(async () => some = await store.GetDueRecurringJobsAsync(100, Ct));

        none.Should().BeEmpty();
        some.Select(r => r.Name).Should().Equal("report-00", "report-01", "report-02", "report-03", "report-04");
        foreach (var statements in new[] { noneStatements, someStatements })
        {
            statements.Where(s => !s.StartsWith("PRAGMA", StringComparison.Ordinal)).Should().ContainSingle(
                "a poll reads the due jobs with one query, beside opening the pooled connection")
                .Which.Should().StartWith("SELECT").And.Contain("FROM \"bellhop_recurring_jobs\"");
        }
    }

    private static RecurringJobRecord Hourly(string name, DateTimeOffset nextRunAt) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Runtime,
        State = RecurringJobState.Active,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        Payload = "{}",
        NextRunAt = nextRunAt,
    };
}
