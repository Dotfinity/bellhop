using Bellhop.PostgreSql.Schema;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Schema;

/// <summary>
/// A database the release before left at schema version 3, with a recurring job, migrated to the validity windows of
/// version 4: the job reads as it was with no window, can then be given one, migrating again changes nothing, and a node
/// of this release reads the recurring jobs of a version 3 schema before it migrates.
/// </summary>
public sealed class ValidityWindowMigrationTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-24")]
    public async Task ADatabaseAtVersionThreeWithARecurringJob_MigratesToVersionFour_KeepingItWithNoWindow_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await MigrateToVersionThreeAsync(db);
        await WriteVersionThreeRecurringJobAsync(db);
        await using var store = db.CreateStore();

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20);

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        var columns = await db.ColumnTypesAsync();
        (columns["recurring_jobs.active_from"], columns["recurring_jobs.active_until"]).Should().Be(("timestamp with time zone", "timestamp with time zone"));
        var read = (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;
        (read.Name, read.Origin, read.OverlapPolicy, read.MaxQueuedOccurrences, read.Version).Should().Be(
            ("nightly-sync", RecurringJobOrigin.Configuration, OverlapPolicy.Queue, 3, 7L));
        (read.ActiveFrom, read.ActiveUntil).Should().Be(((DateTimeOffset?)null, (DateTimeOffset?)null), "a job of the release before has no window");

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        await db.ExecuteAsync($"BEGIN;\n{EmbeddedMigrations.All[3].Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 4 applied again leaves the schema unchanged");
        (await store.GetRecurringJobsAsync(Ct)).Should().Equal([read], "and the row as it was");

        var from = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        (await store.ReplaceRecurringAsync(read, read with { ActiveFrom = from, ActiveUntil = from.AddDays(31) }, Ct)).Should().BeTrue();
        var windowed = (await store.GetRecurringJobsAsync(Ct)).Single();
        (windowed.ActiveFrom, windowed.ActiveUntil).Should().Be(((DateTimeOffset?)from, (DateTimeOffset?)from.AddDays(31)), "the old row takes a window once migrated");
    }

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    public async Task OnAVersionThreeSchema_TheRecurringJobsAreReadBeforeTheMigration_WithNoWindow()
    {
        await using var db = await server.CreateDatabaseAsync();
        await MigrateToVersionThreeAsync(db);
        await WriteVersionThreeRecurringJobAsync(db);
        await using var store = db.CreateStore();

        var read = (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;

        (read.Name, read.MaxQueuedOccurrences, read.ActiveFrom, read.ActiveUntil).Should().Be(("nightly-sync", 3, (DateTimeOffset?)null, (DateTimeOffset?)null));
        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(3, "reading changes nothing");
    }

    private static async Task MigrateToVersionThreeAsync(TestDatabase db)
    {
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version <= 3))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        (await db.ScalarAsync<int>("SELECT schema_version FROM bellhop.store_state")).Should().Be(3);
    }

    /// <summary>A recurring job written with the columns version 3 has, as its nodes wrote it.</summary>
    private static Task WriteVersionThreeRecurringJobAsync(TestDatabase db) =>
        db.ExecuteAsync(
            $"""
            INSERT INTO bellhop.recurring_jobs (name, origin, state, job_name, schedule, time_mode, misfire_policy, overlap_policy,
                orphan_policy, allow_runtime_override, definition_hash, next_run_at, max_queued_occurrences, max_run_all_occurrences, version)
            VALUES ('nightly-sync', {(int)RecurringJobOrigin.Configuration}, {(int)RecurringJobState.Active}, 'PlainJob', '0 * * * *', 0, 0,
                {(int)OverlapPolicy.Queue}, 0, false, 'configuration:old', now() + interval '1 day', 3, 1, 7);
            """);
}
