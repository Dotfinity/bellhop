using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// Random runs of two worker stores and a client store on one namespace, from a server without a marker, over a fixed set
/// of seeds: enqueues with and without a unique key, claims, FLUSHALLs, rollbacks of the marker written directly,
/// detections, first markers and joins through the workers' reads, lease renewals and progress writes, node heartbeats,
/// operator deletes of a running job's record, completions and failures, and the ends of reconciliations. At every step
/// no two active jobs hold one unique key; a run's record comes back only when the store was reset since its claim; and a
/// completion or failure that finds its record missing writes the minimal record exactly when the store was reset since
/// the claim, which the test works out from the flushes and rollbacks it made after the claim. A run whose renewal is
/// refused renews no more, as the core detaches it, but may still end. Every failure names its seed and step.
/// </summary>
public sealed class ResetRecoveryPropertyTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const int _steps = 80;
    private const string _queue = "q";

    private static readonly int[] _seeds = [5, 13, 21, 34, 55, 89];

    private static readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(30);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private readonly List<ResetNode> _nodes = [];

    [Fact]
    [Trait("Req", "REQ-521")]
    [Trait("Req", "REQ-522")]
    [Trait("Req", "REQ-534")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-130")]
    public async Task RandomRuns_NeverHoldTwoActiveJobsWithOneUniqueKey_AndKeepAnOutcomeExactlyWhenTheStoreWasResetSinceTheClaim()
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var seed in _seeds)
        {
            await new Run(this, seed, seen).ExecuteAsync();
        }

        foreach (var move in new[]
        {
            "flush", "rollback", "reset", "initialised", "joined", "cleared", "recreated", "duplicate cancelled", "renewal refused",
            "operator delete", "minimal record", "refused end", "ended", "claimed",
        })
        {
            seen.GetValueOrDefault(move).Should().BePositive($"the runs must exercise '{move}': {Describe(seen)}");
        }
    }

    public void Dispose()
    {
        foreach (var node in _nodes)
        {
            node.Dispose();
        }
    }

    private static string Describe(Dictionary<string, int> seen) => string.Join(", ", seen.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));

    /// <summary>A run the test claimed: the flushes and rollbacks made before its claim, and whether its renewals stopped.</summary>
    private sealed class Claimed(JobId job, string? uniqueKey, string token, ResetNode node, int resetsAtClaim)
    {
        public JobId Job { get; } = job;

        public string? UniqueKey { get; } = uniqueKey;

        public string Token { get; } = token;

        public ResetNode Node { get; } = node;

        public int ResetsAtClaim { get; } = resetsAtClaim;

        public bool Detached { get; set; }
    }

    /// <summary>One seed's run on a namespace of its own, with unique keys of its own.</summary>
    private sealed class Run(ResetRecoveryPropertyTests test, int seed, Dictionary<string, int> seen)
    {
        private readonly Random _random = new(seed);
        private readonly string _namespace = $"r{seed}";
        private readonly string[] _keys = [$"s{seed}-a", $"s{seed}-b"];
        private readonly List<Claimed> _runs = [];
        private List<ResetNode> _workers = [];
        private RedisJobStore _client = null!;
        private int _resets;
        private int _step;
        private string _action = "";

        private RedisTestScope Scope => test.Scope;

        private IDatabase Admin => test.Server.AdminDatabase;

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        public async Task ExecuteAsync()
        {
            _workers = [Node("w1"), Node("w2")];
            _client = Scope.CreateStore(_namespace);
            for (_step = 0; _step < _steps; _step++)
            {
                try
                {
                    await StepAsync();
                    foreach (var key in _keys)
                    {
                        (await ResetRuns.ActiveHoldersAsync(Scope, key)).Should().HaveCountLessThanOrEqualTo(1, $"never two active jobs hold {key}");
                    }
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException($"Seed {seed}, step {_step} ({_action}): {exception.Message}", exception);
                }
            }

            foreach (var worker in _workers)
            {
                Count("reset", worker.Logged("StoreWasReset").Count);
                Count("initialised", worker.Logged("StoreInitialised").Count);
                Count("joined", worker.Logged("StoreReconciliationJoined").Count);
                Count("cleared", worker.Logged("StoreReconciled").Count);
                Count("duplicate cancelled", worker.Logged("DuplicateCancelledAfterReset").Count);
            }
        }

        private ResetNode Node(string name)
        {
            var node = new ResetNode(Scope, name, _leaseDuration, _namespace);
            test._nodes.Add(node);
            return node;
        }

        private async Task StepAsync()
        {
            var roll = _random.Next(100);
            var worker = _workers[_random.Next(_workers.Count)];
            switch (roll)
            {
                case < 14:
                    _action = "enqueue";
                    var key = _random.Next(10) < 7 ? _keys[_random.Next(_keys.Length)] : null;
                    await _client.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: key), "client", Ct);
                    break;
                case < 34:
                    _action = $"claim on {worker.Name}";
                    if (await worker.ClaimAsync(_leaseDuration, _queue) is { } claim)
                    {
                        Count("claimed");
                        _runs.Add(new Claimed(claim.Job.Id, claim.Job.UniqueKey, claim.LeaseToken, worker, _resets));
                    }

                    break;
                case < 46:
                    await HeartbeatAsync(Pick(_runs.Where(r => !r.Detached)));
                    break;
                case < 54:
                    await EndAsync(Pick(_runs));
                    break;
                case < 56:
                    await FlushAsync();
                    break;
                case < 62:
                    // A flush while a run holds a unique key, a duplicate enqueued during the pause, then the run's renewal.
                    var holder = Pick(_runs.Where(r => !r.Detached && r.UniqueKey is not null));
                    await FlushAsync();
                    if (holder is not null)
                    {
                        Count("flush beside a unique key");
                        _action = $"duplicate of {holder.UniqueKey}";
                        await _client.CreateJobAsync(new NewJob("PlainJob", "{}", _queue, uniqueKey: holder.UniqueKey), "client", Ct);
                        await HeartbeatAsync(holder);
                    }

                    break;
                case < 65:
                    await RollBackAsync();
                    break;
                case < 70:
                    _action = $"idle claim on {worker.Name}";
                    await worker.IdleClaimAsync();
                    break;
                case < 73:
                    _action = $"node heartbeat of {worker.Name}";
                    await worker.Store.RecordHeartbeatAsync(new NodeHeartbeat(worker.Name, ["PlainJob"]), Ct);
                    break;
                case < 77:
                    await DeleteAsync();
                    break;
                case < 80:
                    // An operator's delete with no reset before the run ends.
                    if (await DeleteAsync() is { } deleted)
                    {
                        await EndAsync(deleted);
                    }

                    break;
                case < 95:
                    // Ends the reconciliations: every worker re-seeds, the wait passes (sometimes long enough for an advance),
                    // and every worker reads.
                    _action = "settle";
                    foreach (var node in _workers)
                    {
                        node.Reseed();
                    }

                    Scope.PassTime(_random.Next(3) == 0 ? TimeSpan.FromMinutes(6) : _leaseDuration + TimeSpan.FromSeconds(1));
                    foreach (var node in _workers)
                    {
                        await node.IdleClaimAsync();
                    }

                    break;
                default:
                    _action = "pass time";
                    Scope.PassTime(TimeSpan.FromSeconds(5));
                    break;
            }
        }

        /// <summary>A lease renewal or a progress write of a run whose renewals have not stopped.</summary>
        private async Task HeartbeatAsync(Claimed? run)
        {
            if (run is null)
            {
                _action = "heartbeat of none";
                return;
            }

            var renew = _random.Next(2) == 0;
            _action = $"{(renew ? "renewal" : "progress write")} of {run.Job} on {run.Node.Name}";
            var existed = await Admin.KeyExistsAsync(run.Node.Store.Keys.Job(run.Job));
            var accepted = renew
                ? await run.Node.Store.RenewLeaseAsync(run.Job, run.Token, _leaseDuration, Ct) is not null
                : await run.Node.Store.SetJobProgressAsync(run.Job, run.Token, 0.5, null, Ct);
            if (!accepted)
            {
                Count("renewal refused");
                run.Detached = true;
                return;
            }

            if (!existed)
            {
                Count("recreated");
                ResetSince(run).Should().BeTrue("a run's record comes back only when the store was reset since its claim");
                (await run.Node.Store.GetJobAsync(run.Job, Ct))!.State.Should().Be(JobState.Processing);
            }
        }

        /// <summary>A success, a retried failure or a dead-lettering failure of a run, which ends it.</summary>
        private async Task EndAsync(Claimed? run)
        {
            if (run is null)
            {
                _action = "end of none";
                return;
            }

            _runs.Remove(run);
            var end = _random.Next(3);
            _action = $"{(end == 0 ? "success" : end == 1 ? "retried failure" : "dead failure")} of {run.Job} on {run.Node.Name}";
            var store = run.Node.Store;
            var existed = await Admin.KeyExistsAsync(store.Keys.Job(run.Job));
            var ended = end switch
            {
                0 => await store.EndRunAsync(run.Job, run.Token, run.Node.Name, RunOutcome.Succeeded(), Ct),
                1 => await store.EndRunAsync(run.Job, run.Token, run.Node.Name, RunOutcome.Failed(_failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed), Ct),
                _ => await store.EndRunAsync(run.Job, run.Token, run.Node.Name, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct),
            };
            if (existed)
            {
                Count(ended is null ? "refused end with a record" : "ended");
                return;
            }

            var resetSince = ResetSince(run);
            (ended is not null).Should().Be(resetSince, $"an end that finds its record missing keeps its outcome exactly when the store was reset since the claim ({_resets - run.ResetsAtClaim} since)");
            if (ended is null)
            {
                Count("refused end");
                (await Admin.KeyExistsAsync(store.Keys.Job(run.Job))).Should().BeFalse("a refused end writes nothing");
                return;
            }

            Count("minimal record");
            var info = (await store.GetJobAsync(run.Job, Ct))!;
            info.State.Should().Be(end == 0 ? JobState.Succeeded : JobState.DeadLettered);
            // An operator's delete takes the record and leaves its history, which the minimal record then ends.
            var last = (await store.GetJobHistoryAsync(run.Job, Ct))![^1];
            (last.From, last.To, last.Reason).Should().Be((JobState.Processing, info.State, JobTransitionReason.RecreatedAfterReset));
        }

        /// <summary>Writes the marker back older, as a restore from an older copy would; nothing when it is missing or at 0.</summary>
        private async Task RollBackAsync()
        {
            var marker = await Scope.GenerationAsync(_namespace);
            if (marker.Marker is not { } value || value < 1_000_000)
            {
                _action = "rollback of none";
                return;
            }

            _action = "rollback";
            Count("rollback");
            _resets++;
            var older = value - 1_000_000;
            await Scope.WriteGenerationAsync(older, _random.Next(2) == 0 ? older : null, Math.Min(marker.LastReset!.Value, older), _namespace);
        }

        /// <summary>An operator's delete of a running job's record, as an eviction would take it; nothing else is touched.</summary>
        private async Task<Claimed?> DeleteAsync()
        {
            var processing = new List<Claimed>();
            foreach (var run in _runs)
            {
                if ((await Admin.HashGetAsync(run.Node.Store.Keys.Job(run.Job), "state")) == (int)JobState.Processing)
                {
                    processing.Add(run);
                }
            }

            if (processing.Count == 0)
            {
                _action = "operator delete of none";
                return null;
            }

            var deleted = processing[_random.Next(processing.Count)];
            _action = $"operator delete of {deleted.Job}";
            Count("operator delete");
            await Admin.KeyDeleteAsync(deleted.Node.Store.Keys.Job(deleted.Job));

            // The queue's running count, which the after-test checks hold to the Processing jobs.
            await Admin.HashDecrementAsync(deleted.Node.Store.Keys.Running, _queue);
            return deleted;
        }

        private async Task FlushAsync()
        {
            _action = "flush";
            Count("flush");
            _resets++;
            await Scope.FlushAsync();
        }

        private Claimed? Pick(IEnumerable<Claimed> runs)
        {
            var list = runs.ToList();
            return list.Count == 0 ? null : list[_random.Next(list.Count)];
        }

        private bool ResetSince(Claimed run) => _resets > run.ResetsAtClaim;

        private void Count(string move, int by = 1) => seen[move] = seen.GetValueOrDefault(move) + by;
    }
}
