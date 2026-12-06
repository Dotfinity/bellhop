using Bellhop.Sqlite.Schema;

namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// The SQL a DBA applies by hand instead of letting the node migrate, from <see cref="BellhopSchema.GetScript"/>, applied
/// here with Microsoft.Data.Sqlite as one command, as sqlite3 applies a script file.
/// </summary>
public sealed class SchemaScriptTests
{
    private const int _expected = 5;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData("sqlite")]
    [InlineData("SQLITE")]
    [InlineData("Sqlite")]
    public void Provider_IsSqliteInAnyCase(string provider) =>
        BellhopSchema.GetScript(provider, 0).Should().Be(BellhopSchema.GetScript(BellhopSchema.Sqlite, 0));

    [Fact]
    [Trait("Req", "TECH-47")]
    public void ProviderName_IsSqlite() => BellhopSchema.Sqlite.Should().Be("sqlite");

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    [InlineData("sqlite3")]
    [InlineData("")]
    [InlineData(" sqlite")]
    public void UnknownProvider_Throws(string unknown) =>
        FluentActions.Invoking(() => BellhopSchema.GetScript(unknown, 0))
            .Should().Throw<ArgumentException>().WithParameterName("provider").Which.Message.Should().Contain("\"sqlite\"");

    [Fact]
    [Trait("Req", "TECH-47")]
    public void NullProviderOrPrefix_Throws()
    {
        FluentActions.Invoking(() => BellhopSchema.GetScript(null!, 0)).Should().Throw<ArgumentNullException>().WithParameterName("provider");
        FluentActions.Invoking(() => BellhopSchema.GetScript("sqlite", 0, null!)).Should().Throw<ArgumentNullException>().WithParameterName("tablePrefix");
    }

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void NegativeFromVersion_Throws(int negative) =>
        FluentActions.Invoking(() => BellhopSchema.GetScript("sqlite", negative))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("fromVersion");

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData(_expected + 1)]
    [InlineData(int.MaxValue)]
    public void FromVersionNewerThanExpected_Throws_NamingBothVersions(int newer) =>
        FluentActions.Invoking(() => BellhopSchema.GetScript("sqlite", newer))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("fromVersion")
            .Which.Message.Should().Contain($"Version {newer} is newer than version {_expected}");

    [Theory]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-46")]
    [InlineData("")]
    [InlineData("Bellhop")]
    [InlineData("bell-hop")]
    [InlineData("sqlite")]
    [InlineData("sqlite_jobs")]
    [InlineData("1bellhop")]
    [InlineData("bellhop\"; DROP TABLE x; --")]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234")]
    public void InvalidPrefix_Throws_WithTheRule(string invalid) =>
        FluentActions.Invoking(() => BellhopSchema.GetScript("sqlite", 0, invalid))
            .Should().Throw<ArgumentException>().WithParameterName("tablePrefix")
            .Which.Message.Should().Contain("lowercase letters a-z, digits or underscores");

    [Fact]
    [Trait("Req", "TECH-47")]
    public void AtTheExpectedVersion_TheScriptIsOnlyComments()
    {
        var script = BellhopSchema.GetScript("sqlite", _expected);

        script.Split('\n').Where(l => l.Length > 0).Should().OnlyContain(l => l.StartsWith("--", StringComparison.Ordinal))
            .And.Contain($"-- The schema is at version {_expected} already: there is nothing to apply.");
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    [Trait("Req", "TECH-126")]
    public void FromVersionZero_TheScriptTurnsOnWriteAheadLoggingFirst_ThenHoldsEachMigrationInItsOwnWriteTransaction()
    {
        var script = BellhopSchema.GetScript("sqlite", 0, "orders_jobs");

        var statements = script.Split('\n').Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("--", StringComparison.Ordinal)).ToList();
        statements[0].Should().Be("PRAGMA journal_mode = WAL;", "it cannot run inside a transaction");
        statements[1].Should().Be("BEGIN IMMEDIATE;");
        statements[^1].Should().Be("COMMIT;");
        CountOf(script, "BEGIN IMMEDIATE;\n").Should().Be(_expected);
        CountOf(script, "COMMIT;\n").Should().Be(_expected);
        foreach (var migration in EmbeddedMigrations.All)
        {
            script.Should().Contain($"BEGIN IMMEDIATE;\n\n{migration.Render("orders_jobs")}\nCOMMIT;\n", "the script is the SQL the node runs");
        }

        script.Should().NotContain("{prefix}");
        statements.Should().NotContain(s => s.Contains("bellhop", StringComparison.Ordinal), "the script follows the prefix it is asked for");
    }

    [Theory]
    [Trait("Req", "TECH-47")]
    [InlineData("bellhop")]
    [InlineData("orders_jobs")]
    public async Task ScriptFromVersionZero_AppliedToANewFile_GivesTheSchemaMigrateAsyncGivesAnotherNewFile(string prefix)
    {
        await using var reference = SqliteTestDatabase.Create();
        await reference.CreateStore(o => o.TablePrefix = prefix).MigrateAsync(Ct);
        await using var db = SqliteTestDatabase.Create();

        await db.ExecuteAsync(BellhopSchema.GetScript("sqlite", 0, prefix));

        (await db.SnapshotAsync(prefix)).Should().Equal(await reference.SnapshotAsync(prefix), "the script is the exact SQL a node runs")
            .And.Contain($"state version={_expected} maintenance=0");
        (await db.ReadAsync("PRAGMA journal_mode")).Should().Equal("wal");
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    public async Task ScriptApplied_TheStoreReadsTheExpectedVersion_AndMigratingAppliesNothing()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.ExecuteAsync(BellhopSchema.GetScript("sqlite", 0, "orders_jobs"));
        var store = db.CreateStore(o => o.TablePrefix = "orders_jobs");

        var schema = await store.GetSchemaAsync(Ct);
        var applied = await store.MigrateAsync(Ct);

        schema.StoredVersion.Should().Be(_expected);
        applied.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    public async Task ScriptAppliedAgain_LeavesTheSchemaUnchanged()
    {
        await using var db = SqliteTestDatabase.Create();
        var script = BellhopSchema.GetScript("sqlite", 0);
        await db.ExecuteAsync(script);
        var once = await db.SnapshotAsync();

        await db.ExecuteAsync(script);
        await db.ExecuteAsync(script);

        (await db.SnapshotAsync()).Should().Equal(once);
    }

    [Fact]
    [Trait("Req", "TECH-47")]
    public async Task ScriptFromTheExpectedVersion_AppliedToAMigratedFile_ChangesNothing()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);
        var migrated = await db.SnapshotAsync();

        await db.ExecuteAsync(BellhopSchema.GetScript("sqlite", _expected));

        (await db.SnapshotAsync()).Should().Equal(migrated);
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
