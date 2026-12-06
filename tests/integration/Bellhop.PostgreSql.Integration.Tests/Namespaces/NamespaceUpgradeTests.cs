using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Namespaces;

/// <summary>
/// The rolling upgrade to namespaces on PostgreSQL: migration 13 only adds, rows written before it are the default
/// namespace's, and the statements of the release before keep working on the schema it leaves. Those write the default
/// namespace, claim and read with no namespace condition, and leave a node's namespace null, which is why a node of
/// another namespace refuses to start beside one of them (<see cref="NamespaceOldNodeTests"/>).
/// </summary>
public sealed class NamespaceUpgradeTests(PostgresServer server)
{
    private static readonly string[] _tablesWithADefault =
        ["batches", "job_index", "jobs", "recurring_jobs", "recurring_misses", "recurring_occurrences", "recurring_outcomes"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "INV-125")]
    public async Task Migration13_OnASchemaTheReleaseBeforeWrote_GivesItsRowsTheDefaultNamespace_AndItsNodesNone()
    {
        await using var db = await server.CreateDatabaseAsync();
        await ReleaseBefore.MigrateToAsync(db, 12);
        var before = await ReleaseBefore.InsertJobAsync(db, "PlainJob", "default", uniqueKey: "order-1");
        await ReleaseBefore.HeartbeatAsync(db, "old-node-1", "PlainJob");
        await using var root = db.CreateStore();

        (await root.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(13, 14, 15, 16, 17, 18, 19, 20);

        var columns = await NamespaceColumnsAsync(db);
        columns.Should().BeEquivalentTo(
            _tablesWithADefault.Select(t => (t, "text", false, (string?)"'default'::text", (string?)"C"))
                .Append(("nodes", "text", true, null, "C"))
                .Append(("api_keys", "text", false, null, "C"))
                .Append(("node_samples", "text", false, null, "C"))
                .Append(("launches", "text", false, null, "C")),
            "every row of the release before is the default namespace's, a node of it records none, and the API keys of " +
            "migration 17, the node samples of 18 and the launches of 19 have no rows from before them, so every one names its namespace");
        var id = new JobId(before.ToString("D19", CultureInfo.InvariantCulture));
        (await root.GetJobAsync(id, Ct))!.UniqueKey.Should().Be("order-1", "the job of the release before is the default namespace's");
        (await root.ForNamespace("orders").GetJobAsync(id, Ct)).Should().BeNull();
        (await root.GetNodesAsync(Ct)).Should().ContainSingle().Which.Namespace.Should().BeNull();
        (await root.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "order-1"), "client", Ct))
            .Should().BeEquivalentTo(new JobCreation(id, JobCreationOutcome.Duplicate), "its key is held in the default namespace");
        (await root.ForNamespace("orders").CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "order-1"), "client", Ct))
            .Outcome.Should().Be(JobCreationOutcome.Created, "and free in another");
    }

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "INV-125")]
    public async Task TheReleaseBeforesInsert_OnSchema11_WritesTheDefaultNamespace_AndItsKeyIsHeldThere()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = await db.CreateMigratedStoreAsync();
        var orders = root.ForNamespace("orders");
        var holderInOrders = (await orders.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "order-2"), "client", Ct)).JobId;

        var inserted = await ReleaseBefore.InsertJobAsync(db, "PlainJob", "default", uniqueKey: "order-2");

        (await db.ScalarAsync<string>($"SELECT namespace FROM bellhop.jobs WHERE id = {inserted}")).Should().Be(StoreNamespace.Default);
        var id = new JobId(inserted.ToString("D19", CultureInfo.InvariantCulture));
        (await root.GetJobAsync(id, Ct)).Should().NotBeNull();
        (await orders.GetJobAsync(id, Ct)).Should().BeNull();
        await FluentActions.Awaiting(() => ReleaseBefore.InsertJobAsync(db, "PlainJob", "default", uniqueKey: "order-2"))
            .Should().ThrowAsync<PostgresException>("the index still refuses the release before a second holder of its key")
            .Where(e => e.SqlState == PostgresErrorCodes.UniqueViolation && e.ConstraintName == "jobs_unique_key");
        (await orders.GetJobAsync(holderInOrders, Ct))!.State.Should().Be(JobState.Enqueued, "orders' holder of the same key is untouched");
    }

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "TECH-44")]
    public async Task TheReleaseBeforesLookupOfAHolderByItsKeyAlone_IsStillAProbeOfTheUniqueIndex()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = await db.CreateMigratedStoreAsync();
        await using var connection = await db.OpenAsync();
        await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection))
        {
            await off.ExecuteNonQueryAsync(Ct);
        }

        var plan = await QueryPlan.ExplainAsync(
            connection,
            "SELECT j.id, j.state FROM bellhop.jobs AS j WHERE j.unique_key = 'order-3' AND j.state IN (0, 1, 2, 4, 7, 8)",
            "COSTS OFF");

        plan.ScansOf("jobs").Select(n => QueryPlan.Text(n, "Index Name")).Should().Equal(["jobs_unique_key"], plan.Describe());
        plan.ScansOf("jobs").Select(n => QueryPlan.Text(n, "Node Type")).Should().NotContain("Seq Scan");
    }

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "INV-125")]
    public async Task TheReleaseBeforesClaim_RunsOnSchema11_AndTakesAWaitingJobOfAnyNamespace_ThroughTheIndexItKnows()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = await db.CreateMigratedStoreAsync();
        var orders = root.ForNamespace("orders");
        var ofOrders = (await orders.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        var claimed = await ReleaseBefore.ClaimAsync(db, "old-node-1", "default", "PlainJob");

        claimed.Should().Be(long.Parse(PostgresJobs.Number(ofOrders), CultureInfo.InvariantCulture), "the release before claims with no namespace condition");
        var job = (await orders.GetJobAsync(ofOrders, Ct))!;
        (job.State, job.LeaseOwner).Should().Be((JobState.Processing, "old-node-1"));
        (await ReleaseBefore.ClaimAsync(db, "old-node-1", "default", "PlainJob")).Should().BeNull("the job is claimed once");
        (await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_indexes WHERE schemaname = 'bellhop' AND indexname IN ('jobs_enqueued', 'jobs_enqueued_namespace')"))
            .Should().Be(2, "the release before's claim index is kept beside the namespaces' one");
    }

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "INV-125")]
    public async Task TheReleaseBeforesHeartbeat_OnSchema11_LeavesTheNodesNamespaceNull_AndSoDoesItsUpsertOverIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var root = await db.CreateMigratedStoreAsync();

        await ReleaseBefore.HeartbeatAsync(db, "old-node-1", "PlainJob");
        await ReleaseBefore.HeartbeatAsync(db, "old-node-1", "PlainJob", "Other");

        var node = (await root.ForNamespace("orders").GetNodesAsync(Ct)).Should().ContainSingle().Which;
        (node.Node, node.Namespace).Should().Be(("old-node-1", (string?)null));
        node.Names.Should().BeEquivalentTo(["PlainJob", "Other"]);
        node.BelongsTo(StoreNamespace.Default).Should().BeTrue("a node that records no namespace counts as the default's");
        node.BelongsTo("orders").Should().BeFalse();
    }

    /// <summary>Each table's namespace column: its type, whether it may be null, its default and its collation.</summary>
    private static async Task<List<(string Table, string Type, bool Nullable, string? Default, string? Collation)>> NamespaceColumnsAsync(TestDatabase db)
    {
        await using var connection = await db.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT table_name, data_type, is_nullable = 'YES', column_default, collation_name
            FROM information_schema.columns
            WHERE table_schema = 'bellhop' AND column_name = 'namespace'
            ORDER BY table_name
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var columns = new List<(string, string, bool, string?, string?)>();
        while (await reader.ReadAsync(Ct))
        {
            columns.Add((reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        return columns;
    }
}
