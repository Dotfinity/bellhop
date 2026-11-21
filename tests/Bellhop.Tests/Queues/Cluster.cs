using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Queues;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Queues;

/// <summary>
/// Worker nodes and an operator's client node on one in-memory store. Every claim, completion and control call runs
/// under one lock, and each claim is checked against the store as it stood at that claim: no claim while maintenance
/// is on or from a paused queue, never more of a queue processing than its limit, never more of a node's jobs than
/// its concurrency limit, never more jobs with a concurrency key processing than the key's Max, never a start of a
/// rate-limited key once its limit's starts lie in the current window, and never more of a node's LongRunning jobs than
/// its LongRunning limit.
/// </summary>
internal sealed class Cluster : IAsyncDisposable
{
    private readonly object _linearize = new();
    private readonly Dictionary<string, int> _nodeLimits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int?> _longRunningLimits = new(StringComparer.Ordinal);
    private readonly List<JobId> _jobs = [];
    private readonly List<JobId> _claims = [];
    private readonly HashSet<int> _released = [];
    private readonly Dictionary<string, int> _peakHolders = new(StringComparer.Ordinal);

    // The jobs processing as the claims seen so far left them, each forgotten once the store's job has left Processing.
    private readonly Dictionary<JobId, Claimed> _processing = [];

    // The claims of each rate-limited key, at the store's time of the claim, made while the key had a rate limit. A
    // removed limit forgets its starts in the store but not here, so a test must not remove one and set it again.
    private readonly Dictionary<string, List<DateTimeOffset>> _starts = new(StringComparer.Ordinal);

    private Action<BellhopBuilder>? _configure;

    private Cluster()
    {
        StoreClock = new ManualClock(JobNode.Start);
        Memory = new InMemoryJobStore(StoreClock);
        Store = new ObservedStore(Memory)
        {
            Linearize = _linearize,
            OnClaim = Check,
            OnCompleted = (id, marked) =>
            {
                if (marked)
                {
                    _processing.Remove(id);
                }
            },
        };
    }

    public ManualClock StoreClock { get; }

    public InMemoryJobStore Memory { get; }

    /// <summary>The store every node of the cluster reaches, shared so its hooks see every node's calls.</summary>
    public ObservedStore Store { get; }

    public JobNode Operator { get; private set; } = null!;

    public List<(JobNode Node, WaitGate Gate)> Workers { get; } = [];

    /// <summary>Every claim that broke a rule, described.</summary>
    public ConcurrentQueue<string> Violations { get; } = new();

    /// <summary>The jobs claimed, in the order the store claimed them.</summary>
    public IReadOnlyList<JobId> Claims
    {
        get
        {
            lock (_linearize)
            {
                return [.. _claims];
            }
        }
    }

    public IQueueManager Queues => Operator.Host.Services.GetRequiredService<IQueueManager>();

    public IThrottleManager Throttles => Operator.Host.Services.GetRequiredService<IThrottleManager>();

    /// <summary>The most jobs processing with each concurrency key that any claim left, so a test can show a limit was reached.</summary>
    public IReadOnlyDictionary<string, int> PeakHolders
    {
        get
        {
            lock (_linearize)
            {
                return new Dictionary<string, int>(_peakHolders, StringComparer.Ordinal);
            }
        }
    }

    public IReadOnlyList<JobId> Jobs
    {
        get
        {
            lock (_linearize)
            {
                return [.. _jobs];
            }
        }
    }

