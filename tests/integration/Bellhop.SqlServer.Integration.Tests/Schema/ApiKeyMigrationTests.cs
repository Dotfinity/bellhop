using Bellhop.Jobs;
using Bellhop.SqlServer.Schema;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;

namespace Bellhop.SqlServer.Tests.Schema;

/// <summary>
/// A database left at schema version 1, with a job written there, migrated to the dashboard API keys of version 2: the
/// table is added empty with binary collations on the name and the hash, the old job reads as it was, keys are stored
/// and read per namespace at once, and migrating again changes nothing.
/// </summary>
public sealed class ApiKeyMigrationTests(SqlServerServer server)
{
    private static readonly DateTimeOffset _createdAt = new(2026, 12, 3, 9, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-337")]
    public async Task ADatabaseAtVersionOne_MigratesToTwo_WithNoKeys_ItsJobReadsAsItWas_KeysWorkAtOnce_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await db.ExecuteAsync($"BEGIN TRANSACTION;\n{Migration(1).Render("bellhop")}\nCOMMIT TRANSACTION;");
        await using var store = db.CreateStore();
        var old = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var atVersionOne = await store.GetSchemaAsync(Ct);

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(2, 3, 4, 5);

        (atVersionOne.StoredVersion, atVersionOne.MinimumVersion).Should().Be((1, 4), "this release's API key statements need version 2, its node samples 3 and its launch statements 4");
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await store.GetJobAsync(old, Ct))!.State.Should().Be(JobState.Enqueued, "the old job reads as it was");
        (await store.AllApiKeysAsync(Ct)).Should().BeEmpty("the keys' table is added empty");
        var before = await db.SnapshotAsync();
        before.Should().Contain(l => l.StartsWith("column api_keys.name #2 nvarchar", StringComparison.Ordinal) && l.Contains("collation=Latin1_General_100_BIN2", StringComparison.Ordinal))
            .And.Contain(l => l.StartsWith("column api_keys.key_hash #4 nvarchar", StringComparison.Ordinal) && l.Contains("collation=Latin1_General_100_BIN2", StringComparison.Ordinal))
            .And.Contain(l => l.StartsWith($"column api_keys.dashboard #6 nvarchar({NewApiKey.MaxDashboardLength * 2},", StringComparison.Ordinal) && l.Contains("nullable=0", StringComparison.Ordinal))
            .And.Contain(l => l.StartsWith("index api_keys.api_keys_pkey CLUSTERED unique=1 primary-key=1", StringComparison.Ordinal) && l.Contains("keys=namespace,name ", StringComparison.Ordinal))
            .And.Contain(l => l.StartsWith("index api_keys.api_keys_namespace_key_hash_key NONCLUSTERED unique=1", StringComparison.Ordinal) && l.Contains("keys=namespace,key_hash ", StringComparison.Ordinal));

        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        await db.ExecuteAsync($"BEGIN TRANSACTION;\n{Migration(2).Render("bellhop")}\nCOMMIT TRANSACTION;");
        await db.ExecuteAsync($"BEGIN TRANSACTION;\n{Migration(2).Render("bellhop")}\nCOMMIT TRANSACTION;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 2 applied again leaves the schema unchanged");

        (await store.CreateApiKeyAsync(Key("deploy", 'a'), Ct)).Should().BeTrue();
        var found = (await store.FindApiKeyAsync(Hash('a'), Ct))!;
        found.Name.Should().Be("deploy");
        found.Dashboard.Should().Be("/jobs", "the migration adds the column the key's dashboard is kept in");
        (await store.ForNamespace("billing").AllApiKeysAsync(Ct)).Should().BeEmpty("another namespace holds none of the default's keys");
        (await store.ForNamespace("billing").CreateApiKeyAsync(Key("deploy", 'a'), Ct))
            .Should().BeTrue("a name and a hash are held per namespace");
        (await db.ScalarAsync<int>("SELECT COUNT(*) FROM bellhop.api_keys")).Should().Be(2);
    }

    private static Migration Migration(int version) => EmbeddedMigrations.All.Single(m => m.Version == version);

    private static NewApiKey Key(string name, char hashDigit) => new()
    {
        Name = name,
        Scope = ApiKeyScope.Operate,
        KeyHash = Hash(hashDigit),
        CreatedBy = "operator",
        Dashboard = "/jobs",
        CreatedAt = _createdAt,
        ExpiresAt = _createdAt.AddDays(90),
    };

    private static string Hash(char digit) => new(digit, NewApiKey.KeyHashLength);
}
