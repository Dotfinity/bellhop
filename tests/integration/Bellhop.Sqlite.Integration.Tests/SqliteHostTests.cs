using System.Collections.Concurrent;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests;

/// <summary>
/// Applications that select the SQLite store with <c>UseSqlite</c>, as they would in Program.cs: one worker node on a
/// database file of its own. The node's clock is a fake one, which the tests move a second at a time while they wait.
/// </summary>
public sealed class SqliteHostTests
{
    private static readonly DateTimeOffset _start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-42")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "REQ-22")]
    public async Task AHostWithUseSqliteAndAutoMigrate_OnANewFile_CreatesTheBellhopTables_RunsAndRunsAJobToSucceeded()
    {
        await using var db = SqliteTestDatabase.Create();
        var clock = new FakeTimeProvider(_start);
        var logs = new CapturingLoggerProvider();
        using var host = BuildHost(db, clock, logs);

        await host.StartAsync(Ct);
        var id = (await host.Services.GetRequiredService<IJobClient>().EnqueueAsync(new HostJob("ada"), ct: Ct)).JobId;
        await WaitUntilAsync(host, clock, id, JobState.Succeeded);

        NodeOf(host).State.Should().Be(NodeState.Running);
        logs.Entries.Where(e => e.EventId.Name == "NodeRunning").Should().ContainSingle()
            .Which.Message.Should().Contain("Store: SqliteJobStore, namespace default, schema version 5 (expected 5)");
        host.Services.GetRequiredService<HostRuns>().Payloads.Should().Equal("ada");
        var names = await db.ObjectNamesAsync();
        names.Should().Contain(["bellhop_store_state", "bellhop_jobs", "bellhop_nodes", "bellhop_recurring_jobs"]);
        names.Should().OnlyContain(n => n.StartsWith("bellhop_", StringComparison.Ordinal), "the default prefix names every table and index");
        (await db.ReadAsync("SELECT schema_version FROM \"bellhop_store_state\"")).Should().Equal(["5"], "the node migrated the new file");
        (await db.ReadAsync("PRAGMA journal_mode")).Should().Equal(["wal"]);
        await host.StopAsync(Ct);
    }

    [Fact]
    [Trait("Req", "INV-101")]
    [Trait("Req", "SCN-113")]
    [Trait("Req", "TECH-20")]
    public async Task JobsEnqueuedInTheApplicationsTransaction_RunOnlyWhenItCommits()
    {
        await using var db = SqliteTestDatabase.Create();
        var clock = new FakeTimeProvider(_start);
        using var host = BuildHost(db, clock, new CapturingLoggerProvider());
        await host.StartAsync(Ct);
        var client = host.Services.GetRequiredService<IJobClient>();
        await using var app = await db.OpenAsync();

        await using (var rolledBack = app.BeginTransaction())
        {
            await client.EnqueueAsync(new HostJob("rolled back"), new EnqueueOptions { Transaction = rolledBack }, Ct);
            await rolledBack.RollbackAsync(Ct);
        }

        JobId committed;
        await using (var transaction = app.BeginTransaction())
        {
            committed = (await client.EnqueueAsync(new HostJob("committed"), new EnqueueOptions { Transaction = transaction }, Ct)).JobId;
            await transaction.CommitAsync(Ct);
        }

        await WaitUntilAsync(host, clock, committed, JobState.Succeeded);

        host.Services.GetRequiredService<HostRuns>().Payloads.Should().Equal(["committed"], "the job of the rolled-back transaction is never run");
        (await db.ReadAsync("SELECT payload FROM \"bellhop_jobs\"")).Should().ContainSingle().Which.Should().Contain("\"committed\"");
        await host.StopAsync(Ct);
    }

    private static IHost BuildHost(SqliteTestDatabase db, FakeTimeProvider clock, CapturingLoggerProvider logs)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<HostRuns>();
        builder.Services.AddBellhop(bellhop => bellhop
            .UseSqlite(db.ConnectionString)
            .AddWorker()
            .AddJob<HostJob, HostJobHandler>());
        return builder.Build();
    }

    private static BellhopHostedService NodeOf(IHost host) =>
        host.Services.GetServices<IHostedService>().OfType<BellhopHostedService>().Single();

    // The node polls on its fake clock, so the wait moves it a second at a time until the job reaches the state.
    private static async Task WaitUntilAsync(IHost host, FakeTimeProvider clock, JobId id, JobState state)
    {
        var store = host.Services.GetRequiredService<IJobStore>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while ((await store.GetJobAsync(id, Ct))?.State != state)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until job {id} is {state}.");
            }

            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10, Ct);
        }
    }

    public sealed record HostJob(string To) : IJob;

    public sealed class HostJobHandler(HostRuns runs) : IJobHandler<HostJob>
    {
        public Task HandleAsync(HostJob job, JobContext ctx, CancellationToken ct)
        {
            runs.Payloads.Enqueue(job.To);
            return Task.CompletedTask;
        }
    }

    /// <summary>The jobs the node's handler ran, in order.</summary>
    public sealed class HostRuns
    {
        public ConcurrentQueue<string> Payloads { get; } = new();
    }
}
