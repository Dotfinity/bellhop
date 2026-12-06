using Bellhop.Packaging.Tests.PublicApi;
using Bellhop.Packaging.Tests.Schema;
using Bellhop.Sqlite.Schema;

namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// The release gate's schema diff for the SQLite store: a file migrated by the release baseline's migrations, then by
/// this build's, as an upgrading node migrates it, keeps every table, column, index and constraint the baseline made,
/// changed only by widening. Deliberately breaking changes made on such a file are each reported by name.
/// </summary>
public sealed class SchemaCompatibilityTests
{
    private const string _prefix = "bellhop";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    public async Task TheBuildsMigrations_OnTheBaselinesSchema_OnlyAddOrWiden()
    {
        var baseline = SameMajorBaseline();
        await using var db = SqliteTestDatabase.Create();
        await MigrateToBaselineAsync(db, baseline);
        var before = await SnapshotAsync(db);

        await db.CreateStore().MigrateAsync(Ct);
        var after = await SnapshotAsync(db);

        before.Should().Contain(["table jobs", "column jobs.id | INTEGER | null | no default | autoincrement", "index jobs.jobs_unique_key | unique | namespace, unique_key | where unique_key IS NOT NULL AND state IN (0, 1, 2, 4, 7, 8)"],
            "the snapshot reads the baseline's tables, columns and indexes from the catalog");
        after.Should().Contain($"version {EmbeddedMigrations.ExpectedVersion}");
        SchemaCompatibility.Violations(before, after).Should().BeEmpty(
            "within a major version the build only adds to or widens the schema of {0} ({1})", baseline.Reference, baseline.Version);
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    [InlineData("a dropped column", "ALTER TABLE \"bellhop_jobs\" DROP COLUMN trace_state;", "drops column jobs.trace_state")]
    [InlineData("a dropped table", "DROP TABLE \"bellhop_launches\";", "drops table launches")]
    [InlineData("a dropped index", "DROP INDEX \"bellhop_jobs_by_name\";", "drops index jobs.jobs_by_name")]
    [InlineData("a foreign key that refuses the deletes of jobs",
        "CREATE TABLE \"bellhop_notes\" (job_id INTEGER NOT NULL REFERENCES \"bellhop_jobs\" (id), note TEXT NULL);",
        "adds foreign key notes.foreign key (job_id) referencing jobs without ON DELETE CASCADE or SET NULL")]
    [InlineData("a trigger on the jobs table, named without the prefix",
        "CREATE TRIGGER touch_jobs AFTER UPDATE ON \"bellhop_jobs\" BEGIN SELECT 1; END;",
        "adds trigger jobs.touch_jobs to a table the baseline writes")]
    [InlineData("a unique index over the jobs' names",
        "CREATE UNIQUE INDEX \"bellhop_jobs_name_once\" ON \"bellhop_jobs\" (name);",
        "adds unique index jobs.jobs_name_once")]
    public async Task ABreakingChange_AfterTheBuildsMigrations_IsReported(string what, string fixture, string expected)
    {
        var baseline = SameMajorBaseline();
        await using var db = SqliteTestDatabase.Create();
        await MigrateToBaselineAsync(db, baseline);
        var before = await SnapshotAsync(db);
        await db.CreateStore().MigrateAsync(Ct);

        await db.ExecuteAsync(fixture);

        SchemaCompatibility.Violations(before, await SnapshotAsync(db)).Should().ContainSingle(what).Which.Should().Contain(expected);
    }

    // SQLite cannot alter a column: a narrowed column is a table rebuilt from its own CREATE statement with the column changed.
    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    [InlineData("recurring_job_name TEXT NULL", "recurring_job_name TEXT NOT NULL", "makes column launches.recurring_job_name NOT NULL")]
    [InlineData("job_id INTEGER NULL", "job_id TEXT NULL", "changes the type of column launches.job_id from INTEGER to TEXT")]
    public async Task ANarrowedColumn_InATableRebuiltAfterTheBuildsMigrations_IsReported(string column, string narrowed, string expected)
    {
        var baseline = SameMajorBaseline();
        await using var db = SqliteTestDatabase.Create();
        await MigrateToBaselineAsync(db, baseline);
        var before = await SnapshotAsync(db);
        await db.CreateStore().MigrateAsync(Ct);

        await RebuildAsync(db, $"{_prefix}_launches", sql => sql.Replace(column, narrowed, StringComparison.Ordinal));

        SchemaCompatibility.Violations(before, await SnapshotAsync(db)).Should().ContainSingle().Which.Should().Contain(expected);
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    public async Task ATableRebuiltUnchanged_IsTheSameSchema()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);
        var before = await SnapshotAsync(db);

        await RebuildAsync(db, $"{_prefix}_launches", sql => sql);

        (await SnapshotAsync(db)).Should().Equal(before, "the rebuild the fixtures above use changes nothing by itself");
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    public async Task AnExpressionIndex_ChangedToAnotherExpression_IsReported()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);
        await db.ExecuteAsync("CREATE INDEX \"bellhop_jobs_lower_name\" ON \"bellhop_jobs\" (lower(name), id);");
        var before = await SnapshotAsync(db);

