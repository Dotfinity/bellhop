using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Tests.Throttling;

/// <summary>
/// The in-memory store's claim against a reference model of the throttles, over random enqueues, claims by two nodes,
/// finishes, retries, promotions, lease expiries and recoveries, window ends and limit changes.
/// </summary>
public sealed class ThrottlePropertyTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(2);
    private static readonly string[] _queues = ["q0", "q1"];
    private static readonly string[] _nodes = ["node-a", "node-b"];
    private static readonly string?[] _concurrencyKeys = [null, null, "k1", "k2"];
    private static readonly string?[] _rateLimitKeys = [null, null, "r1"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-112")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-110")]
    [Trait("Req", "INV-111")]
    [Trait("Req", "REQ-123")]
    public void EveryClaim_TakesTheModelsNextAdmittedJob_AndKeepsTheThrottles_ForRandomOperations() =>
        RandomCases.ForAll(8, random => new Run(random).Check(steps: 400));

    private sealed class Run
    {
        private readonly Random _random;
        private readonly ManualClock _clock = new(ConformanceTime.Start);
        private readonly IJobStore _store;
        private readonly Dictionary<JobId, Job> _jobs = [];
        private readonly Dictionary<string, int> _keyMax = new(StringComparer.Ordinal);
        private readonly Dictionary<string, RateLimit> _rateLimits = new(StringComparer.Ordinal);

        // Every start of each key since its rate limit was last set where none was.
        private readonly Dictionary<string, List<DateTimeOffset>> _starts = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int?> _longRunningLimits;
        private readonly TimeSpan _window;
        private readonly RateLimitWindow _kind;
        private long _order;
        private int _claims;
        private int _blockedClaims;

        public Run(Random random)
        {
            _random = random;
            _store = new InMemoryJobStore(_clock);
            _longRunningLimits = _nodes.ToDictionary(n => n, _ => random.Pick<int?>([null, 1, 2]), StringComparer.Ordinal);

            // One window per run, so the model may count every start: only the limit changes, and the store's latest
            // Limit starts then hold every start in the window.
            _window = TimeSpan.FromMilliseconds(random.Next(300, 3_000));
            _kind = random.Pick(Enum.GetValues<RateLimitWindow>());
        }

        public void Check(int steps)
        {
            for (var step = 0; step < steps; step++)
            {
                switch (_random.Next(20))
                {
                    case < 6:
                        Enqueue();
                        break;
                    case < 11:
                        Claim();
                        break;
                    case < 13:
                        Succeed();
                        break;
                    case 13:
                        FailForRetry();
                        break;
                    case 14:
                        Promote();
                        break;
                    case 15:
                        Recover();
                        break;
                    case 16:
                        SetKeyMax();
                        break;
                    case 17:
                        SetRateLimit();
                        break;
                    default:
                        _clock.Now += TimeSpan.FromMilliseconds(_random.Next(0, 3_000));
                        break;
                }

                _clock.Now += TimeSpan.FromMilliseconds(_random.Next(0, 150));
                AssertEveryJobAsModelled(step);
            }

            _claims.Should().BeGreaterThan(50, "the run claimed often");
            _blockedClaims.Should().BeGreaterThan(5, "the throttles held jobs back");
        }

        private void Enqueue()
        {
            var request = new NewJob(
                "PlainJob",
                "{}",
                _random.Pick(_queues),
                _random.Next(-1, 2),
                maxAttempts: 1_000,
                concurrencyKey: _random.Pick(_concurrencyKeys),
                rateLimitKey: _random.Pick(_rateLimitKeys),
                isLongRunning: _random.Next(3) == 0);
            var id = Sync(_store.CreateJobAsync(request, "client", Ct)).JobId;
            _jobs.Add(id, new Job(id, request.Queue, request.Priority, request.ConcurrencyKey, request.RateLimitKey, request.IsLongRunning) { Order = ++_order });
        }

        private void Claim()
        {
            var node = _random.Pick(_nodes);
            string[] queues = _random.Next(4) switch
            {
                0 => ["q0"],
                1 => ["q1"],
                2 => ["q1", "q0"],
                _ => ["q0", "q1"],
            };
            var now = _clock.Now;
            var expected = queues
                .Select(q => _jobs.Values
                    .Where(j => j.State == JobState.Enqueued && j.Queue == q)
                    .OrderByDescending(j => j.Priority).ThenBy(j => j.Order)
                    .FirstOrDefault(j => Admits(j, node, now)))
                .FirstOrDefault(j => j is not null);
            if (_jobs.Values.Any(j => j.State == JobState.Enqueued && queues.Contains(j.Queue) && !Admits(j, node, now)))
            {
                _blockedClaims++;
            }

            var startsBefore = expected?.RateKey is { } key && _rateLimits.ContainsKey(key) ? InWindow(key, now) : 0;
            var claimed = Sync(_store.ClaimJobAsync(new JobClaim(node, queues, ["PlainJob"], _lease, _longRunningLimits[node]), Ct));
            if (expected is null)
            {
                claimed.Should().BeNull("no enqueued job in the claim's queues is admitted");
                return;
            }

            claimed.Should().NotBeNull($"job {expected.Id} is admitted");
            claimed!.Job.Id.Should().Be(expected.Id, "the claim takes the next admitted job by queue order, priority and enqueue order");
            _claims++;
            expected.State = JobState.Processing;
            expected.Attempt++;
            expected.Owner = node;
            expected.Token = claimed.LeaseToken;
            expected.LeaseEnd = now + _lease;
            (claimed.Job.Attempt, claimed.Job.LeaseOwner).Should().Be((expected.Attempt, node));

            // Prop_KeyMaxAtClaim, Prop_RateAtStart and Inv_LongRunning, read from the store after the claim.
            if (expected.Key is { } concurrencyKey)
            {
                StoreJobs().Count(j => j is { State: JobState.Processing } && j.ConcurrencyKey == concurrencyKey)
                    .Should().BeLessThanOrEqualTo(_keyMax.GetValueOrDefault(concurrencyKey, 1));
            }

            if (expected.RateKey is { } rateKey && _rateLimits.TryGetValue(rateKey, out var limit))
            {
                startsBefore.Should().BeLessThan(limit.Limit, "a start needs fewer than N starts in the window before it");
                _starts[rateKey].Add(now);
            }

            if (_longRunningLimits[node] is { } longRunningLimit)
            {
                StoreJobs().Count(j => j is { State: JobState.Processing, IsLongRunning: true } && j.LeaseOwner == node)
                    .Should().BeLessThanOrEqualTo(longRunningLimit);
            }
        }

        private bool Admits(Job job, string node, DateTimeOffset now) =>
            (job.Key is not { } key || _jobs.Values.Count(j => j.State == JobState.Processing && j.Key == key) < _keyMax.GetValueOrDefault(key, 1))
            && (job.RateKey is not { } rateKey || !_rateLimits.TryGetValue(rateKey, out var limit) || InWindow(rateKey, now) < limit.Limit)
            && (!job.LongRunning || _longRunningLimits[node] is not { } longRunning
                || _jobs.Values.Count(j => j.State == JobState.Processing && j.LongRunning && j.Owner == node) < longRunning);

        // Worked out here, not by RateLimit's own window: a fixed window starts at a whole multiple of its length after
        // the epoch, and a sliding one holds the starts less than its length before now.
        private int InWindow(string key, DateTimeOffset now)
        {
            var window = _rateLimits[key].Window;
            return _starts[key].Count(start => _kind == RateLimitWindow.Fixed
                ? (start - DateTimeOffset.UnixEpoch).Ticks / window.Ticks == (now - DateTimeOffset.UnixEpoch).Ticks / window.Ticks
                : start > now - window);
        }

        private void Succeed()
        {
            if (Pick(JobState.Processing) is not { } job)
            {
                return;
            }

            Sync(_store.MarkJobSucceededAsync(job.Id, job.Token!, job.Owner!, null, null, Ct)).Should().NotBeNull();
            job.State = JobState.Succeeded;
            job.Owner = null;
        }

        private void FailForRetry()
        {
            if (Pick(JobState.Processing) is not { } job)
            {
                return;
            }

            var delay = TimeSpan.FromMilliseconds(_random.Next(0, 1_000));
            Sync(_store.MarkJobFailedAsync(
                job.Id, job.Token!, job.Owner!, new JobFailure("E", "it failed", "at Here()"), delay, JobTransitionReason.Failed, null, Ct))
                .Should().NotBeNull();
            job.State = JobState.Failed;
            job.Owner = null;
            job.RetryAt = _clock.Now + delay;
        }

        private void Promote()
        {
            var now = _clock.Now;
            var due = _jobs.Values.Where(j => j.State == JobState.Failed && j.RetryAt <= now).Select(j => j.Id).ToList();
            var promoted = Sync(_store.PromoteDueJobsAsync(1_000, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted;
            promoted.Should().BeEquivalentTo(due);
            foreach (var id in promoted)
            {
                var job = _jobs[id];
                job.State = JobState.Enqueued;
                job.RetryAt = null;
                job.Order = ++_order;
            }
        }

        private void Recover()
        {
            var now = _clock.Now;
            var expired = _jobs.Values.Where(j => j.State == JobState.Processing && j.LeaseEnd < now).Select(j => j.Id).ToList();
            var recovered = Sync(_store.RecoverExpiredLeasesAsync(1_000, "node-b", Ct)).Select(j => j.Id).ToList();
            recovered.Should().BeEquivalentTo(expired);
            foreach (var id in recovered)
            {
                var job = _jobs[id];
                job.State = JobState.Enqueued;
                job.Owner = null;
                job.Order = ++_order;
            }
        }

        private void SetKeyMax()
        {
            var key = _random.Pick(["k1", "k2"]);
            int? max = _random.Next(4) == 0 ? null : _random.Next(1, 4);
            int? current = _keyMax.TryGetValue(key, out var set) ? set : null;

            Sync(_store.SetConcurrencyKeyMaxAsync(key, max, Ct)).Should().Be(current != max);
            if (max is { } value)
            {
                _keyMax[key] = value;
            }
            else
            {
                _keyMax.Remove(key);
            }
        }

        private void SetRateLimit()
        {
            var limit = _random.Next(4) == 0 ? null : new RateLimit(_random.Next(1, 4), _window, _kind);
            var current = _rateLimits.GetValueOrDefault("r1");

            Sync(_store.SetRateLimitAsync("r1", limit, Ct)).Should().Be(current != limit);
            if (limit is null)
            {
                _rateLimits.Remove("r1");
                _starts.Remove("r1");
            }
            else
            {
                _rateLimits["r1"] = limit;
                _starts.TryAdd("r1", []);
            }
        }

        private Job? Pick(JobState state) =>
            _jobs.Values.Where(j => j.State == state).ToList() is { Count: > 0 } candidates ? _random.Pick(candidates) : null;

        private IEnumerable<JobInfo> StoreJobs() => _jobs.Keys.Select(_store.Job);

        private void AssertEveryJobAsModelled(int step)
        {
            foreach (var job in _jobs.Values)
            {
                var stored = _store.Job(job.Id);
                (stored.State, stored.Attempt).Should().Be((job.State, job.Attempt), $"job {job.Id} after step {step}");
                if (job.State == JobState.Enqueued)
                {
                    (stored.RetryAt, stored.LeaseOwner).Should().Be(((DateTimeOffset?)null, (string?)null), "a waiting job is untouched");
                }
            }
        }

        private static T Sync<T>(Task<T> task) => task.GetAwaiter().GetResult();
    }

    private sealed class Job(JobId id, string queue, int priority, string? key, string? rateKey, bool longRunning)
    {
        public JobId Id { get; } = id;

        public string Queue { get; } = queue;

        public int Priority { get; } = priority;

        public string? Key { get; } = key;

        public string? RateKey { get; } = rateKey;

        public bool LongRunning { get; } = longRunning;

        public long Order { get; set; }

        public JobState State { get; set; } = JobState.Enqueued;

        public int Attempt { get; set; }

        public string? Owner { get; set; }

        public string? Token { get; set; }

        public DateTimeOffset? LeaseEnd { get; set; }

        public DateTimeOffset? RetryAt { get; set; }
    }
}
