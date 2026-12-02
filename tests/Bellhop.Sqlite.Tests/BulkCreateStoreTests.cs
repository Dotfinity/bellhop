using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Sqlite.Tests;

/// <summary>
/// A bulk create on the SQLite store answers each job of the call in the call's order: the store inserts the jobs it
/// stores from one JSON array and maps the ids SQLite returns back to the call's positions, past the jobs whose keys
/// were already held.
/// </summary>
public sealed class BulkCreateStoreTests
{
    private const int Count = 250;

    private static readonly int[] HeldPositions = [0, 117, 118, Count - 1];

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
        foreach (var position in HeldPositions)
        {
            holders[position] = (await store.CreateJobAsync(Job(position, "holder"), "client", Ct)).JobId;
        }

        var jobs = Enumerable.Range(0, Count).Select(i => Job(i, "bulk")).ToArray();
        var creations = await store.CreateJobsAsync(jobs, "client", Ct);

        creations.Should().HaveCount(Count);
        var created = new List<JobId>();
        for (var i = 0; i < Count; i++)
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
            [Count.ToString(CultureInfo.InvariantCulture)], "the holders and the call's other positions; the held positions stored nothing");
    }

    // Every third job has no key; the rest have the key of their position.
    private static NewJob Job(int position, string by) => new(
        "PlainJob",
        string.Create(CultureInfo.InvariantCulture, $"{{\"To\":\"{by}-{position}\",\"Count\":{position}}}"),
        "default",
        uniqueKey: position % 3 == 1 && !HeldPositions.Contains(position) ? null : string.Create(CultureInfo.InvariantCulture, $"key-{position}"));

    private static long Number(JobId id) => long.Parse(id.ToString(), CultureInfo.InvariantCulture);
}
