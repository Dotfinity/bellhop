using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL schema has no occurrences yet, so the store refuses to create one and to keep a recurring job that
/// lets more than one wait, rather than enqueue a job no overlap policy decided or store a job without its maximum, and
/// it never records a last outcome.
/// </summary>
public sealed class OccurrenceStoreTests(PostgresServer server)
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
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-226")]
    public async Task CreatingAnOccurrence_IsRefused_AndNoJobIsStored_WhileNoneWaitsAndNoneIsListed()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrence = new NewOccurrence("nightly-sync", new NewJob("PlainJob", "{}", "default"), OverlapPolicy.Skip);

        await FluentActions.Awaiting(() => store.CreateOccurrenceAsync(occurrence, "node-a", Ct))
            .Should().ThrowAsync<NotSupportedException>().WithMessage("*\"nightly-sync\" was not triggered and nothing was changed*");

        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
        (await store.StartWaitingOccurrencesAsync(10, "node-a", Ct)).Should().BeEmpty();
        (await store.GetOccurrencesAsync("nightly-sync", Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-233")]
    public async Task ARecurringJobThatLetsMoreThanOneOccurrenceWait_IsRefused_ByAddAndByReplace_ChangingNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        (await store.AddRecurringJobAsync(Job(), Ct)).Should().BeTrue();
        var read = (await store.GetRecurringJobsAsync(Ct)).Single();
        var queued = Job("queued") with { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 3 };

        await FluentActions.Awaiting(() => store.AddRecurringJobAsync(queued, Ct))
            .Should().ThrowAsync<NotSupportedException>().WithMessage("*\"queued\" was not stored or changed*");
        await FluentActions.Awaiting(() => store.ReplaceRecurringJobAsync(read, read with { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 2 }, Ct))
            .Should().ThrowAsync<NotSupportedException>();

        (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Should().Be(read);
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-226")]
    [Trait("Req", "REQ-233")]
    public async Task ManagerCallsThatTheStoreRefuses_AreThrown_WithoutTheMayHaveBeenChangedEntry()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var node = await JobNode.StartAsync(store);
        var manager = node.Host.Services.GetRequiredService<IRecurringJobManager>();
        await manager.AddAsync<PlainJob>("nightly-sync", "0 * * * *", ct: Ct);

        await FluentActions.Awaiting(() => manager.TriggerAsync("nightly-sync", ct: Ct)).Should().ThrowAsync<NotSupportedException>();
        await FluentActions.Awaiting(() => manager.AddAsync<PlainJob>(
                "queued", "0 * * * *", options: new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 3 }, ct: Ct))
            .Should().ThrowAsync<NotSupportedException>();

        node.Logged("RecurringManagementFailed").Should().BeEmpty("the store said it changed nothing");
        (await manager.ListAsync(Ct)).Select(j => j.Name).Should().Equal("nightly-sync");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "REQ-237")]
    public async Task WithNoOccurrence_NoOutcomeIsEverRecorded_AndAPauseOrRemovalSkipsNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var node = await JobNode.StartAsync(store);
        var manager = node.Host.Services.GetRequiredService<IRecurringJobManager>();
        await manager.AddAsync<PlainJob>("nightly-sync", "0 * * * *", ct: Ct);

        (await manager.PauseAsync("nightly-sync", Ct)).Should().BeTrue();
        (await manager.GetLastOutcomeAsync("nightly-sync", Ct)).Should().BeNull();
        (await manager.RemoveAsync("nightly-sync", Ct)).Should().BeTrue();

        (await store.GetLastOutcomeAsync("nightly-sync", Ct)).Should().BeNull();
        (await store.GetOccurrencesAsync("nightly-sync", Ct)).Should().BeEmpty();
        await FluentActions.Awaiting(() => store.GetLastOutcomeAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        node.Logged("RecurringManagementFailed").Should().BeEmpty();
    }
}
