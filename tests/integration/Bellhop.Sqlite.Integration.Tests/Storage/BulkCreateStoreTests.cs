using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// A bulk create on the SQLite store answers each job of the call in the call's order: the store inserts the jobs it
/// stores from one JSON array and maps the ids SQLite returns back to the call's positions, past the jobs whose keys
/// were already held.
/// </summary>
public sealed class BulkCreateStoreTests
{
    private const int _count = 250;

    // Every row of the jobs, their history and their index, in one line each.
    private const string _rows = """
        SELECT 'job ' || id || ' ' || coalesce(unique_key, '-') FROM "bellhop_jobs"
        UNION ALL SELECT 'transition ' || id || ' ' || job_id FROM "bellhop_job_transitions"
        UNION ALL SELECT 'index ' || job_id || ' ' || value FROM "bellhop_job_index"
        """;

    private static readonly int[] _heldPositions = [0, 117, 118, _count - 1];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-44")]
    public async Task ABulkCreateWithHeldKeysAmongItsJobs_AnswersEachPositionWithItsOwnJobOrItsHolder()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        var holders = new Dictionary<int, JobId>();
        foreach (var position in _heldPositions)
        {
            holders[position] = (await store.CreateJobAsync(Job(position, "holder"), "client", Ct)).JobId;
        }

        var jobs = Enumerable.Range(0, _count).Select(i => Job(i, "bulk")).ToArray();
        var creations = await store.CreateJobsAsync(jobs, "client", Ct);

        creations.Should().HaveCount(_count);
        var created = new List<JobId>();
        for (var i = 0; i < _count; i++)
        {
            if (holders.TryGetValue(i, out var holder))
            {
                (creations[i].Outcome, creations[i].JobId).Should().Be((JobCreationOutcome.Duplicate, holder), $"position {i}'s key is held");
                continue;
            }

            creations[i].Outcome.Should().Be(JobCreationOutcome.Created, $"position {i}");
            (await store.GetJobAsync(creations[i].JobId, Ct))!.Payload.Should().Be(jobs[i].Payload, $"position {i} answers its own job");
            created.Add(creations[i].JobId);
        }

        created.Select(Number).Should().BeInAscendingOrder("the jobs are stored in the call's order");
        (await db.ReadAsync("SELECT count(*) FROM \"bellhop_jobs\"")).Should().Equal(
            [_count.ToString(CultureInfo.InvariantCulture)], "the holders and the call's other positions; the held positions stored nothing");
    }

    // The store inserts the call's jobs before it reads the holders of the keys the index refused: an Error job's held
    // key must roll back the jobs already inserted, and the enqueue orders they drew.
    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-44")]
    public async Task ABulkCreateWhoseErrorPolicyJobsKeyIsHeld_ThrowsDuplicateJobException_AndWritesNothing()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        var holder = (await store.CreateJobAsync(Job(3, "holder"), "client", Ct)).JobId;
        var before = await db.SnapshotAsync();
        var rows = await db.ReadAsync(_rows);
        var strict = new NewJob("PlainJob", "{\"To\":\"strict\",\"Count\":3}", "default", uniqueKey: "key-3", duplicatePolicy: DuplicatePolicy.Error);

        var refused = await FluentActions.Awaiting(() => store.CreateJobsAsync([Job(0, "bulk"), Job(1, "bulk"), strict, Job(4, "bulk")], "client", Ct))
            .Should().ThrowAsync<DuplicateJobException>();

        refused.Which.UniqueKey.Should().Be("key-3");
        refused.Which.ExistingJobId.Should().Be(holder, "the exception names the key's holder");
        (await db.ReadAsync(_rows)).Should().Equal(rows, "no job, transition or index entry of the call was kept");
        (await db.SnapshotAsync()).Should().Equal(before, "the enqueue order counter is as it was");
        (await store.CreateJobsAsync([Job(0, "again")], "client", Ct)).Should().ContainSingle()
            .Which.Outcome.Should().Be(JobCreationOutcome.Created, "the keys of the refused call's other jobs are free");
    }

    // Every third job has no key; the rest have the key of their position.
    private static NewJob Job(int position, string by) => new(
        "PlainJob",
        string.Create(CultureInfo.InvariantCulture, $"{{\"To\":\"{by}-{position}\",\"Count\":{position}}}"),
        "default",
        uniqueKey: position % 3 == 1 && !_heldPositions.Contains(position) ? null : string.Create(CultureInfo.InvariantCulture, $"key-{position}"));

    private static long Number(JobId id) => long.Parse(id.ToString(), CultureInfo.InvariantCulture);
}
