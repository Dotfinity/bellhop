using Bellhop.Hosting;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Scheduling.RecurringTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// However many worker nodes on however many releases start, stop and reconcile at once, the store holds one
/// definition per name, every start succeeds, and the stored definitions settle on what running nodes declare.
/// </summary>
public sealed class RecurringConvergenceTests
{
    private static readonly Release[] _releases =
    [
        new(("weekly-report", Cron.Hourly(), new PlainJob("ops", 1), null), ("digest", Cron.Daily(6), null, null)),
        new(("weekly-report", Cron.Hourly(), new PlainJob("ops", 2), null), ("digest", Cron.Daily(7), null, null)),
        new(("weekly-report", Cron.Daily(8), null, null), ("monthly-report", Cron.Daily(1), null, null)),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-200")]
    [Trait("Req", "SCN-207")]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-18")]
    public async Task NodesStartingAtTheSameMoment_OnAnEmptyStore_AllRun_AndStoreOneDefinitionPerName()
    {
        await RandomCases.ForAllAsync(5, async random =>
        {
            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            var releases = Enumerable.Range(0, random.Next(2, 7)).Select(i => i < 2 ? _releases[i] : random.Pick(_releases)).ToList();
            var nodes = releases.Select(r => JobNode.Create(store, worker: true, claims: false, configure: r.Configure)).ToList();
            try
            {
                await Task.WhenAll(nodes.Select(n => Task.Run(() => n.Host.StartAsync(Ct), Ct)));

                nodes.Should().AllSatisfy(n => n.Host.Node().State.Should().Be(NodeState.Running));
                var stored = await ((IJobStore)store).GetRecurringJobsAsync(Ct);
                stored.Select(j => j.Name).Should().OnlyHaveUniqueItems()
                    .And.BeEquivalentTo(releases.SelectMany(Declared).Distinct());
                foreach (var job in stored)
                {
                    HashesDeclaring(releases, job.Name).Should().Contain(job.DefinitionHash!, $"{job.Name} is the code of one of the nodes");
                }
            }
            finally
            {
                foreach (var node in nodes)
                {
                    await node.DisposeAsync();
                }
            }
        });
    }

    [Fact]
    [Trait("Req", "INV-200")]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-204")]
    public async Task NodeStarts_RacingTheSchedulerCreatingAndUpdatingTheSameNames_AllSucceed_WithOneDefinitionPerName()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var running = await JobNode.StartAsync(store, worker: true, claims: false, configure: _releases[0].Configure);
        var starting = new List<JobNode>();
        try
        {
            for (var round = 0; round < 10; round++)
            {
                // The scheduler is about to create these again, or move them to a running release, as a node starts.
                await store.EditDirectlyAsync("weekly-report", _ => null);
                await store.EditDirectlyAsync("digest", j => j with { DefinitionHash = "a-release-no-node-runs" });
                var node = JobNode.Create(store, worker: true, claims: false, configure: _releases[1 + (round % 2)].Configure);
                starting.Add(node);

                await Task.WhenAll(running.RunHeartbeatsAsync(), Task.Run(() => node.Host.StartAsync(Ct), Ct));

                node.Host.Node().State.Should().Be(NodeState.Running);
                var stored = await ((IJobStore)store).GetRecurringJobsAsync(Ct);
                stored.Select(j => j.Name).Should().OnlyHaveUniqueItems();
                starting.Remove(node);
                await node.DisposeAsync();
                storeClock.Now += NodeLost;
                await running.RunHeartbeatsAsync();
            }
        }
        finally
        {
            foreach (var node in starting)
            {
                await node.DisposeAsync();
            }
        }

        var settled = (await store.RecurringAsync("weekly-report"))!;
        (settled.State, settled.DefinitionHash).Should().Be((RecurringJobState.Active, _releases[0].HashOf("weekly-report")), "only the first release runs now");
    }

