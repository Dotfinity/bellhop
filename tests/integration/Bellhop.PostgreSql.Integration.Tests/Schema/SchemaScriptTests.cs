using Bellhop.Hosting;
using Bellhop.PostgreSql.Schema;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>The SQL a DBA applies by hand instead of letting nodes migrate, from <see cref="BellhopSchema.GetScript"/>.</summary>
public sealed class SchemaScriptTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Expected => EmbeddedMigrations.ExpectedVersion;

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData("postgres")]
    [InlineData("POSTGRES")]
    [InlineData("Postgres")]
    public void Provider_IsPostgresInAnyCase(string provider) =>
        BellhopSchema.GetScript(provider, 0).Should().Be(BellhopSchema.GetScript(BellhopSchema.Postgres, 0));

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData("sqlserver")]
    [InlineData("postgresql")]
    [InlineData("")]
    [InlineData(" postgres")]
    public void UnknownProvider_Throws(string unknown) =>
        FluentActions.Invoking(() => BellhopSchema.GetScript(unknown, 0))
            .Should().Throw<ArgumentException>().WithParameterName("provider").Which.Message.Should().Contain("\"postgres\"");

    [Fact]
    [Trait("Req", "TECH-47")]
    public void NullProviderOrSchema_Throws()
    {
        FluentActions.Invoking(() => BellhopSchema.GetScript(null!, 0)).Should().Throw<ArgumentNullException>().WithParameterName("provider");
        FluentActions.Invoking(() => BellhopSchema.GetScript("postgres", 0, null!)).Should().Throw<ArgumentNullException>().WithParameterName("schema");
    }

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void NegativeFromVersion_Throws(int negative) =>
        FluentActions.Invoking(() => BellhopSchema.GetScript("postgres", negative))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("fromVersion");

    [Fact]
    [Trait("Req", "TECH-47")]
    public void FromVersionNewerThanExpected_Throws_NamingBothVersions()
    {
        foreach (var newer in new[] { Expected + 1, int.MaxValue })
        {
            FluentActions.Invoking(() => BellhopSchema.GetScript("postgres", newer))
                .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("fromVersion")
                .Which.Message.Should().Contain($"Version {newer} is newer than version {Expected}");
        }
    }

    [Theory]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-46")]
    [InlineData("Bellhop")]
    [InlineData("bell-hop")]
    [InlineData("pg_bellhop")]
    [InlineData("1bellhop")]
    [InlineData("")]
    [InlineData("bellhop\"; DROP SCHEMA public; --")]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234")]
    public void InvalidSchemaName_Throws_WithTheRule(string invalid) =>
        FluentActions.Invoking(() => BellhopSchema.GetScript("postgres", 0, invalid))
            .Should().Throw<ArgumentException>().WithParameterName("schema")
            .Which.Message.Should().Contain("lowercase letters a-z, digits or underscores");

    [Fact]
    [Trait("Req", "TECH-47")]
    public void AtTheExpectedVersion_TheScriptIsOnlyComments()
    {
        var script = BellhopSchema.GetScript("postgres", Expected);

        script.Split('\n').Where(l => l.Length > 0).Should().OnlyContain(l => l.StartsWith("--", StringComparison.Ordinal))
            .And.Contain($"-- The schema is at version {Expected} already: there is nothing to apply.");
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-126")]
    public void Script_HoldsEachMissingMigrationOnce_InItsOwnTransaction_UnderTheNodesMigrationLock()
    {
        for (var from = 0; from < Expected; from++)
        {
            var script = BellhopSchema.GetScript("postgres", from, "orders_jobs");

            var expected = EmbeddedMigrations.All.Where(m => m.Version > from).ToList();
            CountOf(script, "BEGIN;\n").Should().Be(expected.Count);
            CountOf(script, "COMMIT;\n").Should().Be(expected.Count);
            CountOf(script, $"SELECT pg_advisory_xact_lock({AdvisoryLockKey.Migration("orders_jobs")});").Should().Be(expected.Count);
            expected.Should().OnlyContain(m => script.Contains(m.Render("orders_jobs"), StringComparison.Ordinal), "the script is the SQL the node runs");
            script.Should().NotContain("\"bellhop\"", "the script follows the schema it is asked for");
        }
    }

    [Theory]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "REQ-24")]
    [InlineData("bellhop")]
    [InlineData("orders_jobs")]
    public async Task ScriptAppliedByHand_NodeWithAutoMigrateOffStartsWithoutMigrating_AndTheSchemaIsTheOneANodeMigrates(string schema)
    {
        await using var reference = await server.CreateDatabaseAsync();
        await using (var migrating = await PostgresCluster.CreateAsync(reference, 1, schema))
        {
            (await migrating.TryStartAsync(0)).Should().BeNull();
        }

        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await PostgresCluster.CreateAsync(db, 1, schema, configure: b => b.Configure(o => o.AutoMigrate = false));

        await db.ExecuteAsync(BellhopSchema.GetScript("postgres", 0, schema));
        (await cluster.TryStartAsync(0)).Should().BeNull();

        cluster.StateOf(0).Should().Be(NodeState.Running);
        cluster.Nodes[0].Store.MigrateCalls.Should().Be(0);
        cluster.Nodes[0].Logged("NodeRunning").Should().ContainSingle()
            .Which.Message.Should().Contain($"schema version {Expected} (expected {Expected})");
        SchemaSnapshot.Diff(await db.SnapshotAsync(schema), await reference.SnapshotAsync(schema))
            .Should().BeEmpty("the script is the exact SQL a node runs");
        (await db.ObjectsOutsideAsync(schema)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "REQ-24")]
    public async Task ScriptAppliedAgain_LeavesTheSchemaUnchanged()
    {
        await using var db = await server.CreateDatabaseAsync();
        var script = BellhopSchema.GetScript("postgres", 0);
        await db.ExecuteAsync(script);
        var once = await db.SnapshotAsync();

        await db.ExecuteAsync(script);
        await db.ExecuteAsync(script);

        SchemaSnapshot.Diff(await db.SnapshotAsync(), once).Should().BeEmpty();
        once.Should().Contain($"state version={Expected} maintenance=f");
    }

    [Fact]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "TECH-47")]
    public async Task AutoMigrateOff_EmptyDatabase_StartFailsNamingTheScriptCall_AndThatScriptLetsTheNodeStart()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await PostgresCluster.CreateAsync(db, 2, "orders_jobs", configure: b => b.Configure(o => o.AutoMigrate = false));

        var failure = await cluster.TryStartAsync(0);

        failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should()
            .StartWith("The store has no Bellhop schema")
            .And.Contain("Bellhop:AutoMigrate is false")
            .And.Contain("Apply the migration script from BellhopSchema.GetScript(\"postgres\", fromVersion: 0, schema: \"orders_jobs\") in the Bellhop.PostgreSql package");
        cluster.StateOf(0).Should().Be(NodeState.StartupFailed);
        cluster.Nodes[0].Store.MigrateCalls.Should().Be(0);
        (await db.ObjectsOutsideAsync("orders_jobs")).Should().BeEmpty();
        (await db.SnapshotAsync("orders_jobs")).Should().BeEmpty("a node with AutoMigrate off creates nothing");

        await db.ExecuteAsync(BellhopSchema.GetScript("postgres", fromVersion: 0, schema: "orders_jobs"));

        (await cluster.TryStartAsync(1)).Should().BeNull();
        cluster.StateOf(1).Should().Be(NodeState.Running);
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-126")]
    [Trait("Req", "REQ-24")]
    public async Task ScriptAppliedWhileANodeMigrates_WaitsForTheNodesLock_ThenAppliesNothingMore()
    {
        await using var reference = await server.CreateDatabaseAsync();
        await using (var store = reference.CreateStore())
        {
            await store.MigrateAsync(Ct);
        }

        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await PostgresCluster.CreateAsync(db, 1);
        await using var blocker = await MigrationBlocker.StartAsync(db);
        var node = cluster.TryStartAsync(0);
        var migrating = await blocker.WaitForBlockedSessionAsync();

        var script = db.ExecuteAsync(BellhopSchema.GetScript("postgres", 0));
        await Polling.UntilAsync(
            async () => (await db.AdvisoryLockSessionsAsync(AdvisoryLockKey.Migration("bellhop"))).Count == 2,
            "the script waits for the node's migration lock");
        var sessions = await db.AdvisoryLockSessionsAsync(AdvisoryLockKey.Migration("bellhop"));
        await blocker.DisposeAsync();
        await script;

        sessions.Should().HaveCount(2).And.ContainSingle(s => s.Granted).Which.Pid.Should().Be(migrating, "the node holds the lock while the script waits");
        (await node).Should().BeNull();
        cluster.StateOf(0).Should().Be(NodeState.Running);
        SchemaSnapshot.Diff(await db.SnapshotAsync(), await reference.SnapshotAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-46")]
    public async Task MigrationAppliedToASchemaMoreThanOneVersionBehind_FailsNamingBothVersions_AndChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using (var store = db.CreateStore())
        {
            await store.MigrateAsync(Ct);
        }

        var skipping = new Migration(Expected + 2, "adds a table", "CREATE TABLE IF NOT EXISTS {schema}.later (id bigint);");

        var applying = () => db.ExecuteAsync($"BEGIN;\n{skipping.Render("bellhop")}\nCOMMIT;");

        (await applying.Should().ThrowAsync<PostgresException>()).Which.MessageText.Should()
            .Contain($"version {Expected}").And.Contain($"version {Expected + 1}");
        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(Expected, "a skipped migration is never stamped");
        (await db.ScalarAsync<bool>("SELECT to_regclass('bellhop.later') IS NULL")).Should().BeTrue("the failed migration rolled back");
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-46")]
    public async Task MigrationAppliedToTheVersionBeforeIt_IsApplied_AndStampsItsVersion()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using (var store = db.CreateStore())
        {
            await store.MigrateAsync(Ct);
        }

        var next = new Migration(Expected + 1, "adds a table", "CREATE TABLE IF NOT EXISTS {schema}.later (id bigint);");

        await db.ExecuteAsync($"BEGIN;\n{next.Render("bellhop")}\nCOMMIT;");
        await db.ExecuteAsync($"BEGIN;\n{next.Render("bellhop")}\nCOMMIT;");

        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(Expected + 1);
        (await db.ScalarAsync<bool>("SELECT to_regclass('bellhop.later') IS NOT NULL")).Should().BeTrue();
    }

    private static int CountOf(string text, string part)
    {
        var count = 0;
        for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
