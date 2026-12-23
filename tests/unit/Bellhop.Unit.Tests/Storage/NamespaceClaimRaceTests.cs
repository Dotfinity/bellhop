using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// Workers of two namespaces of one in-memory store create, claim, release, retry and finish jobs of the same name in
/// the same queue at once, over random interleavings, and try to claim the other namespace's jobs by id. No claim
/// crosses namespaces, and no job ever has two unexpired claims. The store's clock stands still while they race, so no
/// lease expires: a claim lasts until its holder ends it.
/// </summary>
public sealed class NamespaceClaimRaceTests
{
    private const int _steps = 80;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-125")]
    [Trait("Req", "INV-103")]
    public async Task WorkersOfTwoNamespaces_RacingOnOneQueueAndName_ClaimOnlyTheirOwnJobs_NeverOneTwiceAtOnce()
    {
        var seen = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        await RandomCases.ForAllAsync(30, async random =>
        {
            var root = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
            string[] names = random.Next(3) == 0 ? [StoreNamespace.Default, "billing"] : ["orders", "billing"];
            var sides = names.Select(name => new Side(name, root.ForNamespace(name))).ToList();

            var violations = new ConcurrentQueue<string>();
            var workers = sides.SelectMany(side => Enumerable.Range(0, random.Next(2, 5)).Select(i => (Side: side, Node: $"{side.Name}-worker-{i}"))).ToList();
            using var start = new Barrier(workers.Count);
            var seeds = workers.Select(_ => random.Next()).ToList();

            await Task.WhenAll(workers.Select((worker, i) => Task.Run(
                async () =>
                {
                    var other = sides.Single(s => s != worker.Side);
                    start.SignalAndWait(Ct);
                    await RunWorkerAsync(worker.Side, other, worker.Node, new Random(seeds[i]), violations, seen);
                },
                Ct)));

            foreach (var side in sides)
            {
                await DrainAsync(side, violations);
            }

            violations.Should().BeEmpty();
            foreach (var side in sides)
            {
                Check(side, sides.Single(s => s != side));
            }

            sides[0].Ids.Intersect(sides[1].Ids).Should().BeEmpty("ids are unique across the store");
        });

        string Seen() => string.Join(", ", seen.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key} {kv.Value}"));
        foreach (var move in new[] { "create", "claim", "claim by the other's id", "succeed", "release", "retry", "promote" })
        {
            seen.GetValueOrDefault(move).Should().BeGreaterThan(100, "every move ran often enough to race the others ({0})", Seen());
        }
    }

    private static async Task RunWorkerAsync(
        Side side, Side other, string node, Random random, ConcurrentQueue<string> violations, ConcurrentDictionary<string, int> seen)
    {
        IJobStore store = side.Store;
        var held = new List<ClaimedJob>();
        for (var step = 0; step < _steps; step++)
        {
            var move = random.Next(100);
            if (move < 30)
            {
                // Recorded before the job exists, so a worker that claims it at once finds it recorded.
                var payload = NamespaceStoreChecks.Payload(side.Name, Interlocked.Increment(ref side.Sequence));
                side.Payloads.TryAdd(payload, 0);
                var id = (await store.CreateJobAsync(new NewJob(NamespaceStoreChecks.Name, payload, NamespaceStoreChecks.Queue), node, Ct)).JobId;
                side.Ids.Enqueue(id);
                Count(seen, "create");
            }
            else if (move < 60)
            {
                if (await store.ClaimJobAsync(NamespaceStoreChecks.Claim(node), Ct) is { } claimed)
                {
                    Hold(side, claimed, node, held, violations);
                    Count(seen, "claim");
                }
            }
            else if (move < 68)
            {
                var ids = other.Ids.ToArray();
                if (ids.Length > 0)
                {
                    var target = ids[random.Next(ids.Length)];
                    var byId = await store.ClaimJobByIdAsync(target, node, NamespaceStoreChecks.Lease, Ct);
                    if (byId.Outcome != JobClaimByIdOutcome.NotEnqueued || byId.Claimed is not null)
                    {
                        violations.Enqueue($"{node} of {side.Name} claimed {other.Name}'s job {target} by id: {byId.Outcome}");
                    }

                    Count(seen, "claim by the other's id");
                }
            }
            else if (move < 88 && held.Count > 0)
            {
                var run = held[random.Next(held.Count)];
                held.Remove(run);

                // Given up before the store hears of it, so a claim that follows the end at once finds the job free.
                if (!side.Holders.TryRemove(new KeyValuePair<JobId, string>(run.Job.Id, run.LeaseToken)))
                {
                    violations.Enqueue($"{node} held {side.Name}'s job {run.Job.Id} under {run.LeaseToken}, but the record says otherwise");
                }

                var end = random.Next(3);
                var ended = end switch
                {
                    0 => await store.EndRunAsync(run.Job.Id, run.LeaseToken, node, RunOutcome.Succeeded(), Ct) is not null,
                    1 => await store.EndRunAsync(run.Job.Id, run.LeaseToken, node, RunOutcome.HandedBack, Ct) is not null,
                    _ => await store.EndRunAsync(run.Job.Id, run.LeaseToken, node, RunOutcome.Failed(ConformanceJobs.Failure, TimeSpan.Zero, JobTransitionReason.Failed), Ct) is not null,
                };
                if (!ended)
                {
                    violations.Enqueue($"{node} could not end its own claim of {side.Name}'s job {run.Job.Id}");
                }

                Count(seen, end switch { 0 => "succeed", 1 => "release", _ => "retry" });
            }
            else if (move < 95)
            {
                if ((await store.PromoteDueJobsAsync(5, TimeSpan.FromSeconds(1), node, Ct)).Promoted.Count > 0)
                {
                    Count(seen, "promote");
                }
            }
            else
            {
                if ((await store.RecoverExpiredLeasesAsync(5, node, Ct)).Count > 0)
                {
                    violations.Enqueue($"{node} recovered a lease, though no lease can have expired");
                }

                foreach (var run in held)
                {
                    if (await store.RenewLeaseAsync(run.Job.Id, run.LeaseToken, NamespaceStoreChecks.Lease, Ct) is null)
                    {
                        violations.Enqueue($"{node} could not renew its own claim of {side.Name}'s job {run.Job.Id}");
                    }
                }
            }
        }

        foreach (var run in held)
        {
            side.Holders.TryRemove(new KeyValuePair<JobId, string>(run.Job.Id, run.LeaseToken));
            if (await store.EndRunAsync(run.Job.Id, run.LeaseToken, node, RunOutcome.Succeeded(), Ct) is null)
            {
                violations.Enqueue($"{node} could not finish its own claim of {side.Name}'s job {run.Job.Id}");
            }
        }
    }

