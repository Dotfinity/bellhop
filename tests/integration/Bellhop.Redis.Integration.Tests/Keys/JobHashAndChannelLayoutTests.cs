using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Redis.Tests.Keys;

/// <summary>
/// The job-hash and channel tables of docs/redis-key-layout.md against what the store writes: jobs taken through every
/// state, with every option a job hash records, hold only fields the job-hash table documents at each step, and every
/// PUBLISH the store's calls sent goes to a channel the channel tables document. With the document compared to the last
/// release's (<see cref="KeyLayoutCompatibilityTests"/>), a field or channel the store uses is one the release keeps.
/// </summary>
public sealed class JobHashAndChannelLayoutTests(RedisServer server) : RedisTest(server)
{
    private const string _node = "node-a";
    private const string _queue = "mail";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-56")]
    public async Task EveryJobHash_InEveryState_HoldsOnlyDocumentedFields()
    {
        var store = Scope.CreateStore();
        var seen = new Dictionary<string, HashSet<JobState>>(StringComparer.Ordinal);
        var states = new HashSet<JobState>();

        await DriveEveryStateAsync(store, async ids =>
        {
            foreach (var id in ids)
            {
                var job = await store.GetJobAsync(id, Ct);
                if (job is null)
                {
                    continue;
                }

                states.Add(job.State);
                foreach (var field in await Server.AdminDatabase.HashKeysAsync(store.Keys.Job(id)))
                {
                    seen.TryAdd(field!, []);
                    seen[field!].Add(job.State);
                }
            }
        });

        states.Should().BeEquivalentTo(Enum.GetValues<JobState>(), "the jobs went through every state");
        seen.Keys.Should().Contain(["seq", "state", "lease-token", "cancel", "progress", "batch", "condition", "retry", "p:region"], "the jobs recorded every kind of field");
        var documented = KeyLayout.Document.JobHashFields.Select(f => new KeyPattern(f, "hash", "").ToRegex("")).ToList();
        string.Join(", ", seen.Where(f => !documented.Any(d => d.IsMatch(f.Key))).Select(f => $"{f.Key} (in {string.Join(" ", f.Value.Order())})"))
            .Should().BeEmpty("every field the store writes in a job hash is in the job-hash table of docs/redis-key-layout.md");
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-56")]
    public async Task EveryPublishOfTheStore_IsOnADocumentedChannel()
    {
        if (!Server.Records)
        {
            Assert.Skip(RedisServer.NotRecorded);
        }

        var store = Scope.CreateStore();
        await DriveEveryStateAsync(store, _ => Task.CompletedTask);
        await store.SetQueuePausedAsync(_queue, paused: true, Ct);
        await store.SetQueuePausedAsync(_queue, paused: false, Ct);
        await store.SetMaintenanceAsync(maintenanceOn: true, Ct);
        await store.SetMaintenanceAsync(maintenanceOn: false, Ct);

        var channels = (await Scope.RecordedAsync()).Where(l => l.Command == "PUBLISH").Select(l => l.Arguments[1]).Distinct(StringComparer.Ordinal).ToList();

        channels.Should().Contain(
            [$"{Scope.Prefix}{{_shared}}{{default}}:wake", $"{Scope.Prefix}{{_shared}}{{default}}:queue:{_queue}:wake", $"{Scope.Prefix}{{_shared}}:controls"],
            "the calls enqueued jobs and admitted claims");
        var documented = KeyLayout.Document.Channels.Select(c => new KeyPattern(c, "string", "").ToRegex(Scope.Prefix)).ToList();
        string.Join(", ", channels.Where(c => !documented.Any(d => d.IsMatch(c))))
            .Should().BeEmpty("every channel the store publishes on is in a channel table of docs/redis-key-layout.md");
    }

    /// <summary>
    /// Jobs in every state with every option a job records, calling <paramref name="observe"/> with every job so far after
    /// each step, since some fields last only while the job is in a state.
    /// </summary>
    private async Task DriveEveryStateAsync(RedisJobStore store, Func<IReadOnlyList<JobId>, Task> observe)
    {
        (await store.MigrateAsync(Ct)).Should().ContainSingle();
        var ids = new List<JobId>();

        async Task<JobId> StepAsync(Task<JobId> step)
        {
            var id = await step;
            if (!ids.Contains(id))
            {
                ids.Add(id);
            }

            await observe(ids);
            return id;
        }

        async Task<JobId> CreateAsync(NewJob job) => (await store.CreateJobAsync(job, "client", Ct)).JobId;

        async Task<ClaimedJob> ClaimAsync(JobId id)
        {
            var claimed = (await store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed;
            claimed.Should().NotBeNull("job {0} is enqueued", id);
            await observe(ids);
            return claimed!;
        }

        // Unroutable first: with no node alive, every job enqueued long enough would be marked.
        await StepAsync(CreateAsync(new NewJob("Unhandled", "{}", "parked")));
        Scope.PassTime(TimeSpan.FromSeconds(2));
        (await store.MarkUnroutableJobsAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 10, _node, Ct)).Should().ContainSingle();
        await observe(ids);

        (await store.SetConcurrencyKeyMaxAsync("tenant", 10, Ct)).Should().BeTrue();
        (await store.SetRateLimitAsync("api", new RateLimit(100, TimeSpan.FromMinutes(1), RateLimitWindow.Fixed), Ct)).Should().BeTrue();

        var full = await StepAsync(CreateAsync(Full("full")));
        var run = await ClaimAsync(full);
        (await store.SetJobProgressAsync(full, run.LeaseToken, 0.5, "half", Ct)).Should().BeTrue();
        (await store.AddJobTagAsync(full, run.LeaseToken, "added", Ct)).Should().BeTrue();
        (await store.RecordDetachmentAsync(full, run.LeaseToken, AttemptDetachment.Abandoned, Ct)).Should().BeTrue();
        await observe(ids);
        (await store.EndRunAsync(full, run.LeaseToken, _node, RunOutcome.Failed(_failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct)).Should().NotBeNull();
        await observe(ids);

        await StepAsync(CreateAsync(new NewJob("PlainJob", "{}", _queue, delay: TimeSpan.FromDays(1))));

        var succeeded = await StepAsync(CreateAsync(Full("succeeded")));
        var succeededRun = await ClaimAsync(succeeded);
        (await store.EndRunAsync(succeeded, succeededRun.LeaseToken, _node, RunOutcome.Succeeded(result: StoredResult.Of("{\"n\":1}")), Ct)).Should().NotBeNull();
        await observe(ids);

        var dead = await StepAsync(CreateAsync(Full("dead")));
        var deadRun = await ClaimAsync(dead);
        (await store.EndRunAsync(dead, deadRun.LeaseToken, _node, RunOutcome.Failed(_failure, null, JobTransitionReason.PermanentFailure), Ct)).Should().NotBeNull();
        await observe(ids);
        (await store.RequeueJobAsync(dead, "operator", JobState.DeadLettered, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        await observe(ids);
        var requeuedRun = await ClaimAsync(dead);
        (await store.EndRunAsync(dead, requeuedRun.LeaseToken, _node, RunOutcome.Failed(_failure, null, JobTransitionReason.PermanentFailure), Ct)).Should().NotBeNull();
        await observe(ids);

        var cancelled = await StepAsync(CreateAsync(new NewJob("PlainJob", "{}", _queue)));
        (await store.CancelJobAsync(cancelled, "operator", Ct))!.Changed.Should().BeTrue();
        await observe(ids);

        var processing = await StepAsync(CreateAsync(new NewJob("PlainJob", "{}", _queue)));
        await ClaimAsync(processing);
        (await store.CancelJobAsync(processing, "operator", Ct)).Should().NotBeNull("a running job's cancellation is requested");
        await observe(ids);

        var parent = await StepAsync(CreateAsync(new NewJob("PlainJob", "{}", _queue)));
        await StepAsync(Task.Run(async () =>
            (await store.CreateContinuationAsync(new NewJob("PlainJob", "{}", _queue, parentId: parent), ContinuationCondition.OnSuccess, "client", Ct))!.JobId));

        var batch = await store.CreateBatchAsync(
            new NewBatch(
                "nightly",
                [new NewJob("PlainJob", "{}", _queue)],
                [new NewBatchContinuation(new NewJob("PlainJob", "{}", _queue), ContinuationCondition.OnBatchSucceeded)]),
            "client",
            Ct);
        ids.AddRange(batch.Members.Concat(batch.Continuations).Select(c => c.JobId));
        await observe(ids);
    }

    private static NewJob Full(string unique) => new(
        "PlainJob",
        "{}",
        _queue,
        priority: 5,
        traceParent: "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        traceState: "k=v",
        maxAttempts: 3,
        retryDelays: [TimeSpan.FromSeconds(5)],
        timeout: TimeSpan.FromMinutes(1),
        uniqueKey: unique,
        concurrencyKey: "tenant",
        rateLimitKey: "api",
        isLongRunning: true,
        tags: ["red"],
        correlationId: "c-1",
        parameters: new Dictionary<string, string> { ["region"] = "\"eu\"" });
}
