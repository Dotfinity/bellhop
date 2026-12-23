using System.Collections.Concurrent;
using Bellhop.Attributes;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.Health;
using Bellhop.Tests.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Hosting;

/// <summary>
/// Applications share one in-memory store, each under a namespace of its own, each with a handler for the same job
/// name on the same queue, as hosts in one process. An application given the store with UseStore works in its
/// namespace's part of it; a node built over a namespace's store directly (<see cref="JobNode"/>) counts its calls. The
/// store's clock is the test's; each node's clock moves only when the test moves it.
/// </summary>
public sealed class NamespaceHostTests
{
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "NFR-53")]
    public async Task TwoApplicationsGivenOneStore_UnderTwoNamespaces_EachRunsExactlyTheJobsItEnqueued()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var a = await App.StartAsync(root, "orders", worker: true);
        await using var b = await App.StartAsync(root, "billing", worker: true);

        var aIds = new List<JobId>();
        var bIds = new List<JobId>();
        for (var i = 0; i < 20; i++)
        {
            aIds.Add((await a.Client.EnqueueAsync(new SharedNameJob("A", i), ct: Ct)).JobId);
            bIds.Add((await b.Client.EnqueueAsync(new SharedNameJob("B", i), ct: Ct)).JobId);
        }

        await Eventually.Async(
            () => a.Runs.Count == 20 && b.Runs.Count == 20 && Succeeded(root.ForNamespace("orders")) == 20 && Succeeded(root.ForNamespace("billing")) == 20,
            "both applications ran their jobs",
            () =>
            {
                a.Clock.Advance(a.PollInterval);
                b.Clock.Advance(b.PollInterval);
            });

        a.Runs.Runs.Select(r => (r.App, r.Id)).Should().BeEquivalentTo(aIds.Select(id => ("A", id)), "A's workers ran every job A enqueued, and only those");
        b.Runs.Runs.Select(r => (r.App, r.Id)).Should().BeEquivalentTo(bIds.Select(id => ("B", id)));
        a.Runs.Runs.Select(r => r.N).Should().OnlyHaveUniqueItems("each ran once");
        b.Runs.Runs.Select(r => r.N).Should().OnlyHaveUniqueItems();
        var orders = root.ForNamespace("orders");
        var billing = root.ForNamespace("billing");
        a.Host.Services.GetRequiredService<IJobStore>().Should().BeSameAs(orders, "A's store is its namespace's part of the given store");
        b.Host.Services.GetRequiredService<IJobStore>().Should().BeSameAs(billing);
        orders.ListJobs().Should().HaveCount(20).And.OnlyContain(j => j.State == JobState.Succeeded && j.Payload.Contains("\"A\"", StringComparison.Ordinal));
        billing.ListJobs().Should().HaveCount(20).And.OnlyContain(j => j.State == JobState.Succeeded && j.Payload.Contains("\"B\"", StringComparison.Ordinal));
        root.ListJobs().Should().BeEmpty("neither application is in the default namespace");
        foreach (var job in orders.ListJobs())
        {
            orders.History(job.Id).Select(t => t.Node).Should().NotContain(b.NodeId, "B never moved A's job {0}", job.Id);
        }

        foreach (var job in billing.ListJobs())
        {
            billing.History(job.Id).Select(t => t.Node).Should().NotContain(a.NodeId, "A never moved B's job {0}", job.Id);
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task WhileBHasNoRunningNode_ItsWaitingJobsAreNeverClaimedByAsIdleWorker_AndRunOnceANodeOfBStarts()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var bIds = new List<JobId>();
        await using (var bClient = await App.StartAsync(root, "billing", worker: false))
        {
            for (var i = 0; i < 5; i++)
            {
                bIds.Add((await bClient.Client.EnqueueAsync(new SharedNameJob("B", i), ct: Ct)).JobId);
            }
        }

        var aRuns = new RunLog();
        await using var a = await StartNodeAsync(root, "orders", bellhop =>
        {
            bellhop.Services.AddSingleton(aRuns);
            bellhop.AddJob<SharedNameJob, SharedNameJobHandler>();
        });
        var aClaims = new ConcurrentQueue<ClaimedJob?>();
        a.Store.OnClaim = aClaims.Enqueue;
        var before = a.Store.ClaimCalls;
        await Eventually.Async(() => a.Store.ClaimCalls >= before + 10, "A's worker polled ten more times", () => a.Clock.Advance(a.PollInterval));

        aClaims.Should().NotBeEmpty().And.OnlyContain(c => c == null, "A's polling is answered with nothing, however many jobs of B wait");
        aRuns.Count.Should().Be(0);
        var billing = root.ForNamespace("billing");
        foreach (var id in bIds)
        {
            billing.Job(id).State.Should().Be(JobState.Enqueued, "job {0} of B waits for a node of B", id);
            billing.History(id).Should().ContainSingle("nothing claimed job {0}", id);
        }

        await using var b = await App.StartAsync(root, "billing", worker: true);
        await Eventually.Async(() => b.Runs.Count == 5, "B's worker ran B's waiting jobs", () => b.Clock.Advance(b.PollInterval));

        b.Runs.Runs.Select(r => r.Id).Should().BeEquivalentTo(bIds);
        aRuns.Count.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "NFR-53")]
    public async Task AnApplicationOnTheDefaultNamespace_AndAnotherUnderItsOwn_EachRunsItsOwn_AndTheDefaultKeepsWhatWasStoredBefore()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var stored = (await root.CreateJobAsync(new NewJob(SharedNameJob.Name, "{\"App\":\"before\",\"N\":0}", "default"), "old-node", Ct)).JobId;
        await using var plain = await App.StartAsync(root, null, worker: true);
        await using var orders = await App.StartAsync(root, "orders", worker: true);

        var ordersId = (await orders.Client.EnqueueAsync(new SharedNameJob("orders", 1), ct: Ct)).JobId;
        var plainId = (await plain.Client.EnqueueAsync(new SharedNameJob("plain", 1), ct: Ct)).JobId;
        await Eventually.Async(
            () => plain.Runs.Count == 2 && orders.Runs.Count == 1,
            "both applications ran their jobs",
            () =>
            {
                plain.Clock.Advance(plain.PollInterval);
                orders.Clock.Advance(orders.PollInterval);
            });

        plain.Runs.Runs.Select(r => (r.App, r.Id)).Should().BeEquivalentTo([("before", stored), ("plain", plainId)],
            "the application that sets no namespace runs the jobs stored before namespaces, as before");
        orders.Runs.Runs.Select(r => (r.App, r.Id)).Should().Equal([("orders", ordersId)]);
        plain.Host.Node().Store.Should().BeSameAs(root, "the default namespace of the given store is the store itself");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task ARecurringJobDeclaredOnlyInOneNamespace_IsNeitherOrphanedNorTriggeredByTheOthersNodes_WhileItsOwnAreDown()
    {
        var clock = new ManualClock(JobNode.Start);
        var root = new InMemoryJobStore(clock);
        var orders = root.ForNamespace("orders");
        var billing = root.ForNamespace("billing");
        var orphan = new RecurringJobOptions { OrphanPolicy = OrphanPolicy.Delete };
        void DeclareWeekly(BellhopBuilder bellhop) => bellhop.AddRecurring("weekly-report", "0 * * * *", new PlainJob("a", 1), orphan);
        var running = new List<JobNode>();
        var a = await StartRecurringAsync(orders, "orders", DeclareWeekly, running);
        var b = await StartRecurringAsync(billing, "billing", x => x.AddRecurring("daily-digest", "0 * * * *", new PlainJob("b", 1), orphan), running);
        try
        {
            var weekly = (await orders.RecurringAsync("weekly-report"))!;
            (await billing.GetRecurringJobsAsync(Ct)).Select(j => j.Name).Should().Equal(["daily-digest"]);
            (await orders.GetRecurringJobsAsync(Ct)).Select(j => j.Name).Should().Equal(["weekly-report"]);

            await StopAsync(a, running);
            await RecurringTesting.PassAsync(clock, TimeSpan.FromMinutes(70), b);
            await b.RunTriggersAsync();

            (await orders.RecurringAsync("weekly-report")).Should().Be(weekly, "B's nodes neither orphan nor trigger A's job while A's nodes are down");
            (await orders.AllOccurrencesAsync("weekly-report", Ct)).Should().BeEmpty();
            (await billing.AllOccurrencesAsync("daily-digest", Ct)).Should().NotBeEmpty("B's own job ran at 10:00");
            b.Logged("RecurringJobRemoved").Concat(b.Logged("RecurringJobOrphaned")).Should().BeEmpty();

            a = await StartRecurringAsync(orders, "orders", DeclareWeekly, running);
            var daily = (await billing.RecurringAsync("daily-digest"))!;
            await StopAsync(b, running);
            await RecurringTesting.PassAsync(clock, TimeSpan.FromMinutes(15), a);

            (await billing.RecurringAsync("daily-digest")).Should().Be(daily, "A's nodes leave B's job as B's nodes left it");
            a.Logged("RecurringJobRemoved").Concat(a.Logged("RecurringJobOrphaned")).Should().BeEmpty();
        }
        finally
        {
            foreach (var node in running.ToList())
            {
                await StopAsync(node, running);
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task ANodeDeclaringARecurringJobWhoseNameAnotherNamespaceHolds_FailsToStart_SayingNamesAreUniqueAcrossTheStore()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
        void DeclareWeekly(BellhopBuilder bellhop) => bellhop.AddRecurring("weekly-report", "0 * * * *", new PlainJob("x", 1));
        var running = new List<JobNode>();
        try
        {
            await StartRecurringAsync(root.ForNamespace("orders"), "orders", DeclareWeekly, running);
            var held = (await root.ForNamespace("orders").RecurringAsync("weekly-report"))!;
            var billing = JobNode.Create(
                new ObservedStore(root.ForNamespace("billing")),
                worker: true,
                claims: false,
                configure: DeclareWeekly,
                configuration: Namespace("billing"),
                attributedJob: false);
            await using (billing)
            {
                var thrown = await FluentActions.Awaiting(() => billing.Host.StartAsync(Ct)).Should().ThrowAsync<Exception>();

                var failure = thrown.Which as InvalidOperationException ?? thrown.Which.InnerException as InvalidOperationException;
                failure.Should().NotBeNull("the start fails with the store's refusal: {0}", thrown.Which);
                failure!.Message.Should().Contain("weekly-report").And.Contain("unique across the store").And.NotContain("orders",
                    "the message does not tell one application another's namespace");
                billing.Logged("NodeStartFailed").Should().ContainSingle();
                billing.Host.WorkerIsRunning().Should().BeFalse();
            }

            (await root.ForNamespace("orders").RecurringAsync("weekly-report")).Should().Be(held, "the refused node changed nothing of A's");
            (await root.ForNamespace("billing").GetRecurringJobsAsync(Ct)).Should().BeEmpty();
        }
        finally
        {
            foreach (var node in running.ToList())
            {
                await StopAsync(node, running);
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task TheRecurringJobManager_AddingANameAnotherNamespaceHolds_Throws_AndStoresNothing()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var a = await App.StartAsync(root, "orders", worker: false);
        await using var b = await App.StartAsync(root, "billing", worker: false);
        var managerA = a.Host.Services.GetRequiredService<IRecurringJobManager>();
        var managerB = b.Host.Services.GetRequiredService<IRecurringJobManager>();
        await managerA.AddAsync("nightly", "0 3 * * *", new SharedNameJob("A", 1), ct: Ct);

        var thrown = await FluentActions.Awaiting(() => managerB.AddAsync("nightly", "0 3 * * *", new SharedNameJob("B", 1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Message.Should().Contain("nightly").And.Contain("unique across the store").And.NotContain("orders");
        (await root.ForNamespace("billing").GetRecurringJobsAsync(Ct)).Should().BeEmpty();
        (await root.ForNamespace("orders").GetRecurringJobsAsync(Ct)).Select(j => j.Payload).Should().ContainSingle().Which.Should().Contain("\"A\"");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    public async Task ANodeWithANamespace_OverAStoreThatDoesNotKeepNamespaces_FailsToStart_SayingWhy_BeforeWritingAnything()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker().AddJob<PlainJob, NoopHandler<PlainJob>>().AddRecurring("weekly-report", "0 * * * *", new PlainJob("x", 1)),
            storedVersion: 1,
            configuration: Namespace("orders"));

        var failure = await node.StartFailsAsync();

        var cause = failure as InvalidOperationException ?? failure.InnerException as InvalidOperationException;
        cause.Should().NotBeNull("the start fails for the store's missing capability, not something else: {0}", failure);
        cause!.Message.Should().Be(
            $"Bellhop:Namespace is \"orders\", but the store {typeof(RecordingJobStore).FullName} does not keep namespaces " +
            "(StoreCapabilities.Namespaces), so this node would see and claim the jobs of every application sharing it. Use a " +
            "store that keeps namespaces, or remove Bellhop:Namespace to work in the \"default\" namespace.");
        node.IsRunning.Should().BeFalse();
        node.WorkerIsRunning.Should().BeFalse();
        node.Order.Should().NotContain(e => e == "store MigrateAsync" || e == "store WriteRecurringJobAsync" || e.StartsWith("store RecordHeartbeat", StringComparison.Ordinal),
            "the node refuses before it writes to the shared store");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task ANodeOfTheDefaultNamespace_OverAStoreThatDoesNotKeepNamespaces_StartsAsBefore()
    {
        using var node = TestNode.Create(bellhop => bellhop.AddWorker(), storedVersion: 1, configuration: Namespace(StoreNamespace.Default));

        await node.StartAsync();

        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task ANodeWithANamespace_FailsToStart_WhileALiveNodeRecordsNoNamespace_UntilThatNodeIsLost()
    {
        var clock = new ManualClock(JobNode.Start);
        var root = new InMemoryJobStore(clock);
        var heartbeat = clock.Now;
        var observed = new ObservedStore(root.ForNamespace("orders"))
        {
            ChangeNodes = nodes => [.. nodes, OldNode("old-node-2", heartbeat), OldNode("old-node-1", heartbeat)],
        };

        foreach (var at in new[] { heartbeat, heartbeat + TimeSpan.FromMinutes(5) - _tick })
        {
            clock.Now = at;
            var refused = JobNode.Create(observed, worker: true, configuration: Namespace("orders"), attributedJob: false);
            await using (refused)
            {
                var thrown = await FluentActions.Awaiting(() => refused.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

                thrown.Which.Message.Should().Be(
                    "Bellhop:Namespace is \"orders\", but 2 nodes of an earlier Bellhop release, which records no namespace and claims " +
                    "the jobs of every namespace, are alive on the store: old-node-1, old-node-2. Set Bellhop:Namespace only once " +
                    "every node of every application sharing the store runs this release: upgrade or stop those nodes, then start this one again.");
                refused.Logged("NodeStartFailed").Should().ContainSingle();
                refused.Host.WorkerIsRunning().Should().BeFalse();
                refused.Store.HeartbeatCalls.Should().Be(0, "the node refused before it wrote to the shared store");
            }
        }

        clock.Now = heartbeat + TimeSpan.FromMinutes(5);
        await using var started = await JobNode.StartAsync(observed, worker: true, configuration: Namespace("orders"), attributedJob: false);

        started.Logged("NodeRunning").Should().ContainSingle("the nodes that record no namespace are lost by NodeLostAfter");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task ANodeWithANamespace_RefusesBesideOneLiveNodeWithoutNamespace_NamingIt_AndIgnoresALostOne()
    {
        var clock = new ManualClock(JobNode.Start);
        var observed = new ObservedStore(new InMemoryJobStore(clock).ForNamespace("orders"))
        {
            ChangeNodes = nodes => [.. nodes, OldNode("old-live", clock.Now), OldNode("old-lost", clock.Now - TimeSpan.FromMinutes(5))],
        };
        await using var refused = JobNode.Create(observed, worker: true, configuration: Namespace("orders"), attributedJob: false);

        var thrown = await FluentActions.Awaiting(() => refused.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Message.Should().Contain("1 node of an earlier Bellhop release").And.Contain("is alive on the store: old-live.")
            .And.NotContain("old-lost");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task ANodeOfTheDefaultNamespace_StartsBesideALiveNodeThatRecordsNoNamespace()
    {
        var clock = new ManualClock(JobNode.Start);
        var observed = new ObservedStore(new InMemoryJobStore(clock))
        {
            ChangeNodes = nodes => [.. nodes, OldNode("old-node-1", clock.Now)],
        };

        await using var node = await JobNode.StartAsync(observed, worker: true, attributedJob: false);

        node.Logged("NodeRunning").Should().ContainSingle("a node of the default namespace sees what the old node sees, as before");
        node.Host.WorkerIsRunning().Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task MinNodesAlive_CountsOnlyTheNamespacesNodes_NotAnotherNamespacesNorOnesThatRecordNone()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var root = new InMemoryJobStore(storeClock);
        var two = new Dictionary<string, string?> { ["Bellhop:MinNodesAlive"] = "2", ["Bellhop:Namespace"] = "orders" };
        var ordersStore = new ObservedStore(root.ForNamespace("orders"));
        await using var a1 = await JobNode.StartAsync(ordersStore, worker: true, claims: false, configure: x => x.AddHealthCheck(), configuration: two, attributedJob: false);
        await using var b1 = await JobNode.StartAsync(root.ForNamespace("billing"), worker: true, claims: false, configuration: Namespace("billing"), attributedJob: false);
        await using var b2 = await JobNode.StartAsync(root.ForNamespace("billing"), worker: true, claims: false, configuration: Namespace("billing"), attributedJob: false);
        await JobNode.RunHeartbeatsAsync([a1, b1, b2]);
        ordersStore.ChangeNodes = nodes => [.. nodes, OldNode("old-node-1", storeClock.Now)];

        var alone = await a1.CheckHealthAsync();
        await using var a2 = await JobNode.StartAsync(root.ForNamespace("orders"), worker: true, claims: false, configuration: two, attributedJob: false);
        await JobNode.RunHeartbeatsAsync([a1, a2]);
        var withA2 = await a1.CheckHealthAsync();

        alone.Status.Should().Be(HealthStatus.Unhealthy, "billing's two nodes and the node that records no namespace are not orders' nodes");
        alone.Description.Should().Contain("1 worker nodes have sent a heartbeat").And.Contain("MinNodesAlive (2)");
        withA2.Status.Should().NotBe(HealthStatus.Unhealthy, "orders has two live nodes");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task MinNodesAlive_OfTheDefaultNamespace_CountsANodeThatRecordsNoNamespace()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new ObservedStore(new InMemoryJobStore(storeClock));
        var two = new Dictionary<string, string?> { ["Bellhop:MinNodesAlive"] = "2" };
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: x => x.AddHealthCheck(), configuration: two, attributedJob: false);
        await node.RunHeartbeatsAsync();

        var alone = await node.CheckHealthAsync();
        store.ChangeNodes = nodes => [.. nodes, OldNode("old-node-1", storeClock.Now)];
        var withOld = await node.CheckHealthAsync();

        alone.Status.Should().Be(HealthStatus.Unhealthy);
        withOld.Status.Should().NotBe(HealthStatus.Unhealthy, "a node that records no namespace counts as the default namespace's");
    }

    [Fact]
    [Trait("Req", "INV-125")]
    public async Task TheStartupSummary_NamesTheNamespace_BesideTheStoresType()
    {
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder(Namespace("orders"));
        builder.Logging.AddProvider(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UseStore(new InMemoryJobStore(new ManualClock(JobNode.Start))).AddWorker());
        using var host = builder.Build();

        await host.StartAsync(Ct);

        logs.Entries.Where(e => e.EventId.Name == "NodeRunning").Should().ContainSingle()
            .Which.Message.Should().Contain("\n  Store: InMemoryJobStore, namespace orders, schema version 1 (expected 1)\n");
        await host.StopAsync(Ct);
    }

    private static Dictionary<string, string?> Namespace(string name) => new() { ["Bellhop:Namespace"] = name };

    private static NodeRecord OldNode(string node, DateTimeOffset lastHeartbeat) =>
        new() { Node = node, Names = new HashSet<string>([SharedNameJob.Name], StringComparer.Ordinal), LastHeartbeatAt = lastHeartbeat };

    private static int Succeeded(InMemoryJobStore store) => store.ListJobs().Count(j => j.State == JobState.Succeeded);

    /// <summary>A worker node of the namespace over that namespace's own store, so the node's calls are counted on <see cref="JobNode.Store"/>.</summary>
    private static Task<JobNode> StartNodeAsync(InMemoryJobStore root, string ns, Action<BellhopBuilder> configure) =>
        JobNode.StartAsync(root.ForNamespace(ns), worker: true, configure: configure, configuration: Namespace(ns), attributedJob: false);

    private static async Task<JobNode> StartRecurringAsync(IJobStore store, string ns, Action<BellhopBuilder> declare, List<JobNode> running)
    {
        var node = await JobNode.StartAsync(
            store,
            worker: true,
            claims: false,
            configure: declare,
            configuration: Namespace(ns),
            clock: await store.GetUtcNowAsync(Ct),
            attributedJob: false);
        running.Add(node);
        await node.RunHeartbeatsAsync();
        return node;
    }

    private static async Task StopAsync(JobNode node, List<JobNode> running)
    {
        running.Remove(node);
        await node.DisposeAsync();
    }

    /// <summary>The jobs an application's handler ran.</summary>
    internal sealed class RunLog
    {
        private readonly ConcurrentQueue<(string App, int N, JobId Id)> _runs = new();

        public IReadOnlyList<(string App, int N, JobId Id)> Runs => [.. _runs];

        public int Count => _runs.Count;

        public void Add(string app, int n, JobId id) => _runs.Enqueue((app, n, id));
    }

    /// <summary>
    /// An application given the shared store with UseStore, as an application would be, under its namespace (none for
    /// null), on a clock of its own.
    /// </summary>
    private sealed class App : IAsyncDisposable
    {
        private App(IHost host, FakeTimeProvider clock, RunLog runs)
        {
            Host = host;
            Clock = clock;
            Runs = runs;
        }

        public IHost Host { get; }

        public FakeTimeProvider Clock { get; }

        public RunLog Runs { get; }

        public IJobClient Client => Host.Services.GetRequiredService<IJobClient>();

        public TimeSpan PollInterval => Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PollInterval;

        public string NodeId => Host.Services.GetRequiredService<NodeIdentity>().Id;

        public static async Task<App> StartAsync(InMemoryJobStore store, string? ns, bool worker)
        {
            var clock = new FakeTimeProvider(JobNode.Start);
            var runs = new RunLog();
            var builder = HostingTesting.Builder(ns is null ? null : Namespace(ns));
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton(runs);
            builder.Services.AddBellhop(bellhop =>
            {
                bellhop.UseStore(store).AddJob<SharedNameJob, SharedNameJobHandler>();
                _ = worker ? bellhop.AddWorker() : bellhop.AddClient();
            });
            var host = builder.Build();
            await host.StartAsync(Ct);
            return new App(host, clock, runs);
        }

        public async ValueTask DisposeAsync()
        {
            await Host.StopAsync(CancellationToken.None);
            Host.Dispose();
        }
    }
}

/// <summary>The job both applications define, under one name, in the default queue; its payload names the application that enqueued it.</summary>
[JobName(Name)]
public sealed record SharedNameJob(string App, int N) : IJob
{
    public const string Name = "shared-name";
}

internal sealed class SharedNameJobHandler(NamespaceHostTests.RunLog runs) : IJobHandler<SharedNameJob>
{
    public Task HandleAsync(SharedNameJob job, JobContext ctx, CancellationToken ct)
    {
        runs.Add(job.App, job.N, ctx.JobId);
        return Task.CompletedTask;
    }
}
