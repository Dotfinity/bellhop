using System.Globalization;
using Bellhop.Storage;

namespace Bellhop.Sqlite.Tests;

/// <summary>
/// The calls into SQLite a bulk enqueue makes. SQLite runs in the node's process, so a round-trip to the store is a
/// statement SQLite runs; they are recorded by SQLite's trace hook on the store's pooled connections, a transaction's
/// BEGIN and COMMIT included.
/// </summary>
public sealed class BulkRoundTripTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "NFR-17")]
    [Trait("Req", "INV-102")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABulkEnqueue_RunsTheSameFixedStatements_ForOneJobAsForAHundred(bool uniqueKeys)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        var trace = await SqliteStatementTrace.AttachAsync(db.ConnectionString, connections: 2);

        var one = await trace.RecordAsync(() => store.CreateJobsAsync(Jobs("one", 1, uniqueKeys), "client", Ct));
        var hundred = await trace.RecordAsync(() => store.CreateJobsAsync(Jobs("hundred", 100, uniqueKeys), "client", Ct));

        var output = TestContext.Current.TestOutputHelper;
        foreach (var statement in hundred)
        {
            output?.WriteLine(FirstLine(statement));
        }

        hundred.Should().ContainSingle(s => s.StartsWith("INSERT INTO \"bellhop_jobs\"", StringComparison.Ordinal),
            "the store's connection was traced, and one statement stores every job of the call");
        hundred.Select(Keyword).Should().Equal(one.Select(Keyword), "a call of 100 jobs runs the statements a call of one runs");
        // Opening the pooled connection, BEGIN, the enqueue order, the jobs, their history, their index entries and
        // COMMIT; and the keys' holders when the jobs have keys.
        hundred.Count.Should().BeLessThanOrEqualTo(uniqueKeys ? 8 : 7, "one write transaction of a handful of statements");
        hundred.Where(s => s.StartsWith("BEGIN", StringComparison.Ordinal)).Should().ContainSingle("the call is one write transaction");
        (await db.ReadAsync("SELECT count(*) FROM \"bellhop_jobs\"")).Should().Equal("101");
    }

    private static NewJob[] Jobs(string prefix, int count, bool uniqueKeys) =>
    [
        .. Enumerable.Range(0, count).Select(i => new NewJob(
            "PlainJob",
            "{\"To\":\"p\",\"Count\":1}",
            "default",
            uniqueKey: uniqueKeys ? string.Create(CultureInfo.InvariantCulture, $"{prefix}-{i}") : null)),
    ];

    private static string FirstLine(string statement) => statement.Split('\n')[0].Trim();

    // Parameters are written into a traced statement's text, so statements are compared by their first word.
    private static string Keyword(string statement) => statement.TrimStart().Split([' ', '\n', ';'], 2)[0];
}
