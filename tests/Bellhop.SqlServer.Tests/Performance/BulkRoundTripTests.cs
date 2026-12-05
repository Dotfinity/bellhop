using System.Globalization;
using Bellhop.SqlServer.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bellhop.SqlServer.Tests.Performance;

/// <summary>
/// The round trips a bulk enqueue makes to SQL Server, counted at the server by an Extended Events session
/// (<see cref="RequestRecording"/>): the client node's store connects under an application name of its own, so only
/// its requests are counted, and every request is counted, the transaction manager's begin and commit included.
/// </summary>
public sealed class BulkRoundTripTests(SqlServerServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "NFR-17")]
    [Trait("Req", "INV-102")]
    [InlineData(1)]
    [InlineData(2_000)]
    public async Task ABulkEnqueue_IsExactlyOneRoundTrip_WhateverItsSize(int count)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using (var migrating = await db.CreateMigratedStoreAsync())
        {
            await migrating.GetSchemaAsync(Ct);
        }

        var connectionString = new SqlConnectionStringBuilder(db.ConnectionString) { ApplicationName = $"bellhop-bulk-{Guid.NewGuid():N}" }.ConnectionString;
        await using var store = new SqlServerJobStore(connectionString, new SqlServerStoreOptions(), NullLoggerFactory.Instance);
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());

        // The first call on a new pool also opens its connection; only a later call is the one measured.
        await node.Client.EnqueueManyAsync([new PlainJob("warm-up", 0)], ct: Ct);
        await using var recording = await RequestRecording.StartAsync(server.ConnectionString, connectionString);

        var results = await node.Client.EnqueueManyAsync(
            Enumerable.Range(0, count).Select(i => new PlainJob(i.ToString(CultureInfo.InvariantCulture), i)), ct: Ct);

        var requests = await recording.ReadAsync();
        results.Should().HaveCount(count);
        foreach (var (name, statement) in requests)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"{name,-22} {OneLine(statement)}");
        }

        requests.Should().ContainSingle($"a call of {count} jobs is one round trip, with no transaction manager request around it")
            .Which.Statement.Should().Contain("OPENJSON(@jobs", "the one request is the bulk create");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(count + 1);
    }

    private static string OneLine(string statement)
    {
        var line = string.Join(' ', statement.Split((char[])['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 160 ? line : line[..160] + "...";
    }
}