        await db.ExecuteAsync("DROP INDEX \"bellhop_jobs_lower_name\"; CREATE INDEX \"bellhop_jobs_lower_name\" ON \"bellhop_jobs\" (upper(name), id);");

        before.Should().Contain("index jobs.jobs_lower_name | non-unique | lower(name), id | all rows");
        SchemaCompatibility.Violations(before, await SnapshotAsync(db)).Should().ContainSingle()
            .Which.Should().Contain("changes index jobs.jobs_lower_name").And.Contain("upper(name), id");
    }

    private static ReleaseBaseline SameMajorBaseline()
    {
        var baseline = ReleaseBaseline.Current;
        if (!baseline.SameMajor)
        {
            Assert.Skip(
                $"This build ({baseline.BuildVersion}) is a new major version after the baseline {baseline.Version}: breaking schema changes are allowed, " +
                "and the major's breaking-change list in docs/upgrading/ is required instead.");
        }

        return baseline;
    }

    // Each of the baseline's migrations in a write transaction of its own, as its node applied it.
    private static async Task MigrateToBaselineAsync(SqliteTestDatabase db, ReleaseBaseline baseline)
    {
        await db.ExecuteAsync("PRAGMA journal_mode = WAL");
        foreach (var (version, template) in SchemaCompatibility.BaselineMigrations(baseline, "src/Bellhop.Sqlite/Migrations"))
        {
            await db.ExecuteAsync($"BEGIN IMMEDIATE;\n{new Migration(version, "the baseline's migration", template).Render(_prefix)}\nCOMMIT;");
        }
    }

    private static async Task<IReadOnlyList<string>> SnapshotAsync(SqliteTestDatabase db)
    {
        await using var connection = await db.OpenAsync();
        return await CompatibilitySnapshot.ReadAsync(connection, _prefix, Ct);
    }

    private static async Task RebuildAsync(SqliteTestDatabase db, string table, Func<string, string> change)
    {
        var sql = (await db.ReadAsync($"SELECT sql FROM sqlite_master WHERE type = 'table' AND name = '{table}'")).Single();
        var indexes = await db.ReadAsync($"SELECT sql FROM sqlite_master WHERE type = 'index' AND tbl_name = '{table}' AND sql IS NOT NULL");
        var changed = change(sql);
        await db.ExecuteAsync(
            $"""
            BEGIN IMMEDIATE;
            {changed.Replace($"\"{table}\"", $"\"{table}_rebuilt\"", StringComparison.Ordinal)};
            INSERT INTO "{table}_rebuilt" SELECT * FROM "{table}";
            DROP TABLE "{table}";
            ALTER TABLE "{table}_rebuilt" RENAME TO "{table}";
            {string.Join(";\n", indexes)};
            COMMIT;
            """);
    }
}