    /// <param name="limits">Each worker node's concurrency limit, in the order the nodes start.</param>
    /// <param name="queues">The queues every worker serves, in order.</param>
    /// <param name="released">Whether handlers finish at once, rather than when the test releases them.</param>
    /// <param name="configure">More registrations for every node, after the wait jobs and their gate.</param>
    /// <param name="longRunningLimit">Each worker node's LongRunning limit; null for none.</param>
    /// <param name="worker">More worker settings, applied after the queues and the limits.</param>
    public static async Task<Cluster> StartAsync(
        IReadOnlyList<int> limits,
        IReadOnlyList<string> queues,
        bool released = true,
        Action<BellhopBuilder>? configure = null,
        int? longRunningLimit = null,
        Action<BellhopWorkerOptions>? worker = null)
    {
        var cluster = new Cluster { _configure = configure };
        try
        {
            cluster.Operator = await JobNode.StartAsync(cluster.Store, configure: b =>
            {
                b.AddWaitJobs(new WaitGate());
                configure?.Invoke(b);
            });
            foreach (var limit in limits)
            {
                await cluster.AddWorkerAsync(limit, queues, released, longRunningLimit, worker);
            }

            return cluster;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    public async Task<JobNode> AddWorkerAsync(
        int limit, IReadOnlyList<string> queues, bool released = true, int? longRunningLimit = null, Action<BellhopWorkerOptions>? worker = null)
    {
        var gate = new WaitGate();
        if (released)
        {
            gate.ReleaseAll();
        }

        var node = JobNode.Create(
            Store,
            worker: true,
            configure: b =>
            {
                b.AddWaitJobs(gate).AddWorker(o =>
                {
                    o.Queues = [.. queues];
                    o.Concurrency = limit;
                    o.LongRunningLimit = longRunningLimit;
                    worker?.Invoke(o);
                });
                _configure?.Invoke(b);
            });
        lock (_linearize)
        {
            _nodeLimits[node.Id] = limit;
            _longRunningLimits[node.Id] = longRunningLimit;
        }

        Workers.Add((node, gate));
        await node.Host.StartAsync(TestContext.Current.CancellationToken);
        return node;
    }

    public Task<JobId> EnqueueAsync(int number, string queue, int priority = 0) =>
        EnqueueAsync(new WaitJob(number), new EnqueueOptions { Queue = queue, Priority = priority });

    public async Task<JobId> EnqueueAsync<TJob>(TJob job, EnqueueOptions? options = null)
        where TJob : notnull
    {
        var id = (await Operator.Client.EnqueueAsync(job, options, TestContext.Current.CancellationToken)).JobId;
        lock (_linearize)
        {
            _jobs.Add(id);
        }

        return id;
    }

    public JobInfo Job(JobId id) => Memory.Job(id);

    /// <summary>Releases the handler of job number <paramref name="number"/>, on whichever node runs it.</summary>
    public void Release(int number)
    {
        lock (_released)
        {
            _released.Add(number);
        }

        foreach (var (_, gate) in Workers)
        {
            gate.Release(number);
        }
    }

    /// <summary>Releases every handler that has started, so the nodes' freed slots claim again in the background.</summary>
    public void ReleaseStarted()
    {
        foreach (var number in Started)
        {
            Release(number);
        }
    }

    /// <summary>The job numbers whose handlers started, on any node.</summary>
    public IReadOnlyList<int> Started => [.. Workers.SelectMany(w => w.Gate.Started)];

    /// <summary>
    /// The job numbers whose handlers started and that <see cref="Release"/> has not released. Picking from these rather
    /// than <see cref="Started"/> frees a slot every time, which keeps random release orders from idling.
    /// </summary>
    public IReadOnlyList<int> Waiting
    {
        get
        {
            var started = Started;
            lock (_released)
            {
                return [.. started.Where(n => !_released.Contains(n))];
            }
        }
    }

    /// <summary>Moves every worker node's clock on by its PollInterval until the condition holds.</summary>
    public Task RunUntilAsync(Func<bool> condition, string what, Action? meanwhile = null) =>
        Eventually.Async(condition, what, () =>
        {
            foreach (var (node, _) in Workers)
            {
                node.Clock.Advance(node.PollInterval);
            }

            meanwhile?.Invoke();
        });

    /// <summary>
    /// Runs <paramref name="polls"/> poll rounds. In each, every worker node with a free slot has its clock moved on by
    /// its PollInterval until two more of its claim calls have answered, so at least one whole claim began after the
    /// round did and saw the store as it then stood. A node whose slots are all taken does not poll and is not waited for.
    /// </summary>
    /// <exception cref="TimeoutException">A node with a free slot made no such claim within <paramref name="timeout"/>.</exception>
    public async Task PollAsync(int polls = 3, TimeSpan? timeout = null)
    {
        for (var i = 0; i < polls; i++)
        {
            var before = Workers.Select(w => Store.ClaimsAnsweredBy(w.Node.Id)).ToList();
            bool Done(int w) => Store.ClaimsAnsweredBy(Workers[w].Node.Id) >= before[w] + 2 || IsFull(Workers[w].Node.Id);
            await Eventually.Async(
                () => Enumerable.Range(0, Workers.Count).All(Done),
                "every worker node with a free slot made a whole claim after the poll began",
                () =>
                {
                    for (var w = 0; w < Workers.Count; w++)
                    {
                        if (!Done(w))
                        {
                            Workers[w].Node.Clock.Advance(Workers[w].Node.PollInterval);
                        }
                    }
                },
                timeout);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (node, gate) in Workers)
        {
            gate.ReleaseAll();
            await node.DisposeAsync();
        }

        if (Operator is not null)
        {
            await Operator.DisposeAsync();
        }
    }

    // By the claims and completions seen so far; a slot whose job just completed comes back and claims on its own.
    private bool IsFull(string node)
    {
        lock (_linearize)
        {
            ForgetFinished();
            return _processing.Values.Count(p => p.Owner == node) >= _nodeLimits[node];
        }
    }

    // A claim also ends without a success the hook sees: its job fails, is cancelled, released or recovered, and may be
    // claimed again for its next attempt.
    private void ForgetFinished()
    {
        foreach (var (id, claim) in _processing.ToList())
        {
            if (Memory.Job(id) is not { State: JobState.Processing } job || job.Attempt != claim.Attempt)
            {
                _processing.Remove(id);
            }
        }
    }

    // Between the claim before this one and this one, some transition must have taken the job out of Processing.
    private bool LeftProcessingSinceItsLastClaim(JobId id)
    {
        var history = Memory.History(id);
        var claims = Enumerable.Range(0, history.Count).Where(i => history[i].Reason == JobTransitionReason.Claimed).ToList();
        return claims.Count >= 2 &&
            history.Skip(claims[^2] + 1).Take(claims[^1] - claims[^2] - 1).Any(t => t.From == JobState.Processing);
    }

    // Runs under the lock, so the store is as this claim left it.
    private void Check(ClaimedJob? claimed)
    {
        if (claimed is null)
        {
            return;
        }

        var job = claimed.Job;
        _claims.Add(job.Id);
        var controls = Memory.GetProcessingControlsAsync(CancellationToken.None).GetAwaiter().GetResult();
        var queue = controls.Queues.FirstOrDefault(q => q.Name == job.Queue);
        if (controls.MaintenanceOn)
        {
            Violations.Enqueue($"Job {job.Id} was claimed while maintenance was on.");
        }

        if (queue is { IsPaused: true })
        {
            Violations.Enqueue($"Job {job.Id} was claimed from paused queue {job.Queue}.");
        }

        var owner = job.LeaseOwner!;
        if (_processing.ContainsKey(job.Id) && !LeftProcessingSinceItsLastClaim(job.Id))
        {
            Violations.Enqueue($"Job {job.Id} was claimed at attempt {job.Attempt} while an earlier claim still held it.");
        }

        ForgetFinished();
        var throttles = Memory.GetThrottlesAsync(CancellationToken.None).GetAwaiter().GetResult().ToDictionary(t => t.Key, StringComparer.Ordinal);
        var at = Memory.History(job.Id)[^1].At;
        if (job.RateLimitKey is { } rateKey && throttles.GetValueOrDefault(rateKey)?.RateLimit is { } rate)
        {
            var starts = _starts.TryGetValue(rateKey, out var made) ? made : _starts[rateKey] = [];
            var inWindow = starts.Count(start => start >= rate.WindowStart(at) && start <= at);
            if (inWindow >= rate.Limit)
            {
                Violations.Enqueue($"Job {job.Id} started at {at:O} with {inWindow} starts of {rateKey} already in the window, its limit {rate.Limit}.");
            }

            starts.Add(at);
        }

        _processing[job.Id] = new Claimed(job.Queue, owner, job.Attempt, job.ConcurrencyKey, job.IsLongRunning);
        if (job.ConcurrencyKey is { } key)
        {
            var holders = _processing.Values.Count(p => p.Key == key);
            _peakHolders[key] = Math.Max(_peakHolders.GetValueOrDefault(key), holders);
            var max = throttles.GetValueOrDefault(key)?.ConcurrencyKeyMax ?? 1;
            if (holders > max)
            {
                Violations.Enqueue($"Job {job.Id}'s claim put {holders} jobs with key {key} in processing, over its Max of {max}.");
            }
        }

        if (job.IsLongRunning && _longRunningLimits.GetValueOrDefault(owner) is { } longRunningLimit)
        {
            var longRunning = _processing.Values.Count(p => p.Owner == owner && p.LongRunning);
            if (longRunning > longRunningLimit)
            {
                Violations.Enqueue($"Job {job.Id}'s claim gave node {owner} {longRunning} LongRunning jobs, over its limit of {longRunningLimit}.");
            }
        }
        var inQueue = _processing.Values.Count(p => p.Queue == job.Queue);
        if (queue?.ConcurrencyLimit is { } limit && inQueue > limit)
        {
            Violations.Enqueue($"Job {job.Id}'s claim put {inQueue} jobs of {job.Queue} in processing, over its limit of {limit}.");
        }

        var held = _processing.Values.Count(p => p.Owner == owner);
        if (_nodeLimits.TryGetValue(owner, out var nodeLimit) && held > nodeLimit)
        {
            Violations.Enqueue($"Job {job.Id}'s claim gave node {owner} {held} claims, over its limit of {nodeLimit}.");
        }

        if (job.State != JobState.Processing)
        {
            Violations.Enqueue($"Job {job.Id} was claimed as {job.State} at attempt {job.Attempt}.");
        }
    }

    private sealed record Claimed(string Queue, string Owner, int Attempt, string? Key, bool LongRunning);
}