    private static void Hold(Side side, ClaimedJob claimed, string node, List<ClaimedJob> held, ConcurrentQueue<string> violations)
    {
        if (!side.Payloads.ContainsKey(claimed.Job.Payload))
        {
            violations.Enqueue($"{node} of {side.Name} claimed job {claimed.Job.Id} with payload {claimed.Job.Payload}, which {side.Name} never created");
        }

        if (!side.Holders.TryAdd(claimed.Job.Id, claimed.LeaseToken))
        {
            violations.Enqueue($"{node} claimed {side.Name}'s job {claimed.Job.Id} while another unexpired claim held it");
        }

        held.Add(claimed);
    }

    /// <summary>Promotes, claims and finishes what is left, one call at a time, as a last worker of the namespace.</summary>
    private static async Task DrainAsync(Side side, ConcurrentQueue<string> violations)
    {
        IJobStore store = side.Store;
        var node = $"{side.Name}-drain";
        while (true)
        {
            await store.PromoteDueJobsAsync(1000, TimeSpan.FromSeconds(1), node, Ct);
            if (await store.ClaimJobAsync(NamespaceStoreChecks.Claim(node), Ct) is not { } claimed)
            {
                return;
            }

            if (!side.Payloads.ContainsKey(claimed.Job.Payload))
            {
                violations.Enqueue($"the drain of {side.Name} claimed {claimed.Job.Payload}, which {side.Name} never created");
            }

            await store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, node, RunOutcome.Succeeded(), Ct);
        }
    }

    private static void Check(Side side, Side other)
    {
        side.Holders.Should().BeEmpty("every claim of {0} was ended", side.Name);
        var jobs = side.Store.ListJobs();
        jobs.Select(j => j.Payload).Should().BeEquivalentTo(side.Payloads.Keys, "{0} holds exactly the jobs it created, none of {1}'s", side.Name, other.Name);
        jobs.Should().OnlyContain(j => j.State == JobState.Succeeded, "every job of {0} ran to its end in {0}", side.Name);
        foreach (var job in jobs)
        {
            var history = side.Store.History(job.Id);
            for (var i = 1; i < history.Count; i++)
            {
                history[i].From.Should().Be(history[i - 1].To, "{0}'s job {1} moves one step at a time: no second claim while one holds it", side.Name, job.Id);
            }

            history.Select(t => t.Node).Should().OnlyContain(
                n => n.StartsWith(side.Name + "-", StringComparison.Ordinal), "only {0}'s own workers ever moved {0}'s job {1}", side.Name, job.Id);
        }
    }

    private static void Count(ConcurrentDictionary<string, int> seen, string move) => seen.AddOrUpdate(move, 1, (_, n) => n + 1);

    private sealed class Side(string name, InMemoryJobStore store)
    {
        public int Sequence;

        public string Name { get; } = name;

        public InMemoryJobStore Store { get; } = store;

        /// <summary>Every payload this namespace created; each names the namespace and a number of its own.</summary>
        public ConcurrentDictionary<string, byte> Payloads { get; } = new(StringComparer.Ordinal);

        public ConcurrentQueue<JobId> Ids { get; } = new();

        /// <summary>The token of the one claim that holds each job, while a worker holds it.</summary>
        public ConcurrentDictionary<JobId, string> Holders { get; } = new();
    }
}
