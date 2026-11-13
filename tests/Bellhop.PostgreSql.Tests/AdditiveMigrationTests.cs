using System.Security.Cryptography;
using System.Text;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The CI check over the embedded migrations: within a major version they only add, so nodes of the release before
/// keep working on the schema the next release leaves, and a released migration is never edited.
/// </summary>
public sealed class AdditiveMigrationTests
{
    /// <summary>
    /// The SHA-256 of every released migration's SQL. A migration is never edited once released: nodes that applied it
    /// would never apply the edit. A change is a new migration, which gets its line here.
    /// </summary>
    private static readonly Dictionary<int, string> Released = new()
    {
        [1] = "d8c61b9bb5fb8a442e6c143232d7f44f9611afc2fab8510295de34e8ca962ef6",
    };

    [Fact]
    [Trait("Req", "TECH-127")]
    public void EveryMigrationAfterTheFirst_OnlyAddsOrWidens() =>
        EmbeddedMigrations.All.Skip(1)
            .SelectMany(m => AdditiveMigrationRules.Violations(m.Render("bellhop")).Select(v => $"Migration {m.Version}: {v}"))
            .Should().BeEmpty("a removal waits for the next major version");

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "REQ-24")]
    public void ReleasedMigrations_AreNeverEdited()
    {
        var hashes = EmbeddedMigrations.All.ToDictionary(
            m => m.Version,
            m => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(m.Template))));

        hashes.Should().Equal(Released, "a released migration is never edited, and a new one is pinned here when it is added");
    }

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "TECH-46")]
    public void Migrations_AreNumberedFromOneWithoutGaps_AndTheLastIsTheExpectedVersion()
    {
        EmbeddedMigrations.All.Select(m => m.Version).Should().Equal(Enumerable.Range(1, EmbeddedMigrations.All.Count));
        EmbeddedMigrations.ExpectedVersion.Should().Be(EmbeddedMigrations.All.Count);
        EmbeddedMigrations.All.Should().OnlyContain(m => !string.IsNullOrWhiteSpace(m.Description) && m.Template.Contains("{schema}", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "TECH-46")]
    public void EveryMigrationFile_IsEmbedded_AsTheMigrationOfItsNumber()
    {
        var directory = Path.Combine(RepositoryRoot(), "src", "Bellhop.PostgreSql", "Migrations");
        var files = Directory.GetFiles(directory, "*.sql").Order(StringComparer.Ordinal).ToList();

        files.Select(f => int.Parse(Path.GetFileName(f)[..4], System.Globalization.CultureInfo.InvariantCulture))
            .Should().Equal(EmbeddedMigrations.All.Select(m => m.Version), "each file is a migration, numbered by its name");
        files.Select(f => File.ReadAllText(f).ReplaceLineEndings("\n"))
            .Should().Equal(EmbeddedMigrations.All.Select(m => m.Template), "the node runs the file as it is in the repository");
    }

    [Theory]
    [Trait("Req", "TECH-127")]
    [InlineData("DROP TABLE {schema}.jobs;")]
    [InlineData("DROP INDEX IF EXISTS {schema}.jobs_enqueued;")]
    [InlineData("DROP SEQUENCE {schema}.lease_tokens;")]
    [InlineData("ALTER TABLE {schema}.jobs DROP COLUMN trace_state;")]
    [InlineData("ALTER TABLE {schema}.jobs DROP CONSTRAINT jobs_pkey;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN attempt DROP DEFAULT;")]
    [InlineData("ALTER TABLE {schema}.jobs RENAME COLUMN queue TO queue_name;")]
    [InlineData("ALTER TABLE {schema}.jobs RENAME TO work_items;")]
    [InlineData("ALTER INDEX {schema}.jobs_enqueued RENAME TO jobs_waiting;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN parent_id SET NOT NULL;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN timeout_ticks TYPE integer;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN name SET DATA TYPE varchar(100);")]
    [InlineData("ALTER TABLE {schema}.jobs ADD CONSTRAINT jobs_priority CHECK (priority >= 0);")]
    [InlineData("ALTER TABLE {schema}.jobs ADD UNIQUE (name);")]
    [InlineData("CREATE UNIQUE INDEX IF NOT EXISTS jobs_name ON {schema}.jobs (name);")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN tenant text NOT NULL;")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS tenant text NOT NULL;")]
    [InlineData("DELETE FROM {schema}.job_transitions;")]
    [InlineData("TRUNCATE {schema}.job_index;")]
    [InlineData("CREATE OR REPLACE VIEW {schema}.waiting AS SELECT id FROM {schema}.jobs;")]
    [InlineData("CREATE TABLE IF NOT EXISTS {schema}.tags (job_id bigint);\n-- the old way\ndrop table {schema}.labels;")]
    public void Check_RefusesAMigrationThatRemovesRenamesOrNarrows(string sql) =>
        AdditiveMigrationRules.Violations(sql).Should().NotBeEmpty();

    [Theory]
    [Trait("Req", "TECH-127")]
    [InlineData("CREATE TABLE IF NOT EXISTS {schema}.tags (job_id bigint NOT NULL, tag text NOT NULL, PRIMARY KEY (job_id, tag));")]
    [InlineData("CREATE INDEX IF NOT EXISTS jobs_tenant ON {schema}.jobs (tenant);")]
    [InlineData("CREATE SEQUENCE IF NOT EXISTS {schema}.batch_ids;")]
    [InlineData("CREATE TYPE {schema}.mood AS ENUM ('calm');")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS tenant text NULL;")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN tenant text;")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN weight integer NOT NULL DEFAULT 1;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN priority TYPE bigint;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN name SET DATA TYPE text;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN lease_owner DROP NOT NULL;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN attempt SET DEFAULT 0;")]
    [InlineData("INSERT INTO {schema}.queues (name, is_paused) VALUES ('default', false) ON CONFLICT DO NOTHING;")]
    [InlineData("UPDATE {schema}.store_state SET schema_version = 2 WHERE schema_version < 2;")]
    [InlineData("-- Nothing here is dropped or renamed.\nCREATE INDEX IF NOT EXISTS jobs_x ON {schema}.jobs (id);")]
    public void Check_AcceptsAMigrationThatOnlyAddsOrWidens(string sql) =>
        AdditiveMigrationRules.Violations(sql).Should().BeEmpty();

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Bellhop.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No Bellhop.slnx above {AppContext.BaseDirectory}; the migration check runs from inside the repository.");
    }
}