    [Fact]
    [Trait("Req", "INV-200")]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-206")]
    [Trait("Req", "REQ-241")]
    public async Task RandomStartsStopsAndPasses_OnSeveralReleases_KeepOneDefinitionPerName_AndSettleOnWhatRunningNodesDeclare()
    {
        await RandomCases.ForAllAsync(6, async random =>
        {
            var storeClock = new ManualClock(JobNode.Start);
            var store = new InMemoryJobStore(storeClock);
            var running = new List<(JobNode Node, Release Release)>();
            try
            {
                for (var step = 0; step < 10; step++)
                {
                    switch (random.Next(4))
                    {
                        case 0 or 1:
                            var starting = Enumerable.Range(0, random.Next(1, 3))
                                .Select(_ => random.Pick(_releases))
                                .Select(r => (Node: JobNode.Create(store, worker: true, claims: false, configure: r.Configure), Release: r))
                                .ToList();
                            running.AddRange(starting);
                            await Task.WhenAll(
                                Task.WhenAll(starting.Select(s => Task.Run(() => s.Node.Host.StartAsync(Ct), Ct))),
                                running.Count > starting.Count ? JobNode.RunHeartbeatsAsync([.. running.Except(starting).Select(r => r.Node)]) : Task.CompletedTask);
                            starting.Should().AllSatisfy(s => s.Node.Host.Node().State.Should().Be(NodeState.Running), "no start fails");
                            break;
                        case 2 when running.Count > 0:
                            var stopping = random.Pick(running);
                            running.Remove(stopping);
                            await stopping.Node.DisposeAsync();
                            break;
                        default:
                            storeClock.Now += TimeSpan.FromMinutes(random.Next(1, 3));
                            if (running.Count > 0)
                            {
                                await JobNode.RunHeartbeatsAsync([.. running.Select(r => r.Node)]);
                            }

                            break;
                    }

                    (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Select(j => j.Name).Should().OnlyHaveUniqueItems($"after step {step}");
                }

                if (running.Count == 0)
                {
                    var last = random.Pick(_releases);
                    running.Add((await JobNode.StartAsync(store, worker: true, claims: false, configure: last.Configure), last));
                }

                await PassAsync(storeClock, NodeLost, [.. running.Select(r => r.Node)]);
                await PassAsync(storeClock, TimeSpan.FromMinutes(2), [.. running.Select(r => r.Node)]);

                var releases = running.Select(r => r.Release).ToList();
                var declared = releases.SelectMany(Declared).ToHashSet();
                foreach (var job in await ((IJobStore)store).GetRecurringJobsAsync(Ct))
                {
                    if (declared.Contains(job.Name))
                    {
                        job.State.Should().Be(RecurringJobState.Active, $"{job.Name} is declared by a running node");
                        HashesDeclaring(releases, job.Name).Should().Contain(job.DefinitionHash!, $"{job.Name} has the code of a running node");
                    }
                    else
                    {
                        job.State.Should().Be(RecurringJobState.Orphaned, $"no running node declares {job.Name}");
                    }
                }

                (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Select(j => j.Name).Should().Contain(declared, "every declared job is stored");
            }
            finally
            {
                foreach (var (node, _) in running)
                {
                    await node.DisposeAsync();
                }
            }
        });
    }

    /// <summary>The names a node on the release declares: its own and the attribute's on the fixture job every node registers.</summary>
    private static IEnumerable<string> Declared(Release release) => [.. release.Code().Declared.Keys, "nightly", "hourly"];

    private static HashSet<string> HashesDeclaring(IEnumerable<Release> releases, string name) =>
        name is "nightly" or "hourly"
            ? [.. JobNodeHashes(name)]
            : [.. releases.Select(r => r.Code().Declared.GetValueOrDefault(name)?.DefinitionHash).OfType<string>()];

    private static IEnumerable<string> JobNodeHashes(string name)
    {
        var node = JobNode.Create(new InMemoryJobStore(new ManualClock(JobNode.Start)), worker: true);
        using var host = node.Host;
        yield return host.Services.GetRequiredService<DeclaredRecurringJobs>().Hashes()[name];
    }
}
