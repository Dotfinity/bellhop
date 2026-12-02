using System.Globalization;
using System.Text.RegularExpressions;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests;

/// <summary>
/// What a node's polls cost it on a SQLite file with a long job history: each poll's read goes through a partial index
/// of the jobs in its active state, so finished jobs are never read, and the memory a poll allocates in the node is the
/// same with thousands of finished jobs stored as with none.
/// </summary>
/// <remarks>
/// SQLite runs in the node's process, so its page cache is node memory too; the store leaves it at SQLite's default,
/// a bounded size per connection, whatever the file holds. Index use by cleanup and dashboard queries is not checked
/// here.
/// </remarks>
public sealed partial class HistoryFootprintTests
{
    private const string Node = "node-a";

    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> PollStatements => new()
    {
        { nameof(SqliteStoreSql.HasClaimableJob), "bellhop_jobs_enqueued" },
        { nameof(SqliteStoreSql.ClaimCandidate), "bellhop_jobs_enqueued" },
        { nameof(SqliteStoreSql.GetDueJobs), "bellhop_jobs_scheduled" },
        { nameof(SqliteStoreSql.GetDueJobs), "bellhop_jobs_failed" },
        { nameof(SqliteStoreSql.GetExpiredLeases), "bellhop_jobs_processing" },
        { nameof(SqliteStoreSql.GetStaleJobs), "bellhop_jobs_enqueued_at" },
        { nameof(SqliteStoreSql.GetUnroutableJobs), "bellhop_jobs_unroutable" },
        { nameof(SqliteStoreSql.GetSchedulingLag), "bellhop_jobs_enqueued_at" },
        { nameof(SqliteStoreSql.GetQueueDepths), "bellhop_jobs_enqueued" },
    };

    [Theory]
    [Trait("Req", "NFR-13")]
    [MemberData(nameof(PollStatements))]
    public async Task APollsRead_GoesThroughAPartialIndexOfActiveJobs_AndNeverScansTheJobsTable(string statement, string index)
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);

        var plan = await QueryPlan.ExplainAsync(db, StatementOf(statement));

        plan.Should().Contain(step => step.Contains($" INDEX {index}", StringComparison.Ordinal), "{0} reads the jobs it needs through {1}", statement, index);
        plan.Should().NotContain(step => FullJobsScan().IsMatch(step), "a scan of the jobs table would read the whole history");
    }

    [Fact]
    [Trait("Req", "NFR-13")]
    public async Task APollsAllocations_AreTheSame_WithThousandsOfFinishedJobsStored_AsWithNone()
    {
        var none = await MeasurePollAsync(finished: 0);
        var history = await MeasurePollAsync(finished: 3_000);

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture, $"Poll allocations: {none:N0} bytes with no history, {history:N0} bytes with 3,000 finished jobs."));
        // Equal to the byte when measured (about 70 KB each); a finished job read into the node would cost over 100 bytes.
        history.Should().BeLessThanOrEqualTo(none + (4 * 1024), "a poll reads no finished job, so 3,000 of them add nothing");
    }

    /// <summary>
    /// The bytes one poll allocates on the calling thread, on a file of its own with <paramref name="finished"/> succeeded
    /// jobs, 5 enqueued and one processing: the claim, promotion, lease recovery, due recurring read, unroutable marking,
    /// cancellation check, queue depths and cleanup a node runs.
    /// </summary>
    private static async Task<long> MeasurePollAsync(int finished)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore(clock: new FakeTimeProvider(Start));
        await store.MigrateAsync(Ct);
        if (finished > 0)
        {
            await store.CreateJobsAsync([.. Enumerable.Range(0, finished).Select(i => Job("Finished", i))], "client", Ct);
            await db.ExecuteAsync("UPDATE \"bellhop_jobs\" SET state = 3");
        }

        await store.CreateJobsAsync([.. Enumerable.Range(0, 6).Select(i => Job("PlainJob", i))], "client", Ct);
        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull("one job is processing");

        // The first poll prepares what every later one reuses; only the second is measured.
        await PollAsync(store);
        var thread = Environment.CurrentManagedThreadId;
        var before = GC.GetAllocatedBytesForCurrentThread();
        await PollAsync(store);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Environment.CurrentManagedThreadId.Should().Be(thread, "every call completed on the calling thread, so the thread's allocations are all of them");
        return allocated;
    }

    private static async Task PollAsync(SqliteJobStore store)
    {
        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull();
        await store.PromoteDueJobsAsync(100, Node, Ct);
        await store.RecoverExpiredLeasesAsync(100, Node, Ct);
        await store.GetDueRecurringJobsAsync(100, Ct);
        await store.MarkUnroutableJobsAsync(TimeSpan.FromDays(1), TimeSpan.FromMinutes(1), 100, Node, Ct);
        await store.GetCancellationRequestsAsync(Node, Ct);
        await store.GetQueueDepthsAsync(Ct);
        await store.RemoveExpiredJobsAsync(TimeSpan.FromDays(7), TimeSpan.FromDays(7), TimeSpan.FromDays(7), 100, Node, Ct);
    }

    private static JobClaim Claim() => new(Node, ["default"], ["PlainJob"], TimeSpan.FromMinutes(5));

    private static NewJob Job(string name, int i) =>
        new(name, string.Create(CultureInfo.InvariantCulture, $"{{\"To\":\"someone-{i:D5}@example.com\",\"Count\":{i}}}"), "default");

    private static string StatementOf(string name)
    {
        var sql = new SqliteStoreSql("bellhop");
        return name switch
        {
            nameof(SqliteStoreSql.HasClaimableJob) => sql.HasClaimableJob,
            nameof(SqliteStoreSql.ClaimCandidate) => sql.ClaimCandidate,
            nameof(SqliteStoreSql.GetDueJobs) => sql.GetDueJobs,
            nameof(SqliteStoreSql.GetExpiredLeases) => sql.GetExpiredLeases,
            nameof(SqliteStoreSql.GetStaleJobs) => sql.GetStaleJobs,
            nameof(SqliteStoreSql.GetUnroutableJobs) => sql.GetUnroutableJobs,
            nameof(SqliteStoreSql.GetSchedulingLag) => sql.GetSchedulingLag,
            nameof(SqliteStoreSql.GetQueueDepths) => sql.GetQueueDepths,
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "No such poll statement."),
        };
    }

    // A step that reads the jobs table row by row without an index, under its name or the aliases the statements give it.
    [GeneratedRegex("^SCAN (bellhop_jobs|j|w|p)$")]
    private static partial Regex FullJobsScan();
}
