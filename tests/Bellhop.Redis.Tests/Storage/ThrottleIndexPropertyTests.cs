using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// Random runs over every path a job takes into and out of Enqueued and Processing, with concurrency keys and rate-limit
/// keys: creates, continuations, batches, claims, the ends of runs, cancellations, deletions, requeues, promotions,
/// lease recovery, and Unroutable marking and return. After every step the throttles page, which reads only the sets the
/// scripts keep, equals what the jobs themselves say; the scope's check at the end holds every set, the rate-limit keys'
/// included, to the job hashes.
/// </summary>
public sealed class ThrottleIndexPropertyTests(RedisServer server) : RedisTest(server)
{
    private const string Queue = "throttled";
    private const string Name = "PlainJob";
    private const string Orphan = "OrphanJob";
    private const string Runner = "runner";
    private const int Steps = 70;

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);
    private static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");
    private static readonly string?[] ConcurrencyKeys = [null, "a", "b"];
    private static readonly string?[] RateKeys = [null, "r1", "r2"];

    [Theory]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "TECH-66")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task RandomRuns_KeepTheThrottlesPage_EqualToWhatTheJobsSay(int seed)
    {
        var random = new Random(seed);
        var store = Scope.CreateStore();
        await store.SetConcurrencyKeyMaxAsync("a", 2, Ct);
        await store.SetConcurrencyKeyMaxAsync("b", 3, Ct);
        await store.RecordHeartbeatAsync(new NodeHeartbeat(Runner, [Name]), Ct);
        var jobs = new List<JobId>();
        var held = new Dictionary<JobId, string>();

        for (var step = 0; step < Steps; step++)
        {
            var operation = random.Next(15);
            var what = await StepAsync(store, random, operation, jobs, held);
            await ShouldMatchTheJobsAsync(store, jobs, $"seed {seed}, step {step}: {what}");
        }
    }

    private async Task<string> StepAsync(RedisJobStore store, Random random, int operation, List<JobId> jobs, Dictionary<JobId, string> held)
    {
        switch (operation)
        {
            case 0 or 1:
                jobs.Add((await store.CreateJobAsync(Keyed(random, random.Next(4) == 0 ? Orphan : Name), "client", Ct)).JobId);
                return "create an enqueued job";
            case 2:
                jobs.Add((await store.CreateJobAsync(Keyed(random, Name, delay: TimeSpan.FromSeconds(30)), "client", Ct)).JobId);
                return "create a scheduled job";
            case 3 when jobs.Count > 0:
                var parent = Pick(random, jobs);
                if (await store.CreateContinuationAsync(Keyed(random, Name, parent), Pick(random, [ContinuationCondition.OnSuccess, ContinuationCondition.OnCompletion]), "client", Ct) is { } continuation)
                {
                    jobs.Add(continuation.JobId);
                }

                return $"create a continuation of {parent}";
            case 4:
                var batch = await store.CreateBatchAsync(
                    new NewBatch("batch", [Keyed(random, Name), Keyed(random, Name)], [new NewBatchContinuation(Keyed(random, Name), ContinuationCondition.OnBatchCompleted)]),
                    "client",
                    Ct);
                jobs.AddRange(batch.Members.Select(m => m.JobId));
                jobs.AddRange(batch.Continuations.Select(c => c.JobId));
                return "create a batch";
            case 5 or 6:
                if (await store.ClaimJobAsync(new JobClaim(Runner, [Queue], [Name], Lease), Ct) is { } claimed)
                {
                    held[claimed.Job.Id] = claimed.LeaseToken;
                }

                return "claim the next job";
            case 7 when jobs.Count > 0:
                var wanted = Pick(random, jobs);
                if ((await store.ClaimJobByIdAsync(wanted, Runner, Lease, Ct)).Claimed is { } byId)
                {
                    held[byId.Job.Id] = byId.LeaseToken;
                }

                return $"claim {wanted} by id";
            case 8 when held.Count > 0:
                var (ended, token) = Pick(random, held.ToList());
                held.Remove(ended);
                switch (random.Next(5))
                {
                    case 0:
                        await store.MarkJobSucceededAsync(ended, token, Runner, null, Ct);
                        return $"succeed {ended}";
                    case 1:
                        await store.MarkJobFailedAsync(ended, token, Runner, Failure, TimeSpan.FromSeconds(20), JobTransitionReason.Failed, null, Ct);
                        return $"fail {ended} with a retry";
                    case 2:
                        await store.MarkJobFailedAsync(ended, token, Runner, Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct);
                        return $"dead-letter {ended}";
                    case 3:
                        await store.ReleaseJobAsync(ended, token, Runner, Ct);
                        return $"release {ended}";
                    default:
                        await store.CancelJobAsync(ended, "operator", Ct);
                        await store.MarkJobCancelledAsync(ended, token, Runner, null, null, Ct);
                        return $"cancel the run of {ended}";
                }

            case 9 when jobs.Count > 0:
                var cancelled = Pick(random, jobs);
                await store.CancelJobAsync(cancelled, "operator", Ct);
                return $"cancel {cancelled}";
            case 10 when jobs.Count > 0:
                var deleted = Pick(random, jobs);
                await store.DeleteJobAsync(deleted, "operator", Ct);
                return $"delete {deleted}";
            case 11 when jobs.Count > 0:
                var requeued = Pick(random, jobs);
                await store.RequeueJobAsync(requeued, "operator", null, Ct);
                return $"requeue {requeued}";
            case 12:
                Scope.PassTime(TimeSpan.FromMinutes(1));
                await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), Runner, Ct);
                return "promote the due jobs a minute later";
            case 13:
                Scope.PassTime(Lease + TimeSpan.FromSeconds(1));
                await store.RecoverExpiredLeasesAsync(100, Runner, Ct);
                held.Clear();
                return "recover every lease after it expired";
            default:
                Scope.PassTime(TimeSpan.FromSeconds(2));
                if (random.Next(2) == 0)
                {
                    await store.RecordHeartbeatAsync(new NodeHeartbeat(Runner, [Name]), Ct);
                    await store.MarkUnroutableJobsAsync(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1), 100, Runner, Ct);
                    return "mark the jobs no node runs Unroutable";
                }

                await store.ReturnUnroutableJobsAsync(new NodeHeartbeat(Runner, [Name, Orphan]), 100, Ct);
                return "return the Unroutable jobs";
        }
    }

    /// <summary>
    /// Every concurrency key with a setting is on the page, with the namespace's Processing jobs of it, the first of them
    /// by id, its Enqueued jobs and when the longest-waiting of them last entered Enqueued, all as the jobs say.
    /// </summary>
    private static async Task ShouldMatchTheJobsAsync(RedisJobStore store, IReadOnlyList<JobId> jobs, string because)
    {
        var infos = new List<(JobInfo Job, DateTimeOffset? EnqueuedAt)>();
        foreach (var id in jobs)
        {
            if (await store.GetJobAsync(id, Ct) is { } job)
            {
                var history = job.State == JobState.Enqueued ? await store.GetJobHistoryAsync(id, Ct) : null;
                infos.Add((job, history?.Last(t => t.To == JobState.Enqueued).At));
            }
        }

        var page = await store.GetThrottleKeysAsync(null, 1000, Ct);
        foreach (var key in new[] { "a", "b" })
        {
            var processing = infos.Where(i => i.Job.State == JobState.Processing && i.Job.ConcurrencyKey == key).Select(i => i.Job.Id.Value).Order(StringComparer.Ordinal).ToList();
            var waiting = infos.Where(i => i.Job.State == JobState.Enqueued && i.Job.ConcurrencyKey == key).ToList();
            var state = page.Should().ContainSingle(k => k.Key == key, because).Subject;
            state.Running.Should().Be(processing.Count, because);
            state.Holders.Select(h => h.Value).Should().Equal(processing.Take(ThrottleKeyState.MaxListedHolders), because);
            state.Waiting.Should().Be(waiting.Count, because);
            state.WaitingSince.Should().Be(waiting.Count == 0 ? null : waiting.Min(w => w.EnqueuedAt), because);
        }

        page.Select(k => k.Key).Should().BeSubsetOf(["a", "b"], "{0}: a rate-limit key without a setting is no throttle key", because);
    }

    private static NewJob Keyed(Random random, string name, JobId? parent = null, TimeSpan? delay = null) =>
        new(name, "{}", Queue, delay: delay, parentId: parent, concurrencyKey: Pick(random, ConcurrencyKeys), rateLimitKey: Pick(random, RateKeys));

    private static T Pick<T>(Random random, IReadOnlyList<T> items) => items[random.Next(items.Count)];
}
