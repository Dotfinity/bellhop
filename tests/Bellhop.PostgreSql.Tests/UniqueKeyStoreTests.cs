using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The PostgreSQL store has no unique index yet, so it refuses a job with a unique key rather than store it without the
/// guarantee that no second active job holds the key.
/// </summary>
public sealed class UniqueKeyStoreTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-31")]
    public async Task JobWithAUniqueKey_IsRefused_AndNothingIsStored()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        await FluentActions.Awaiting(() => store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: "order-42"), "client", Ct))
            .Should().ThrowAsync<NotSupportedException>().WithMessage("*does not enforce unique keys yet, so the job was not stored*");

        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-120")]
    public async Task JobWithoutAUniqueKey_IsCreated_WhateverItsPolicy()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        var creation = await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", duplicatePolicy: DuplicatePolicy.Error), "client", Ct);

        (creation.Outcome, creation.WasDuplicate).Should().Be((JobCreationOutcome.Created, false));
        (await store.GetJobAsync(creation.JobId, Ct))!.UniqueKey.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-31")]
    public async Task ClientCallWithAUniqueKey_IsRefused_WithoutTheMayHaveBeenStoredEntry()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var node = await JobNode.StartAsync(store);

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), new EnqueueOptions { UniqueKey = "order-42" }, Ct))
            .Should().ThrowAsync<NotSupportedException>();

        node.Logged("JobCreationFailed").Should().BeEmpty("the store said it stored nothing");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0);
    }
}
