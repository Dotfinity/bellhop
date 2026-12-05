using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// The round-trips a bulk enqueue makes to PostgreSQL, counted at the server with pg_stat_statements: the client node
/// connects as a login role of its own, so only its statements are counted, and every statement is counted, a
/// transaction's BEGIN and COMMIT included.
/// </summary>
public sealed class BulkRoundTripTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "NFR-17")]
    [Trait("Req", "INV-102")]
    [InlineData(1)]
    [InlineData(5_000)]
    public async Task ABulkEnqueue_IsExactlyOneStatement_WhateverItsSize(int count)
    {
        await using var db = await server.CreateDatabaseAsync();
        await StatementStatistics.RequireAsync(db);
        await using (var migrating = await db.CreateMigratedStoreAsync())
        {
            await migrating.GetSchemaAsync(Ct);
        }

        var role = await StatementStatistics.CreateLoginRoleAsync(db, "bulk");
        try
        {
            await using var store = new PostgreSqlJobStore(
                StatementStatistics.ConnectionStringOf(db, role), new PostgreSqlStoreOptions(), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
            await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());

            // The first call on a new pool also loads the server's types; only a later call is the one measured.
            await node.Client.EnqueueManyAsync([new PlainJob("warm-up", 0)], ct: Ct);
            var evictions = await StatementStatistics.ResetAsync(db, role);

            var results = await node.Client.EnqueueManyAsync(
                Enumerable.Range(0, count).Select(i => new PlainJob(i.ToString(CultureInfo.InvariantCulture), i)), ct: Ct);

            var statements = await StatementStatistics.ReadAsync(db, role, evictions);
            results.Should().HaveCount(count);
            var output = TestContext.Current.TestOutputHelper;
            foreach (var (query, calls, milliseconds) in statements)
            {
                output?.WriteLine(FormattableString.Invariant($"{calls,4} x {milliseconds,8:F1} ms {StatementStatistics.OneLine(query)}"));
            }

            statements.Sum(s => s.Calls).Should().Be(1, $"a call of {count} jobs is one round-trip, with no BEGIN or COMMIT around it");
            // Not compared with the store's text: the server folds the IN list of active states into a comment.
            statements.Single().Query.Should().StartWith("WITH input AS (").And.Contain("unnest(").And.Contain("INSERT INTO \"bellhop\".jobs", "the one statement is the bulk create");
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(count + 1);
        }
        finally
        {
            await StatementStatistics.DropRoleAsync(db, role);
        }
    }
}
