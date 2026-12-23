using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests.Schema;

/// <summary>
/// The SQLite store on a file whose schema a later release has widened. Version 5 is the latest schema there is, so a
/// later release is stood in for by what its migration may do within the major version: add a column, a table and an
/// index, and stamp version 6. This release keeps reading and writing that file, reports the stored version as it is,
/// never migrates it back, and a node of this release refuses to start on it as the store's version range says.
/// </summary>
public sealed class SchemaVersionTests
{
    private static readonly DateTimeOffset _start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly JobClaim _claim = new("worker", ["default"], ["PlainJob"], TimeSpan.FromMinutes(5));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-18")]
    [Trait("Req", "TECH-127")]
    public async Task OnASchemaALaterReleaseWidened_TheStoreReadsAndWritesJobs_AndLeavesTheVersionAndTheAddedObjectsAsTheyAre()
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore(clock: new FakeTimeProvider(_start));
        await store.MigrateAsync(Ct);
        var before = (await store.CreateJobAsync(new NewJob("PlainJob", "{\"To\":\"before\"}", "default"), "client", Ct)).JobId;
        await WidenAsync(db);

        var schema = await store.GetSchemaAsync(Ct);
        var applied = await store.MigrateAsync(Ct);
        var after = (await store.CreateJobAsync(new NewJob("PlainJob", "{\"To\":\"after\"}", "default", uniqueKey: "k"), "client", Ct)).JobId;
        var first = (await store.ClaimJobAsync(_claim, Ct))!;
        await store.EndRunAsync(first.Job.Id, first.LeaseToken, "worker", RunOutcome.Succeeded(), Ct);

        (schema.StoredVersion, schema.ExpectedVersion, schema.MinimumVersion).Should().Be((6, 5, 4), "the stored version is reported as it is");
        applied.Should().BeEmpty("a newer schema is never migrated back");
        first.Job.Id.Should().Be(before, "the job stored before the widening is claimed first");
        (await store.GetJobAsync(before, Ct))!.State.Should().Be(JobState.Succeeded);
        (await store.GetJobHistoryAsync(before, Ct))!.Select(t => t.To).Should().Equal(JobState.Enqueued, JobState.Processing, JobState.Succeeded);
        (await store.GetJobAsync(after, Ct))!.UniqueKey.Should().Be("k");
        (await db.ReadAsync("SELECT schema_version FROM \"bellhop_store_state\"")).Should().Equal(["6"]);
        (await db.ReadAsync("SELECT count(*) FROM \"bellhop_jobs\" WHERE added_later = 'kept'")).Should().Equal(["2"], "the added column keeps its default on every row the store wrote");
        (await db.ObjectNamesAsync()).Should().Contain(["bellhop_added_later", "bellhop_jobs_added_later"]);
    }

    [Fact]
    [Trait("Req", "NFR-18")]
    [Trait("Req", "REQ-18")]
    public async Task ANodeOfThisRelease_OnASchemaALaterReleaseMigrated_FailsToStart_NamingBothVersions_AndMigratesNothing()
    {
        await using var db = SqliteTestDatabase.Create();
        await db.CreateStore().MigrateAsync(Ct);
        await WidenAsync(db);
        var schemaBefore = await db.SnapshotAsync();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(_start));
        builder.Services.AddBellhop(bellhop => bellhop.UseSqlite(db.ConnectionString).AddWorker());
        using var host = builder.Build();

        var failure = await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<Exception>();

        Chain(failure.Which).OfType<InvalidOperationException>().Should().Contain(
            e => e.Message.StartsWith("The store's schema is version 6, newer than version 5", StringComparison.Ordinal));
        (await db.SnapshotAsync()).Should().Equal(schemaBefore, "the node changed nothing in the newer schema");
    }

    // What a later release's migration may do within the major version: only add objects, then stamp its version.
    private static Task WidenAsync(SqliteTestDatabase db) => db.ExecuteAsync(
        """
        ALTER TABLE "bellhop_jobs" ADD COLUMN added_later TEXT NOT NULL DEFAULT 'kept';
        CREATE INDEX "bellhop_jobs_added_later" ON "bellhop_jobs" (added_later);
        CREATE TABLE "bellhop_added_later" (id INTEGER PRIMARY KEY);
        UPDATE "bellhop_store_state" SET schema_version = 6;
        """);

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}
