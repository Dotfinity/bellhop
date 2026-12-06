using Bellhop.Packaging.Tests.PublicApi;
using Bellhop.Packaging.Tests.Schema;
using Bellhop.SqlServer.Schema;

namespace Bellhop.SqlServer.Tests.Schema;

/// <summary>
/// The release gate's schema diff for the SQL Server store: a database migrated by the release baseline's migrations,
/// then by this build's, as an upgrading node migrates it, keeps every table, column, index and constraint the baseline
/// made, changed only by widening. Deliberately breaking changes made on such a database are each reported by name.
/// </summary>
public sealed class SchemaCompatibilityTests(SqlServerServer server)
{
    private const string _schema = "bellhop";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    public async Task TheBuildsMigrations_OnTheBaselinesSchema_OnlyAddOrWiden()
    {
        var baseline = SameMajorBaseline();
        await using var db = await server.CreateDatabaseAsync();
        await MigrateToBaselineAsync(db, baseline);
        var before = await SnapshotAsync(db);

        await using (var store = db.CreateStore())
        {
            await store.MigrateAsync(Ct);
        }

        var after = await SnapshotAsync(db);

        before.Should().Contain(["table jobs", "column jobs.attempt | int | not null | default ((0))"],
            "the snapshot reads the baseline's tables and columns from the catalog");
        before.Should().Contain(l => l.StartsWith("column jobs.trace_state | nvarchar(512) | null | no default", StringComparison.Ordinal));
        before.Should().Contain(l => l.StartsWith("index jobs.jobs_by_name | non-unique | namespace, name, id | nonclustered where", StringComparison.Ordinal));
        after.Should().Contain($"version {EmbeddedMigrations.ExpectedVersion}");
        SchemaCompatibility.Violations(before, after).Should().BeEmpty(
            "within a major version the build only adds to or widens the schema of {0} ({1})", baseline.Reference, baseline.Version);
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    [InlineData("ALTER TABLE bellhop.jobs DROP COLUMN trace_state;", "drops column jobs.trace_state")]
    [InlineData("ALTER TABLE bellhop.jobs ALTER COLUMN trace_state nvarchar(100) NULL;", "column jobs.trace_state from nvarchar(512) to nvarchar(100)")]
    [InlineData("ALTER TABLE bellhop.jobs ALTER COLUMN timeout_ticks int NOT NULL;", "column jobs.timeout_ticks from bigint to int")]
    [InlineData("ALTER TABLE bellhop.launches ALTER COLUMN recurring_job_name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL;", "makes column launches.recurring_job_name NOT NULL")]
    [InlineData("ALTER TABLE bellhop.jobs DROP CONSTRAINT jobs_attempt_default;", "removes the default ((0)) of column jobs.attempt")]
    [InlineData("DROP TABLE bellhop.launches;", "drops table launches")]
    [InlineData("DROP INDEX jobs_by_name ON bellhop.jobs;", "drops index jobs.jobs_by_name")]
    [InlineData("ALTER TABLE bellhop.throttles DROP CONSTRAINT throttles_rate_limit_check;", "drops constraint throttles.throttles_rate_limit_check")]
    [InlineData("CREATE UNIQUE INDEX jobs_name_once ON bellhop.jobs (name);", "adds unique index jobs.jobs_name_once")]
    [InlineData("CREATE TABLE bellhop.job_notes (job_id bigint NOT NULL CONSTRAINT job_notes_job_fkey REFERENCES bellhop.jobs (id), note nvarchar(100) NULL);",
        "adds foreign key job_notes.job_notes_job_fkey referencing jobs without ON DELETE CASCADE or SET NULL")]
    [InlineData("CREATE TRIGGER bellhop.jobs_touch ON bellhop.jobs AFTER UPDATE AS SET NOCOUNT ON;", "adds trigger jobs.jobs_touch to a table the baseline writes")]
    public async Task ABreakingChange_AfterTheBuildsMigrations_IsReported(string fixture, string expected)
    {
        var baseline = SameMajorBaseline();
        await using var db = await server.CreateDatabaseAsync();
        await MigrateToBaselineAsync(db, baseline);
        var before = await SnapshotAsync(db);
        await using (var store = db.CreateStore())
        {
            await store.MigrateAsync(Ct);
        }

        await db.ExecuteAsync(fixture);

        SchemaCompatibility.Violations(before, await SnapshotAsync(db)).Should().ContainSingle().Which.Should().Contain(expected);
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

    // Each of the baseline's migrations in a transaction of its own, as its node applied it.
    private static async Task MigrateToBaselineAsync(TestDatabase db, ReleaseBaseline baseline)
    {
        foreach (var (version, template) in SchemaCompatibility.BaselineMigrations(baseline, "src/Bellhop.SqlServer/Migrations"))
        {
            await db.ExecuteAsync($"BEGIN TRANSACTION;\n{new Migration(version, "the baseline's migration", template).Render(_schema)}\nCOMMIT TRANSACTION;");
        }
    }

    private static async Task<IReadOnlyList<string>> SnapshotAsync(TestDatabase db)
    {
        await using var connection = await db.OpenAsync();
        return await CompatibilitySnapshot.ReadAsync(connection, _schema, Ct);
    }
}
