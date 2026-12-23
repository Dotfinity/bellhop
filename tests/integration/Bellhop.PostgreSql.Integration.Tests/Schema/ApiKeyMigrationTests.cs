using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// A database the release before left at schema version 16, with a job its nodes wrote, migrated to the dashboard API
/// keys of version 17: the table is added empty, the old job reads as it was, keys are stored and read per namespace at
/// once, and migrating again changes nothing.
/// </summary>
public sealed class ApiKeyMigrationTests(PostgresServer server)
{
    private static readonly DateTimeOffset _createdAt = new(2026, 12, 3, 9, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-337")]
    public async Task ADatabaseAtVersionSixteen_MigratesToSeventeen_WithNoKeys_ItsJobReadsAsItWas_KeysWorkAtOnce_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await ReleaseBefore.MigrateToAsync(db, 16);
        var old = Id(await ReleaseBefore.InsertJobAsync(db, "PlainJob", "default"));
        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(16);
        await using var store = db.CreateStore();

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(17, 18, 19, 20);

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        (await store.GetJobAsync(old, Ct))!.State.Should().Be(JobState.Enqueued, "the old job reads as it was");
        (await store.AllApiKeysAsync(Ct)).Should().BeEmpty("the keys' table is added empty");

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        var migration = EmbeddedMigrations.All.Single(m => m.Version == 17);
        await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 17 applied again leaves the schema unchanged");

        (await store.CreateApiKeyAsync(Key("deploy", 'a'), Ct)).Should().BeTrue();
        var found = (await store.FindApiKeyAsync(Hash('a'), Ct))!;
        found.Name.Should().Be("deploy");
        found.Dashboard.Should().Be("/jobs", "the migration adds the column the key's dashboard is kept in");
        (await store.ForNamespace("billing").AllApiKeysAsync(Ct)).Should().BeEmpty("another namespace holds none of the default's keys");
        (await store.ForNamespace("billing").CreateApiKeyAsync(Key("deploy", 'a'), Ct))
            .Should().BeTrue("a name and a hash are held per namespace");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.api_keys")).Should().Be(2);
    }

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

    private static JobId Id(long id) => new(id.ToString("D19", CultureInfo.InvariantCulture));
}
