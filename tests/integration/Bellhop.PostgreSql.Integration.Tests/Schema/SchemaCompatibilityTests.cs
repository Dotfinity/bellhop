using Bellhop.Packaging.Tests.PublicApi;
using Bellhop.Packaging.Tests.Schema;
using Bellhop.PostgreSql.Schema;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// The release gate's schema diff for the PostgreSQL store: a database migrated by the release baseline's migrations, then
/// by this build's, as an upgrading node migrates it, keeps every table, column, index and constraint the baseline made,
/// changed only by widening. Deliberately breaking changes made on such a database are each reported by name.
/// </summary>
public sealed class SchemaCompatibilityTests(PostgresServer server)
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
    [InlineData("ALTER TABLE bellhop.jobs ADD COLUMN shard integer NOT NULL DEFAULT 0;\nCREATE UNIQUE INDEX jobs_shard ON bellhop.jobs (shard);", "adds unique index jobs.jobs_shard")]
    [InlineData("ALTER TABLE bellhop.queues ADD CONSTRAINT queues_is_paused_key UNIQUE (is_paused);", "adds unique constraint queues.queues_is_paused_key")]
    [InlineData("CREATE TABLE bellhop.job_notes (job_id bigint NOT NULL REFERENCES bellhop.jobs (id), note text);",
        "adds foreign key job_notes.job_notes_job_id_fkey referencing jobs without ON DELETE CASCADE or SET NULL")]
    [InlineData(
        "CREATE FUNCTION bellhop.touch() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RETURN NEW; END $$;\n" +
        "CREATE TRIGGER jobs_touch BEFORE UPDATE ON bellhop.jobs FOR EACH ROW EXECUTE FUNCTION bellhop.touch();",
        "adds trigger jobs.jobs_touch to a table the baseline writes")]
    public async Task ABreakingChange_AfterTheBuildsMigrations_IsReported(string fixture, string expected)
    {
        var (db, before) = await BaselineThenBuildThenAsync(fixture);
        await using (db)
        {
            SchemaCompatibility.Violations(before, await SnapshotAsync(db)).Should().ContainSingle().Which.Should().Contain(expected);
        }
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-127")]
    [InlineData("CREATE TABLE bellhop.job_notes (job_id bigint NOT NULL REFERENCES bellhop.jobs (id) ON DELETE CASCADE, note text);")]
    [InlineData("CREATE TABLE bellhop.job_notes (job_id bigint NULL REFERENCES bellhop.jobs (id) ON DELETE SET NULL, note text);")]
    [InlineData("CREATE UNIQUE INDEX jobs_id_name ON bellhop.jobs (id, name);")]
    [InlineData("ALTER TABLE bellhop.jobs ADD COLUMN weight integer NULL;\nCREATE INDEX jobs_weight ON bellhop.jobs (weight);")]
    public async Task AnAdditionTheBaselinesWritesSurvive_AfterTheBuildsMigrations_IsAccepted(string fixture)
    {
        var (db, before) = await BaselineThenBuildThenAsync(fixture);
        await using (db)
        {
            SchemaCompatibility.Violations(before, await SnapshotAsync(db)).Should().BeEmpty();
        }
    }

    // A database of its own with the baseline's schema, snapshotted, then the build's migrations and the fixture on it.
    private async Task<(TestDatabase Db, IReadOnlyList<string> Baseline)> BaselineThenBuildThenAsync(string fixture)
    {
        var baseline = SameMajorBaseline();
        var db = await server.CreateDatabaseAsync();
        try
        {
            await MigrateToBaselineAsync(db, baseline);
            var before = await SnapshotAsync(db);
            await using (var store = db.CreateStore())
            {
                await store.MigrateAsync(Ct);
            }

            await db.ExecuteAsync(fixture);
            return (db, before);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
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
            await db.ExecuteAsync($"BEGIN;\n{new Migration(version, "the baseline's migration", template).Render(_schema)}\nCOMMIT;");
        }
    }

    private static async Task<IReadOnlyList<string>> SnapshotAsync(TestDatabase db)
    {
        await using var connection = await db.OpenAsync();
        return await CompatibilitySnapshot.ReadAsync(connection, _schema, Ct);
    }
}
