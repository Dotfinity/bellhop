using Bellhop.Hosting;
using Bellhop.SqlServer.Schema;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.Schema;

/// <summary>
/// The SQL a DBA applies by hand instead of letting nodes migrate, from <see cref="BellhopSchema.GetScript"/>: batches
/// separated by <c>GO</c>, applied here in one session as <c>sqlcmd -b -i</c> applies them.
/// </summary>
public sealed class SchemaScriptTests(SqlServerServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Expected => EmbeddedMigrations.ExpectedVersion;

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData("sqlserver")]
    [InlineData("SQLSERVER")]
    [InlineData("SqlServer")]
    public void Provider_IsSqlServerInAnyCase(string provider) =>
        BellhopSchema.GetScript(provider, 0).Should().Be(BellhopSchema.GetScript(BellhopSchema.SqlServer, 0));

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData("postgres")]
    [InlineData("sql server")]
    [InlineData("mssql")]
    [InlineData("")]
    [InlineData(" sqlserver")]
    public void UnknownProvider_Throws(string unknown) =>
        FluentActions.Invoking(() => BellhopSchema.GetScript(unknown, 0))
            .Should().Throw<ArgumentException>().WithParameterName("provider").Which.Message.Should().Contain("\"sqlserver\"");

    [Fact]
    [Trait("Req", "TECH-47")]
    public void NullProviderOrSchema_Throws()
    {
        FluentActions.Invoking(() => BellhopSchema.GetScript(null!, 0)).Should().Throw<ArgumentNullException>().WithParameterName("provider");
        FluentActions.Invoking(() => BellhopSchema.GetScript("sqlserver", 0, null!)).Should().Throw<ArgumentNullException>().WithParameterName("schema");
    }

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void NegativeFromVersion_Throws(int negative) =>
        FluentActions.Invoking(() => BellhopSchema.GetScript("sqlserver", negative))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("fromVersion");

    [Fact]
    [Trait("Req", "TECH-47")]
    public void FromVersionNewerThanExpected_Throws_NamingBothVersions()
    {
        foreach (var newer in new[] { Expected + 1, int.MaxValue })
        {
            FluentActions.Invoking(() => BellhopSchema.GetScript("sqlserver", newer))
                .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("fromVersion")
                .Which.Message.Should().Contain($"Version {newer} is newer than version {Expected}");
        }
    }

    [Theory]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-46")]
    [InlineData("Bellhop")]
    [InlineData("bell-hop")]
    [InlineData("1bellhop")]
    [InlineData("")]
    [InlineData("sys")]
    [InlineData("information_schema")]
    [InlineData("guest")]
    [InlineData("db_owner")]
    [InlineData("db_")]
    [InlineData("bellhop]; DROP SCHEMA dbo; --")]
    [InlineData("a2345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678x")]
    public void InvalidSchemaName_Throws_WithTheRule(string invalid) =>
        FluentActions.Invoking(() => BellhopSchema.GetScript("sqlserver", 0, invalid))
            .Should().Throw<ArgumentException>().WithParameterName("schema")
            .Which.Message.Should().Contain("lowercase letters a-z, digits or underscores").And.Contain("sys, information_schema, guest or start with db_");

    [Fact]
    [Trait("Req", "TECH-47")]
    public void AtTheExpectedVersion_TheScriptIsOnlyComments()
    {
        var script = BellhopSchema.GetScript("sqlserver", Expected);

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
            var script = BellhopSchema.GetScript("sqlserver", from, "orders_jobs");

            var expected = EmbeddedMigrations.All.Where(m => m.Version > from).ToList();
            CountOf(script, "BEGIN TRANSACTION;\n").Should().Be(expected.Count);
            CountOf(script, "COMMIT TRANSACTION;\nGO\n").Should().Be(expected.Count);
            CountOf(script, $"sp_getapplock @Resource = N'{AppLockResource.Migration("orders_jobs")}', @LockMode = 'Exclusive', @LockOwner = 'Transaction'")
                .Should().Be(expected.Count, "the lock a node holds while it migrates, held by the migration's transaction");
            script.Should().Contain("SET XACT_ABORT ON;\n", "an error rolls the whole migration back").And.Contain("sqlcmd -b -i");
            expected.Should().OnlyContain(m => script.Contains(m.Render("orders_jobs"), StringComparison.Ordinal), "the script is the SQL the node runs");
            script.Should().NotContain("[bellhop]", "the script follows the schema it is asked for");
        }
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    public void Script_HoldsNothingSqlcmdWouldReadAsItsOwn()
    {
        var script = BellhopSchema.GetScript("sqlserver", 0);
        var lines = script.Split('\n');

        script.Should().NotContain("$(", "sqlcmd would replace it with a scripting variable");
        lines.Should().NotContain(l => l.TrimStart().StartsWith(':') || l.TrimStart().StartsWith("!!", StringComparison.Ordinal), "sqlcmd would run it as one of its commands");
        lines.Where(l => l.Trim().Equals("GO", StringComparison.OrdinalIgnoreCase)).Should().OnlyContain(l => l == "GO", "a batch separator stands alone");
        TestDatabase.Batches(script).Should().HaveCount(1 + EmbeddedMigrations.All.Count, "one batch of session options, then one per migration");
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
        await using (var migrating = await SqlServerCluster.CreateAsync(reference, 1, schema))
        {
            (await migrating.TryStartAsync(0)).Should().BeNull();
        }

        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await SqlServerCluster.CreateAsync(db, 1, schema, configure: b => b.Configure(o => o.AutoMigrate = false));

        await db.ExecuteScriptAsync(BellhopSchema.GetScript("sqlserver", 0, schema));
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
        var script = BellhopSchema.GetScript("sqlserver", 0);
        await db.ExecuteScriptAsync(script);
        var once = await db.SnapshotAsync();

        await db.ExecuteScriptAsync(script);
        await db.ExecuteScriptAsync(script);

        SchemaSnapshot.Diff(await db.SnapshotAsync(), once).Should().BeEmpty();
        once.Should().Contain($"state version={Expected} maintenance=0");
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "REQ-24")]
    public async Task ScriptForAnotherVersion_AppliedToTheExpectedVersion_FailsNothing_AndChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await db.ExecuteScriptAsync(BellhopSchema.GetScript("sqlserver", 0));
        var before = await db.SnapshotAsync();

        await db.ExecuteScriptAsync(BellhopSchema.GetScript("sqlserver", Expected));

        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("a script at the expected version applies nothing");
    }

    [Fact]
    [Trait("Req", "REQ-23")]
    [Trait("Req", "TECH-47")]
    public async Task AutoMigrateOff_EmptyDatabase_StartFailsNamingTheScriptCall_AndThatScriptLetsTheNodeStart()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var cluster = await SqlServerCluster.CreateAsync(db, 2, "orders_jobs", configure: b => b.Configure(o => o.AutoMigrate = false));

        var failure = await cluster.TryStartAsync(0);

        failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should()
            .StartWith("The store has no Bellhop schema")
            .And.Contain("Bellhop:AutoMigrate is false")
            .And.Contain("Apply the migration script from BellhopSchema.GetScript(\"sqlserver\", fromVersion: 0, schema: \"orders_jobs\") in the Bellhop.SqlServer package");
        cluster.StateOf(0).Should().Be(NodeState.StartupFailed);
        cluster.Nodes[0].Store.MigrateCalls.Should().Be(0);
        (await db.ObjectsOutsideAsync("orders_jobs")).Should().BeEmpty();
        (await db.SnapshotAsync("orders_jobs")).Should().BeEmpty("a node with AutoMigrate off creates nothing");

        await db.ExecuteScriptAsync(BellhopSchema.GetScript("sqlserver", fromVersion: 0, schema: "orders_jobs"));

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
        await using var cluster = await SqlServerCluster.CreateAsync(db, 1);
        await using var blocker = await MigrationBlocker.StartAsync(db);
        var node = cluster.TryStartAsync(0);
        var migrating = await blocker.WaitForBlockedSessionAsync();

        // The script's migration batch names the tables the node's open transaction is creating, so SQL Server holds
        // it while it compiles, before its sp_getapplock runs: it waits for the node either way.
        var script = db.ExecuteScriptAsync(BellhopSchema.GetScript("sqlserver", 0));
        await Polling.UntilAsync(async () => (await db.BlockedByAsync(migrating)).Count == 1, "the script waits for the node's migration");
        var sessions = await db.AppLockSessionsAsync(AppLockResource.Migration("bellhop"));
        script.IsCompleted.Should().BeFalse();
        await blocker.DisposeAsync();
        await script;

        sessions.Should().ContainSingle().Which.Should().Be((migrating, true), "the node holds the lock while the script waits");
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

        var skipping = new Migration(Expected + 2, "adds a table", "IF OBJECT_ID(N'{schema}.later', N'U') IS NULL CREATE TABLE {schema}.later (id bigint);");

        var applying = () => db.ExecuteScriptAsync($"SET XACT_ABORT ON;\nGO\nBEGIN TRANSACTION;\n{skipping.Render("bellhop")}\nCOMMIT TRANSACTION;\nGO\n");

        (await applying.Should().ThrowAsync<SqlException>()).Which.Message.Should()
            .Contain($"version {Expected}").And.Contain($"version {Expected + 1}");
        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(Expected, "a skipped migration is never stamped");
        (await db.ScalarAsync<int>("SELECT CASE WHEN OBJECT_ID(N'bellhop.later', N'U') IS NULL THEN 1 ELSE 0 END")).Should().Be(1, "the failed migration rolled back");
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

        var next = new Migration(Expected + 1, "adds a table", "IF OBJECT_ID(N'{schema}.later', N'U') IS NULL CREATE TABLE {schema}.later (id bigint);");

        await db.ExecuteScriptAsync($"BEGIN TRANSACTION;\n{next.Render("bellhop")}\nCOMMIT TRANSACTION;\nGO\n");
        await db.ExecuteScriptAsync($"BEGIN TRANSACTION;\n{next.Render("bellhop")}\nCOMMIT TRANSACTION;\nGO\n");

        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(Expected + 1);
        (await db.ScalarAsync<int>("SELECT CASE WHEN OBJECT_ID(N'bellhop.later', N'U') IS NULL THEN 0 ELSE 1 END")).Should().Be(1);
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
