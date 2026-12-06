using System.Globalization;
using Bellhop.Jobs;
using Bellhop.SqlServer.Storage;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bellhop.SqlServer.Tests.Storage;

/// <summary>
/// Unique keys on the SQL Server store: a unique filtered index over the key of the active jobs decides, so creates of
/// one key from several stores at once leave exactly one holder, and no write, the store's or anyone's, can make a
/// second.
/// </summary>
public sealed class UniqueKeyStoreTests(SqlServerServer server)
{
    private const string _key = "order-42";

    // SQL Server's error for a duplicate key in a unique index.
    private const int _duplicateKeyRow = 2601;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewJob Keyed(string key = _key, TimeSpan? delay = null) =>
        new("PlainJob", "{\"To\":\"p2\",\"Count\":2}", "default", delay: delay, uniqueKey: key);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-150")]
    public async Task CreatesOfOneKeyFromSeveralStoresAtOnce_StoreExactlyOneJob_AndEveryOtherCallAnswersIt(bool readCommittedSnapshot)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        await using (var migrating = await db.CreateMigratedStoreAsync())
        {
            await migrating.GetSchemaAsync(Ct);
        }

        var stores = Enumerable.Range(0, 6).Select(i => db.CreateStore(applicationName: $"node-{i}")).ToList();
        try
        {
            for (var round = 0; round < 10; round++)
            {
                var key = $"order-{round}";
                using var barrier = new Barrier(stores.Count);
                var creations = await Task.WhenAll(stores.Select((store, n) => Task.Run(
                    () =>
                    {
                        barrier.SignalAndWait(Ct);
                        return store.CreateJobAsync(round % 3 == 0 ? Keyed(key, TimeSpan.FromHours(1)) : Keyed(key), $"node-{n}", Ct);
                    },
                    Ct)));

                var created = creations.Should().ContainSingle(c => c.Outcome == JobCreationOutcome.Created, $"round {round}").Subject;
                creations.Where(c => c != created).Should().OnlyContain(
                    c => c.Outcome == JobCreationOutcome.Duplicate && c.JobId == created.JobId, $"round {round}: every other call finds the one job");
                (await db.ScalarAsync<int>($"SELECT COUNT(*) FROM bellhop.jobs WHERE unique_key = N'{key}'")).Should().Be(1, $"round {round}");
            }
        }
        finally
        {
            foreach (var store in stores)
            {
                await store.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    public async Task BulkCreatesSharingAKeyFromSeveralStoresAtOnce_StoreExactlyOneHolder(bool readCommittedSnapshot)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        await using (var migrating = await db.CreateMigratedStoreAsync())
        {
            await migrating.GetSchemaAsync(Ct);
        }

        var stores = Enumerable.Range(0, 4).Select(i => db.CreateStore(applicationName: $"node-{i}")).ToList();
        try
        {
            using var barrier = new Barrier(stores.Count);
            var calls = await Task.WhenAll(stores.Select((store, n) => Task.Run(
                () =>
                {
                    barrier.SignalAndWait(Ct);
                    return store.CreateJobsAsync([Keyed($"own-{n}"), Keyed(), Keyed($"shared-{n % 2}")], $"node-{n}", Ct);
                },
                Ct)));

            var all = calls.SelectMany(c => c).ToList();
            all.Count(c => c.Outcome == JobCreationOutcome.Created).Should().Be(4 + 1 + 2, "each node's own key, the key all share, and the two keys two share");
            (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.jobs")).Should().Be(7);
            (await db.ScalarAsync<int>("SELECT COUNT(DISTINCT unique_key) FROM bellhop.jobs")).Should().Be(7, "no key has two holders");
            calls.Select(c => c[1].JobId).Distinct().Should().ContainSingle("every call answers the one holder of the key they all share");
        }
        finally
        {
            foreach (var store in stores)
            {
                await store.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// A lost race on the unique index is recognised by the error's number and the statement that raised it, never by its
    /// text, which SQL Server writes in the session's language. With READ_COMMITTED_SNAPSHOT on, the requeue reads the
    /// key's committed holders, finds none, and its update waits on the index for the application's uncommitted holder;
    /// once that commits, the update fails, and the store runs the requeue again and finds the holder.
    /// </summary>
    [Theory]
    [InlineData("us_english")]
    [InlineData("Deutsch")]
    [InlineData("Français")]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    public async Task ARequeueThatLosesTheKeyToACreateItCouldNotSee_FindsTheHolder_InAnySessionLanguage(string language)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot: true);
        await using var store = await db.CreateMigratedStoreAsync();
        var connectionString = new SqlConnectionStringBuilder(db.ConnectionString) { CurrentLanguage = language, ApplicationName = "localised" }.ConnectionString;
        await using var localised = new SqlServerJobStore(connectionString, new SqlServerStoreOptions(), NullLoggerFactory.Instance);
        var finished = (await store.CreateJobAsync(Keyed(), "client", Ct)).JobId;
        await db.ExecuteAsync($"UPDATE bellhop.jobs SET state = {(int)JobState.Succeeded} WHERE id = {Number(finished)}");
        await using var app = await db.OpenAsync();
        await using var transaction = (SqlTransaction)await app.BeginTransactionAsync(Ct);
        var holder = await store.CreateJobInTransactionAsync(Keyed(), transaction, "client", Ct);

        var requeue = Task.Run(() => localised.RequeueJobAsync(finished, "admin", requiredState: null, Ct), Ct);
        await Polling.UntilAsync(async () => (await db.BlockedByAsync(app.ServerProcessId)).Count > 0, "the requeue waits on the key the transaction took");
        await transaction.CommitAsync(Ct);

        var requeued = (await requeue)!;
        (requeued.Outcome, requeued.KeyHolderId).Should().Be((JobRequeueOutcome.KeyHeld, holder.JobId));
        (await store.GetJobAsync(finished, Ct))!.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    public async Task Inspection_TheSchemaHasAUniqueFilteredIndexOverTheKeyOfTheActiveJobs()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        var shape = await db.ScalarAsync<string>(
            """
            SELECT CONCAT(i.is_unique, N' ', i.has_filter, N' ',
                (SELECT STRING_AGG(COL_NAME(ic.object_id, ic.column_id), N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                 FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0))
            FROM sys.indexes i
            WHERE i.object_id = OBJECT_ID(N'bellhop.jobs') AND i.name = N'jobs_unique_key'
            """);
        var filter = await db.ScalarAsync<string>(
            "SELECT filter_definition FROM sys.indexes WHERE object_id = OBJECT_ID(N'bellhop.jobs') AND name = N'jobs_unique_key'");

        shape.Should().Be("1 1 unique_key,namespace", "a key is held per namespace, and the key leads so a lookup by key alone is a seek");
        filter.Should().Contain("[unique_key] IS NOT NULL");
        // SQL Server writes the IN list back as it was given or as ORs of equalities, by version; the numbers are the states.
        System.Text.RegularExpressions.Regex.Matches(filter, @"\((\d+)\)").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .Should().BeEquivalentTo(
                [(int)JobState.Scheduled, (int)JobState.Enqueued, (int)JobState.Processing, (int)JobState.Failed, (int)JobState.Awaiting, (int)JobState.Unroutable],
                "the active states hold a key; the finished ones free it");
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    public async Task TheIndex_RefusesASecondActiveHolderWrittenBySql_SoNoWriteCanBypassIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var finished = (await store.CreateJobAsync(Keyed(), "client", Ct)).JobId;
        await db.ExecuteAsync($"UPDATE bellhop.jobs SET state = {(int)JobState.Succeeded} WHERE id = {Number(finished)}");
        var holder = (await store.CreateJobAsync(Keyed(), "client", Ct)).JobId;

        var refused = await FluentActions.Awaiting(() => db.ExecuteAsync(
                $"UPDATE bellhop.jobs SET state = {(int)JobState.Enqueued} WHERE id = {Number(finished)}"))
            .Should().ThrowAsync<SqlException>();

        refused.Which.Number.Should().Be(_duplicateKeyRow);
        refused.Which.Message.Should().Contain("jobs_unique_key");
        holder.Should().NotBe(finished, "a finished job's key is free");
        (await db.ScalarAsync<int>($"SELECT COUNT(*) FROM bellhop.jobs WHERE unique_key = N'{_key}' AND state = {(int)JobState.Enqueued}")).Should().Be(1);
        (await store.GetJobAsync(finished, Ct))!.State.Should().Be(JobState.Succeeded);
    }

    private static long Number(JobId id) => long.Parse(id.Value, CultureInfo.InvariantCulture);
}
