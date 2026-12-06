using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Data.Sqlite;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// Unique keys on the SQLite store: a unique partial index over the namespace and key of the active jobs decides, so
/// creates of one key at once from many workers of the node store one job, and SQL that bypasses the store is refused
/// by the same index.
/// </summary>
public sealed class UniqueKeyStoreTests
{
    private const string _key = "order-42";

    // SQLite's result code for a violated constraint, and its extended code for a unique one.
    private const int _sqliteConstraint = 19;
    private const int _sqliteConstraintUnique = 2067;

    // A unique index over the payload, as a DBA might add: two jobs of one payload conflict on it.
    private const string _onePayloadIndex = "CREATE UNIQUE INDEX \"test_one_payload\" ON \"bellhop_jobs\" (payload)";

    private const string _jobAndHistoryCounts =
        "SELECT (SELECT count(*) FROM \"bellhop_jobs\") || ',' || (SELECT count(*) FROM \"bellhop_job_transitions\")";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewJob Keyed(string key, int n) =>
        new("PlainJob", string.Create(CultureInfo.InvariantCulture, $"{{\"To\":\"p\",\"Count\":{n}}}"), "default", uniqueKey: key);

    // The payload of Keyed(_, 1).
    private static NewJob SamePayload(string? key) => new("PlainJob", "{\"To\":\"p\",\"Count\":1}", "default", uniqueKey: key);

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-107")]
    [Trait("Req", "REQ-150")]
    public async Task CreatesOfOneKeyAtOnce_StoreExactlyOneJob_AndEveryOtherCallAnswersItsId()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);

        for (var round = 0; round < 5; round++)
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"order-{round}");
            var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = Enumerable.Range(0, 12).Select(n => Task.Run(
                async () =>
                {
                    await go.Task;
                    return await store.CreateJobAsync(Keyed(key, n), string.Create(CultureInfo.InvariantCulture, $"worker-{n}"), Ct);
                },
                Ct)).ToArray();
            go.SetResult();
            var creations = await Task.WhenAll(calls);

            var created = creations.Should().ContainSingle(c => c.Outcome == JobCreationOutcome.Created, $"round {round}").Subject;
            creations.Where(c => c != created).Should().OnlyContain(
                c => c.Outcome == JobCreationOutcome.Duplicate && c.JobId == created.JobId, $"round {round}: every other call is told the holder");
            (await db.ReadAsync($"SELECT count(*) FROM \"bellhop_jobs\" WHERE unique_key = '{key}'")).Should().Equal(["1"], $"round {round}");
            (await store.GetJobAsync(created.JobId, Ct))!.UniqueKey.Should().Be(key);
        }
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    public async Task Inspection_TheSchemaHasAUniquePartialIndexOverTheNamespaceAndKeyOfTheActiveJobs()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);

        var definition = (await db.ReadAsync("SELECT sql FROM sqlite_master WHERE type = 'index' AND name = 'bellhop_jobs_unique_key'")).Should().ContainSingle().Subject;
        var flags = await db.ReadAsync(
            "SELECT \"unique\" || ',' || partial FROM pragma_index_list('bellhop_jobs') WHERE name = 'bellhop_jobs_unique_key'");
        var columns = await db.ReadAsync("SELECT name FROM pragma_index_info('bellhop_jobs_unique_key') ORDER BY seqno");

        flags.Should().Equal(["1,1"], "the index is unique and partial");
        columns.Should().Equal(["namespace", "unique_key"], "a key is held per namespace");
        definition.Should().StartWith("CREATE UNIQUE INDEX \"bellhop_jobs_unique_key\" ON \"bellhop_jobs\"")
            .And.Contain("WHERE unique_key IS NOT NULL AND state IN (0, 1, 2, 4, 7, 8)", "the active states: Scheduled, Enqueued, Processing, Failed, Awaiting, Unroutable");
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-100")]
    public async Task TheIndex_RefusesASecondActiveHolderInsertedBySql_ButNotAFinishedOneOrAnotherNamespaces()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        var holder = (await store.CreateJobAsync(Keyed(_key, 1), "client", Ct)).JobId;

        var refused = await FluentActions.Awaiting(() => db.ExecuteAsync(Insert("default", JobState.Enqueued)))
            .Should().ThrowAsync<SqliteException>();
        await db.ExecuteAsync(Insert("default", JobState.Succeeded));
        await db.ExecuteAsync(Insert("other", JobState.Enqueued));

        (refused.Which.SqliteErrorCode, refused.Which.SqliteExtendedErrorCode).Should().Be((_sqliteConstraint, _sqliteConstraintUnique));
        refused.Which.Message.Should().Contain("bellhop_jobs.namespace, bellhop_jobs.unique_key");
        (await db.ReadAsync($"SELECT namespace || ':' || state FROM \"bellhop_jobs\" WHERE unique_key = '{_key}' ORDER BY id"))
            .Should().Equal(["default:1", "default:3", "other:1"], "only the second active holder of the namespace was refused");
        (await store.CreateJobAsync(Keyed(_key, 2), "client", Ct)).Should().BeEquivalentTo(
            new JobCreation(holder, JobCreationOutcome.Duplicate), "the store's holder still holds the key");
    }

    // A unique index the store does not know, added by hand: its conflict is not a held key, so the store must not
    // answer it as a duplicate, or swallow it.
    [Theory]
    [Trait("Req", "TECH-44")]
    [InlineData(null)]
    [InlineData("free-key")]
    public async Task AConflictOnAnotherUniqueIndex_ASingleCreate_FailsWithTheConstraintError_NotADuplicate_AndStoresNothing(string? key)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        await store.CreateJobAsync(Keyed("first", 1), "client", Ct);
        await db.ExecuteAsync(_onePayloadIndex);

        var refused = await FluentActions.Awaiting(() => store.CreateJobAsync(SamePayload(key), "client", Ct))
            .Should().ThrowAsync<SqliteException>();

        (refused.Which.SqliteErrorCode, refused.Which.SqliteExtendedErrorCode).Should().Be((_sqliteConstraint, _sqliteConstraintUnique));
        refused.Which.Message.Should().Contain("bellhop_jobs.payload");
        (await db.ReadAsync(_jobAndHistoryCounts)).Should().Equal(["1,1"], "the refused job's write rolled back");
    }

    [Fact]
    [Trait("Req", "TECH-44")]
    [Trait("Req", "INV-102")]
    public async Task AConflictOnAnotherUniqueIndex_ABulkCreate_FailsWithTheConstraintError_AndStoresNoneOfItsJobs()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore();
        await store.MigrateAsync(Ct);
        await store.CreateJobAsync(Keyed("first", 1), "client", Ct);
        await db.ExecuteAsync(_onePayloadIndex);

        var refused = await FluentActions.Awaiting(() => store.CreateJobsAsync([Keyed("a", 2), SamePayload("b"), Keyed("c", 3)], "client", Ct))
            .Should().ThrowAsync<SqliteException>();

        (refused.Which.SqliteErrorCode, refused.Which.SqliteExtendedErrorCode).Should().Be((_sqliteConstraint, _sqliteConstraintUnique));
        (await db.ReadAsync(_jobAndHistoryCounts)).Should().Equal(["1,1"], "the call is one write transaction, rolled back whole");
    }

    private static string Insert(string namespaceName, JobState state) => $"""
        INSERT INTO "bellhop_jobs" (namespace, name, queue, priority, state, payload, created_at, max_attempts,
            retry_delay_ticks, timeout_ticks, unique_key)
        VALUES ('{namespaceName}', 'PlainJob', 'default', 0, {(int)state}, '{"{}"}', 0, 1, '[]', 0, '{_key}')
        """;
}
