using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store's recurring write is a compare-and-set on the version read and on the database clock's time
/// limit. The schema has no occurrences and no miss records yet, so it finds no job due, refuses a trigger, keeps no
/// record, and refuses a RunAll maximum other than 1 rather than store a job without it.
/// </summary>
public sealed class RecurringWriteStoreTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RecurringJobRecord Job(string name = "nightly-sync") => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Runtime,
        JobName = "plain-job",
        Schedule = "0 * * * *",
        NextRunAt = new DateTimeOffset(2026, 11, 13, 10, 0, 0, TimeSpan.Zero),
    };

    [Fact]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    public async Task AWrite_LandsOnlyBeforeItsTime_ByTheDatabasesClock_AndReturnsTheNewVersion()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        (await store.AddRecurringJobAsync(Job(), Ct)).Should().BeTrue();
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();
        var now = await store.GetUtcNowAsync(Ct);

        (await store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, now), "node-a", Ct))
            .Should().BeNull("the database's clock has already reached the time the write had to land before");
        (await store.WriteRecurringJobAsync(new RecurringJobWrite(read, null, now), "node-a", Ct)).Should().BeNull();
        (await store.GetRecurringJobsAsync(Ct)).Single().Should().Be(read);

        var landed = await store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, now.AddHours(1)), "node-a", Ct);

        landed!.Written.Should().Be((await store.GetRecurringJobsAsync(Ct)).Single());
        (landed.Written!.State, landed.Written.Version > read.Version, landed.Occurrences.Count, landed.Miss).Should().Be(
            (RecurringJobState.Paused, true, 0, (RecurringMiss?)null));
        (await store.WriteRecurringJobAsync(new RecurringJobWrite(landed.Written, null), "node-a", Ct))!.Written.Should().BeNull();
        (await store.GetRecurringJobsAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-214")]
    public async Task AWriteWithMissedInstants_Lands_WithoutARecord_SinceTheSchemaKeepsNone()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        (await store.AddRecurringJobAsync(Job(), Ct)).Should().BeTrue();
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();
        var missed = new MissedInstants(read.NextRunAt!.Value, read.NextRunAt!.Value, 1, 1, RecurringMissDropReason.Paused);

        var landed = await store.WriteRecurringJobAsync(new RecurringJobWrite(read, read with { State = RecurringJobState.Paused }, missed: missed), "node-a", Ct);

        (landed!.Written!.State, landed.Miss).Should().Be((RecurringJobState.Paused, (RecurringMiss?)null));
        (await store.GetRecurringMissesAsync(0, 10, Ct)).Should().BeEmpty();
        (await store.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(30), 10, Ct)).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "TECH-31")]
    public async Task NoJobIsEverFoundDue_AndATriggersWriteIsRefused_ChangingNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        (await store.AddRecurringJobAsync(Job() with { NextRunAt = (await store.GetUtcNowAsync(Ct)).AddDays(-1) }, Ct)).Should().BeTrue();
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();
        var occurrence = new NewOccurrence(read.Name, new NewJob("plain-job", "{}", "default"), OverlapPolicy.Skip, scheduledFor: read.NextRunAt);

        (await store.GetDueRecurringJobsAsync(10, Ct)).Should().BeEmpty("no node triggers on a store that keeps no occurrences");
        await FluentActions.Awaiting(() => store.WriteRecurringJobAsync(RecurringJobWrite.Trigger(read, read.NextRunAt!.Value.AddHours(1), null, [occurrence], null), "node-a", Ct))
            .Should().ThrowAsync<NotSupportedException>().WithMessage("*\"nightly-sync\" was not triggered and nothing was changed*");

        (await store.GetRecurringJobsAsync(Ct)).Single().Should().Be(read);
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "TECH-31")]
    public async Task ARecurringJobWithARunAllMaximumOtherThanOne_IsRefused_ByAddAndByWrite_AndByTheManager_ChangingNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        (await store.AddRecurringJobAsync(Job(), Ct)).Should().BeTrue();
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();
        var runAll = Job("run-all") with { MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 3 };

        await FluentActions.Awaiting(() => store.AddRecurringJobAsync(runAll, Ct))
            .Should().ThrowAsync<NotSupportedException>().WithMessage("*\"run-all\" was not stored or changed*");
        await FluentActions.Awaiting(() => store.ReplaceRecurringAsync(read, read with { MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 2 }, Ct))
            .Should().ThrowAsync<NotSupportedException>();
        await using var node = await JobNode.StartAsync(store);
        var manager = node.Host.Services.GetRequiredService<IRecurringJobManager>();
        await FluentActions.Awaiting(() => manager.AddAsync<PlainJob>(
                "run-all", "0 * * * *", options: new RecurringJobOptions { MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 3 }, ct: Ct))
            .Should().ThrowAsync<NotSupportedException>();

        (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Should().Be(read);
        node.Logged("RecurringManagementFailed").Should().BeEmpty("the store said it changed nothing");
    }
}
