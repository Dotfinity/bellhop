using Bellhop.Packaging.Tests;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The release gate's schema diff for the PostgreSQL store: a database migrated by the release baseline's migrations, then
/// by this build's, as an upgrading node migrates it, keeps every table, column, index and constraint the baseline made,
/// changed only by widening. Deliberately breaking changes made on such a database are each reported by name.
/// </summary>
public sealed class SchemaCompatibilityTests(PostgresServer server)
{
    private const string Schema = "bellhop";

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

        before.Should().Contain(
            [
                "table jobs",
                "column jobs.id | bigint | not null | no default | identity always",
                "column jobs.unique_key | text | null | no default | collation \"C\"",
                "index jobs.jobs_pkey | unique | id | using btree",
            ],
            "the snapshot reads the baseline's tables, columns and indexes from the catalog");
        after.Should().Contain($"version {EmbeddedMigrations.ExpectedVersion}");
        SchemaCompatibility.Violations(before, after).Should().BeEmpty(
            "within a major version the build only adds to or widens the schema of {0} ({1})", baseline.Reference, baseline.Version);
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    [InlineData("ALTER TABLE bellhop.jobs DROP COLUMN trace_state;", "drops column jobs.trace_state")]
    [InlineData("ALTER TABLE bellhop.jobs ALTER COLUMN trace_parent TYPE varchar(50);", "column jobs.trace_parent from text to character varying(50)")]
    [InlineData("ALTER TABLE bellhop.jobs ALTER COLUMN timeout_ticks TYPE integer;", "column jobs.timeout_ticks from bigint to integer")]
    [InlineData("ALTER TABLE bellhop.launches ALTER COLUMN recurring_job_name SET NOT NULL;", "makes column launches.recurring_job_name NOT NULL")]
    [InlineData("ALTER TABLE bellhop.jobs ALTER COLUMN attempt DROP DEFAULT;", "removes the default 0 of column jobs.attempt")]
    [InlineData("DROP TABLE bellhop.launches;", "drops table launches")]
    [InlineData("DROP INDEX bellhop.jobs_by_name;", "drops index jobs.jobs_by_name")]
    [InlineData("ALTER TABLE bellhop.throttles DROP CONSTRAINT throttles_rate_limit_check;", "drops constraint throttles.throttles_rate_limit_check")]
    [InlineData("CREATE UNIQUE INDEX jobs_name_once ON bellhop.jobs (name);", "adds unique index jobs.jobs_name_once")]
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
        foreach (var (version, template) in SchemaCompatibility.BaselineMigrations(baseline, "src/Bellhop.PostgreSql/Migrations"))
        {
            await db.ExecuteAsync($"BEGIN;\n{new Migration(version, "the baseline's migration", template).Render(Schema)}\nCOMMIT;");
        }
    }

    private static async Task<IReadOnlyList<string>> SnapshotAsync(TestDatabase db)
    {
        await using var connection = await db.OpenAsync();
        return await CompatibilitySnapshot.ReadAsync(connection, Schema, Ct);
    }
}
