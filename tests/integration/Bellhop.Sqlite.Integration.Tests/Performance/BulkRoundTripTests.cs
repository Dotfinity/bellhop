using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Sqlite.Tests.Performance;

/// <summary>
/// The calls into SQLite a bulk enqueue makes. SQLite runs in the node's process, so a round-trip to the store is a
/// statement SQLite runs; they are recorded by SQLite's trace hook on the store's pooled connections, a transaction's
/// BEGIN and COMMIT included.
/// </summary>
public sealed class BulkRoundTripTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // keys: "none", "fresh" (every job has a key no job holds) or "held" (every other job's key is held already, so
    // the index refuses those, and the call reads their holders); the small call has two jobs when keys are held, so
    // it too stores one job and is refused one.
    [Theory]
    [Trait("Req", "NFR-17")]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-44")]
    [InlineData("none", 1)]
    [InlineData("fresh", 1)]
    [InlineData("held", 2)]
    public async Task ABulkEnqueue_RunsTheSameFixedStatements_ForAFewJobsAsForAHundred(string keys, int few)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        var small = Jobs("small", few, keys);
        var large = Jobs("large", 100, keys);
        if (keys == "held")
        {
            await store.CreateJobsAsync([.. small.Where((_, i) => i % 2 == 1), .. large.Where((_, i) => i % 2 == 1)], "client", Ct);
        }

        var stored = int.Parse((await db.ReadAsync("SELECT count(*) FROM \"bellhop_jobs\""))[0], CultureInfo.InvariantCulture);
        var trace = await SqliteStatementTrace.AttachAsync(db.ConnectionString, connections: 2);

        IReadOnlyList<JobCreation> smallCreations = [];
        IReadOnlyList<JobCreation> largeCreations = [];
        var one = await trace.RecordAsync(async () => smallCreations = await store.CreateJobsAsync(small, "client", Ct));
        var hundred = await trace.RecordAsync(async () => largeCreations = await store.CreateJobsAsync(large, "client", Ct));

        var output = TestContext.Current.TestOutputHelper;
        foreach (var statement in hundred)
        {
            output?.WriteLine(FirstLine(statement));
        }

        hundred.Should().ContainSingle(s => s.StartsWith("INSERT INTO \"bellhop_jobs\"", StringComparison.Ordinal),
            "the store's connection was traced, and one statement stores every job of the call");
        hundred.Select(Keyword).Should().Equal(one.Select(Keyword), "a call of 100 jobs runs the statements a call of a few runs");
        // Opening the pooled connection, BEGIN, the enqueue orders, the jobs, their history, their index entries and
        // COMMIT; and the holders of the keys the index refused, when it refused any.
        hundred.Count.Should().BeLessThanOrEqualTo(keys == "held" ? 8 : 7, "one write transaction of a handful of statements");
        hundred.Where(s => s.StartsWith("BEGIN", StringComparison.Ordinal)).Should().ContainSingle("the call is one write transaction");
        var created = smallCreations.Concat(largeCreations).Count(c => c.Outcome == JobCreationOutcome.Created);
        created.Should().Be(keys == "held" ? (few / 2) + 50 : few + 100);
        (await db.ReadAsync("SELECT count(*) FROM \"bellhop_jobs\"")).Should().Equal((stored + created).ToString(CultureInfo.InvariantCulture));
    }

    private static NewJob[] Jobs(string prefix, int count, string keys) =>
    [
        .. Enumerable.Range(0, count).Select(i => new NewJob(
            "PlainJob",
            "{\"To\":\"p\",\"Count\":1}",
            "default",
            uniqueKey: keys == "none" ? null : string.Create(CultureInfo.InvariantCulture, $"{prefix}-{i}"))),
    ];

    private static string FirstLine(string statement) => statement.Split('\n')[0].Trim();

    // Parameters are written into a traced statement's text, so statements are compared by their first word.
    private static string Keyword(string statement) => statement.TrimStart().Split([' ', '\n', ';'], 2)[0];
}
