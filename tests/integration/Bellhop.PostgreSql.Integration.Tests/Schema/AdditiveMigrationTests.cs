using System.Security.Cryptography;
using System.Text;
using Bellhop.PostgreSql.Schema;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// The CI check over the embedded migrations: within a major version they only add, so nodes of the release before
/// keep working on the schema the next release leaves, and a released migration is never edited.
/// </summary>
public sealed class AdditiveMigrationTests(PostgresServer server)
{
    /// <summary>The columns the cases below change, with their types at schema version 1.</summary>
    private static readonly Dictionary<string, string> _versionOneColumns = new(StringComparer.Ordinal)
    {
        ["jobs.name"] = "text",
        ["jobs.priority"] = "integer",
        ["jobs.state"] = "integer",
        ["jobs.created_at"] = "timestamp with time zone",
        ["jobs.timeout_ticks"] = "bigint",
    };

    /// <summary>
    /// The SHA-256 of every released migration's SQL. A migration is never edited once released: nodes that applied it
    /// would never apply the edit. A change is a new migration, which gets its line here; only an edit that leaves
    /// nothing to apply, because every schema the old text could create is the one the new text creates, re-pins one.
    /// </summary>
    private static readonly Dictionary<int, string> _released = new()
    {
        // Re-pinned once: its schema creation now skips CREATE SCHEMA when the schema exists, which creates the same objects
        // and leaves nothing for a node that applied the earlier text to apply.
        [1] = "167d46542af6fd4ee3cd093a77e2463324f89e7c3726a34560c62eeaee413b4b",
        [2] = "3c08cea7d448339cee35c190fde38dfbc1a6935f2ee0de098d2724f942e656af",
        [3] = "a413b4de4ca58389b8c7813880abbcda08ed2bfa0a26d04ac4ecb1637b6667a4",
        [4] = "58c8082c54cc5598a5b37cea46e54f9b7faa5b96441fe5df10402a9123579275",
        [5] = "e90faf801ed648f7f0807ed0e4a611f19d66968c31fd81ecbbc15f9e0c05d4fb",
        [6] = "17d24f05932241e6f21e95a19ecdc4c5de65115d9dba8e5375f6593a168324bf",
        [7] = "cc0b5b02cb505711504e6ded4223d5d8a6b9132e8d7b5d22908030c562c987bf",
        [8] = "6d265fb3a58b248f928d94473f6bc900192be4f0b0aa2af132e924c47713e7c3",
        [9] = "ef8cbbd7e9957b79fa26f9e3d6b4ee16c95d3f79b2ebc0204d094dbddc77100c",
        [10] = "2c9223990373163f11fd38af502c07efab53d0fa6ff3ec9fda4e60e148fea484",
        [11] = "317a04871218c0c577fb310f196a81ab0fa0ce678076707c407be2d92b0ccc79",
        [12] = "8f5380ad4a9e4a832c0b61eeb1c0f6c219bf4cd2487a2cfdd4202e65fef0b37a",
        [13] = "4fafb8723fa8fc5561098ec518d93e1484976fc5b3577c5135f27d24eb1bacad",
        [14] = "a74baa7fe13bf74084e7c5bcb5ced6c448624fa4b5d0fb466e4a8049547745a2",
        [15] = "2aea8b1c0021616bc13ec021abe9980bbcd497f7a69aff2c85426fc141dbade5",
        [16] = "e41a4bfee617be7b1f66d5b32417ee26cafeb8274b1603e68c196eaaeeb09fa2",
        [17] = "fdb1f7e9e81943c5bfa8a9d52702a42ba052f6a2009d6e514b055dbd1034f4a9",
        [18] = "56c004f20e4a261f350e81446a8966797e52caa970e893dbeed8f876038cd313",
        [19] = "9a384e22815c693d8f143b3ebb716e12025ba7582cfc3c0436e99de71da09753",
        [20] = "e035fb453a11cac54d1976ce51de0c4f36e8785c2e0e752985c967f2d19d944a",
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The check reads the migration's own SQL; the version check and stamp that Render adds around it are the store's.
    [Fact]
    [Trait("Req", "TECH-127")]
    public async Task EveryMigrationAfterTheFirst_OnlyAddsOrWidens()
    {
        var violations = new List<string>();
        foreach (var migration in EmbeddedMigrations.All.Skip(1))
        {
            await using var db = await server.CreateDatabaseAsync();
            foreach (var earlier in EmbeddedMigrations.All.Where(m => m.Version < migration.Version))
            {
                await db.ExecuteAsync($"BEGIN;\n{earlier.Render("bellhop")}\nCOMMIT;");
            }

            var columns = await db.ColumnTypesAsync();
            var uniqueIndexes = AdditiveMigrationRules.UniqueIndexes(EmbeddedMigrations.All.Where(m => m.Version < migration.Version).Select(m => m.Template));
            violations.AddRange(AdditiveMigrationRules.Violations(migration.Template, columns, uniqueIndexes).Select(v => $"Migration {migration.Version}: {v}"));
        }

        violations.Should().BeEmpty("a removal waits for the next major version");
    }

    [Fact]
    [Trait("Req", "TECH-127")]
    public async Task TypeChange_IsJudgedAgainstTheColumnsTypeInTheSchemaBeforeIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using (var store = db.CreateStore())
        {
            await store.MigrateAsync(Ct);
        }

        var columns = await db.ColumnTypesAsync();

        columns.Should().Contain(_versionOneColumns, "the cases below assume these types");
        AdditiveMigrationRules.Violations("ALTER TABLE {schema}.jobs ALTER COLUMN priority TYPE bigint;", columns).Should().BeEmpty();
        AdditiveMigrationRules.Violations("ALTER TABLE {schema}.jobs ALTER COLUMN priority TYPE text;", columns).Should().ContainSingle()
            .Which.Should().Contain("changes jobs.priority from integer to text");
        AdditiveMigrationRules.Violations("ALTER TABLE {schema}.jobs ALTER COLUMN created_at TYPE text;", columns).Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "REQ-24")]
    public void ReleasedMigrations_AreNeverEdited()
    {
        var hashes = EmbeddedMigrations.All.ToDictionary(
            m => m.Version,
            m => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(m.Template))));

        hashes.Should().Equal(_released, "a released migration is never edited, and a new one is pinned here when it is added");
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
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN priority TYPE text;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN state TYPE text;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN created_at TYPE text;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN timeout_ticks TYPE bigint USING timeout_ticks / 10;")]
    [InlineData("ALTER TABLE {schema}.jobs ALTER COLUMN unknown_column TYPE bigint;")]
    [InlineData("ALTER SEQUENCE {schema}.lease_tokens RESTART;")]
    [InlineData("SELECT setval('{schema}.lease_tokens', 1);")]
    [InlineData("UPDATE {schema}.jobs SET state = 9 WHERE state = 1;")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN tenant text PRIMARY KEY;")]
    [InlineData("GRANT ALL ON {schema}.jobs TO PUBLIC;")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS tenant_key text NULL;\nCREATE UNIQUE INDEX IF NOT EXISTS jobs_tenant_key ON {schema}.jobs (tenant_key, name);")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS tenant_key text NULL;\nCREATE UNIQUE INDEX IF NOT EXISTS jobs_tenant_key ON {schema}.jobs (lower(tenant_key));")]
    [InlineData("ALTER TABLE {schema}.queues ADD COLUMN IF NOT EXISTS tenant_key text NULL;\nCREATE UNIQUE INDEX IF NOT EXISTS jobs_tenant_key ON {schema}.jobs (tenant_key);")]
    [InlineData("CREATE UNIQUE INDEX IF NOT EXISTS jobs_tenant_key ON {schema}.jobs (tenant_key) WHERE state IN (0, 1);")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS shard integer NOT NULL DEFAULT 0;\nCREATE UNIQUE INDEX IF NOT EXISTS jobs_shard ON {schema}.jobs (shard);")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS shard integer NULL DEFAULT 0;\nCREATE UNIQUE INDEX IF NOT EXISTS jobs_shard ON {schema}.jobs (shard) WHERE shard IS NOT NULL;")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS doubled integer GENERATED ALWAYS AS (priority * 2) STORED;\nCREATE UNIQUE INDEX IF NOT EXISTS jobs_doubled ON {schema}.jobs (doubled);")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS serial bigint GENERATED ALWAYS AS IDENTITY;\nCREATE UNIQUE INDEX IF NOT EXISTS jobs_serial ON {schema}.jobs (serial);")]
    public void Check_RefusesAMigrationThatRemovesRenamesOrNarrows(string sql) =>
        AdditiveMigrationRules.Violations(sql, _versionOneColumns).Should().NotBeEmpty();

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
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS tenant_key text COLLATE \"C\" NULL;\nCREATE UNIQUE INDEX IF NOT EXISTS jobs_tenant_key ON {schema}.jobs (tenant_key)\n    WHERE tenant_key IS NOT NULL AND state IN (0, 1, 2);")]
    [InlineData("ALTER TABLE {schema}.jobs ADD COLUMN a_key text NULL;\nALTER TABLE {schema}.jobs ADD COLUMN b_key text NULL;\nCREATE UNIQUE INDEX jobs_ab ON {schema}.jobs (a_key, b_key);")]
    public void Check_AcceptsAMigrationThatOnlyAddsOrWidens(string sql) =>
        AdditiveMigrationRules.Violations(sql, _versionOneColumns).Should().BeEmpty();

    // The unique index the cases below replace, as the migrations before namespaces leave it.
    private const string _activeStates = "WHERE unique_key IS NOT NULL AND state IN (0, 1, 2, 4, 7, 8);";

    private const string _addTenant = "ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS tenant text COLLATE \"C\" NOT NULL DEFAULT 'none';\n";

    private const string _dropKey = "DROP INDEX IF EXISTS {schema}.jobs_unique_key;\n";

    [Theory]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "TECH-44")]
    [InlineData(_addTenant + _dropKey + "CREATE UNIQUE INDEX IF NOT EXISTS jobs_unique_key ON {schema}.jobs (unique_key, tenant)\n    " + _activeStates)]
    [InlineData(_addTenant + "ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS region text NOT NULL DEFAULT 'eu';\n" + _dropKey +
        "CREATE UNIQUE INDEX jobs_unique_key ON {schema}.jobs (unique_key, tenant, region) " + _activeStates)]
    public void Check_AcceptsAUniqueIndexReplacedUnderItsOwnName_OverItsOldColumnsThenNewDefaultedOnes_WithTheSamePredicate(string sql) =>
        AdditiveMigrationRules.Violations(sql, _versionOneColumns, UniqueIndexesBeforeNamespaces()).Should().BeEmpty();

    [Theory]
    [Trait("Req", "TECH-127")]
    [Trait("Req", "TECH-44")]
    [InlineData("the drop alone", _addTenant + _dropKey)]
    [InlineData("a changed predicate", _addTenant + _dropKey + "CREATE UNIQUE INDEX jobs_unique_key ON {schema}.jobs (unique_key, tenant) WHERE unique_key IS NOT NULL AND state IN (0, 1);")]
    [InlineData("no predicate", _addTenant + _dropKey + "CREATE UNIQUE INDEX jobs_unique_key ON {schema}.jobs (unique_key, tenant);")]
    [InlineData("reordered columns", _addTenant + _dropKey + "CREATE UNIQUE INDEX jobs_unique_key ON {schema}.jobs (tenant, unique_key) " + _activeStates)]
    [InlineData("the old column removed", _addTenant + _dropKey + "CREATE UNIQUE INDEX jobs_unique_key ON {schema}.jobs (tenant) " + _activeStates)]
    [InlineData("no new column", _dropKey + "CREATE UNIQUE INDEX jobs_unique_key ON {schema}.jobs (unique_key) " + _activeStates)]
    [InlineData("an existing column added", _dropKey + "CREATE UNIQUE INDEX jobs_unique_key ON {schema}.jobs (unique_key, name) " + _activeStates)]
    [InlineData("another name", _addTenant + _dropKey + "CREATE UNIQUE INDEX jobs_unique_key_tenant ON {schema}.jobs (unique_key, tenant) " + _activeStates)]
    [InlineData("another table", _addTenant + _dropKey + "CREATE UNIQUE INDEX jobs_unique_key ON {schema}.batches (unique_key, tenant) " + _activeStates)]
    [InlineData("the create before the drop", _addTenant + "CREATE UNIQUE INDEX IF NOT EXISTS jobs_unique_key ON {schema}.jobs (unique_key, tenant) " + _activeStates + "\n" + _dropKey)]
    [InlineData("a new column without a default, which the release before leaves null so its rows never collide",
        "ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS tenant text NULL;\n" + _dropKey + "CREATE UNIQUE INDEX jobs_unique_key ON {schema}.jobs (unique_key, tenant) " + _activeStates)]
    [InlineData("a drop of another unique index", _addTenant + "DROP INDEX IF EXISTS {schema}.jobs_pkey;\nCREATE UNIQUE INDEX jobs_pkey ON {schema}.jobs (id, tenant);")]
    public void Check_RefusesAnyOtherReplacementOfAUniqueIndex(string what, string sql) =>
        AdditiveMigrationRules.Violations(sql, _versionOneColumns, UniqueIndexesBeforeNamespaces()).Should().NotBeEmpty("a replacement with {0} is not the one the check allows", what);

    [Fact]
    [Trait("Req", "TECH-127")]
    public void TheNamespacesMigration_IsAcceptedOnlyAsAReplacementOfTheUniqueIndexItKnows()
    {
        var migration = EmbeddedMigrations.All.Single(m => m.Version == 13);

        AdditiveMigrationRules.Violations(migration.Template, _versionOneColumns, UniqueIndexesBeforeNamespaces()).Should().BeEmpty();
        AdditiveMigrationRules.Violations(migration.Template, _versionOneColumns).Should().Contain(
            v => v.Contains("DROP INDEX", StringComparison.Ordinal), "without the index it replaces, the drop is a removal");
        UniqueIndexesBeforeNamespaces().Should().ContainKey("jobs_unique_key");
    }

    private static IReadOnlyDictionary<string, string> UniqueIndexesBeforeNamespaces() =>
        AdditiveMigrationRules.UniqueIndexes(EmbeddedMigrations.All.Where(m => m.Version < 13).Select(m => m.Template));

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
