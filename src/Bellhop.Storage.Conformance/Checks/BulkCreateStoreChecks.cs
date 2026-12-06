using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A store's bulk create, <see cref="IJobStore.CreateJobsAsync"/>, checked the same way on every store: each store's
/// tests call these with an empty store of its own and a way to count every job it holds, read outside the store's
/// own operations where it can be.
/// </summary>
internal static class BulkCreateStoreChecks
{
    public const string Node = "client";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A PlainJob whose payload names its place in a call, so a test can tell which job a stored row is.</summary>
    public static NewJob Job(
        int index,
        string queue = "default",
        int priority = 0,
        string? key = null,
        DuplicatePolicy policy = DuplicatePolicy.Ignore,
        string name = "PlainJob") =>
        new(name, Payload(index), queue, priority, uniqueKey: key, duplicatePolicy: policy);

    public static string Payload(int index) => FormattableString.Invariant($"{{\"To\":\"job-{index}\",\"Count\":{index}}}");

    public static async Task EveryJobOfTheCall_IsStoredEnqueued_WithItsSettingsAndCreatedTransition_InTheListsOrderAsync(
        IJobStore store, Func<Task<long>> countJobs)
    {
        var parent = (await store.CreateJobAsync(Job(100), Node, Ct)).JobId;
        const string TraceParent = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        NewJob[] jobs =
        [
            new("PlainJob", Payload(0), "default"),
            new("SendWelcomeEmail", "{\"Email\":\"ada@example.com\"}", "mail", priority: 7, maxAttempts: 3,
                retryDelays: [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)], timeout: TimeSpan.FromSeconds(45),
                concurrencyKey: "tenant-7", rateLimitKey: "smtp", isLongRunning: true),
            new("PlainJob", Payload(2), "default", priority: -2, maxAttempts: 1, retryDelays: [TimeSpan.Zero], uniqueKey: "order-2",
                duplicatePolicy: DuplicatePolicy.Error),
            new("PlainJob", Payload(3), "reports", parentId: parent, traceParent: TraceParent, traceState: "vendor=1",
                retryDelays: [TimeSpan.FromMinutes(2)]),
            new("PlainJob", Payload(4), "default", uniqueKey: "order-4", duplicatePolicy: DuplicatePolicy.ReplaceSchedule,
                rateLimitKey: "reports-api"),
        ];

        var creations = await store.CreateJobsAsync(jobs, Node, Ct);

        creations.Should().HaveCount(jobs.Length);
        creations.Should().OnlyContain(c => c.Outcome == JobCreationOutcome.Created && !c.WasDuplicate);
        creations.Select(c => c.JobId).Should().OnlyHaveUniqueItems().And.NotContain(parent);
        (await countJobs()).Should().Be(jobs.Length + 1);
        var stored = new List<JobInfo>();
        for (var index = 0; index < jobs.Length; index++)
        {
            var job = (await store.GetJobAsync(creations[index].JobId, Ct))!;
            var asked = jobs[index];
            job.Should().BeEquivalentTo(
                new
                {
                    Id = creations[index].JobId,
                    asked.Name,
                    State = JobState.Enqueued,
                    asked.Queue,
                    asked.Priority,
                    asked.Payload,
                    ScheduledAt = (DateTimeOffset?)null,
                    RetryAt = (DateTimeOffset?)null,
                    Attempt = 0,
                    asked.MaxAttempts,
                    asked.RetryDelays,
                    asked.Timeout,
                    asked.UniqueKey,
                    asked.ParentId,
                    asked.TraceParent,
                    asked.TraceState,
                    asked.ConcurrencyKey,
                    asked.RateLimitKey,
                    asked.IsLongRunning,
                },
                $"the result at index {index} is the id of the job at index {index}");
            var history = (await store.GetJobHistoryAsync(job.Id, Ct))!;
            history.Should().ContainSingle().Which.Should().BeEquivalentTo(
                new { From = (JobState?)null, To = JobState.Enqueued, At = job.CreatedAt, Node, Reason = JobTransitionReason.Created });
            stored.Add(job);
        }

        stored.Select(j => j.CreatedAt).Distinct().Should().ContainSingle("the call reads the store's clock once, for all of its jobs");
    }

    public static async Task EqualPriorityJobsOfOneCall_AreClaimedInTheListsOrder_BetweenTheJobsEnqueuedBeforeAndAfterAsync(IJobStore store)
    {
        const string Queue = "bulk-order";
        var before = (await store.CreateJobAsync(Job(10, Queue), Node, Ct)).JobId;
        var creations = await store.CreateJobsAsync(
            [Job(0, Queue), Job(1, Queue, priority: 5), Job(2, Queue), Job(3, Queue, priority: 5), Job(4, Queue)], Node, Ct);
        var after = (await store.CreateJobAsync(Job(11, Queue), Node, Ct)).JobId;
        var ids = creations.Select(c => c.JobId).ToList();

        var claimed = new List<JobId>();
        var claim = new JobClaim("node-a", [Queue], ["PlainJob"], _lease);
        while (await store.ClaimJobAsync(claim, Ct) is { } job)
        {
            claimed.Add(job.Job.Id);
        }

        claimed.Should().Equal(ids[1], ids[3], before, ids[0], ids[2], ids[4], after);
    }

    public static async Task AnEmptyCall_AnswersNoCreations_AndStoresNothingAsync(IJobStore store, Func<Task<long>> countJobs)
    {
        (await store.CreateJobsAsync([], Node, Ct)).Should().BeEmpty();

        (await countJobs()).Should().Be(0);
    }

    public static async Task ACallTheContractForbids_IsRefused_NamingTheJob_AndStoresNothingAsync(IJobStore store, Func<Task<long>> countJobs)
    {
        var tomorrow = (await store.GetUtcNowAsync(Ct)).AddDays(1);
        var refused = new (string Why, NewJob?[] Jobs, string Message)[]
        {
            ("a null job", [Job(0), Job(1), null], "The job at index 2 is null*"),
            ("a delay", [Job(0), new NewJob("PlainJob", Payload(1), "default", delay: TimeSpan.FromMinutes(5))], "The job at index 1 has a time or a delay*"),
            ("a time", [Job(0), new NewJob("PlainJob", Payload(1), "default", scheduledAt: tomorrow)], "The job at index 1 has a time or a delay*"),
            ("a key twice", [Job(0, key: "order-1"), Job(1), Job(2, key: "order-1", policy: DuplicatePolicy.Error)], "The jobs at indexes 0 and 2 have the same unique key*"),
        };

        foreach (var (why, jobs, message) in refused)
        {
            var thrown = await FluentActions.Awaiting(() => store.CreateJobsAsync(jobs!, Node, Ct))
                .Should().ThrowAsync<ArgumentException>(because: why);
            thrown.WithMessage(message).Which.Message.Should().NotContain("order-1", "a key can carry application data");
        }

        await FluentActions.Awaiting(() => store.CreateJobsAsync(null!, Node, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.CreateJobsAsync([Job(0)], " ", Ct)).Should().ThrowAsync<ArgumentException>();
        (await countJobs()).Should().Be(0, "a refused call stores none of its jobs");
        (await store.CreateJobsAsync([Job(0, key: "order-1")], Node, Ct)).Single().Outcome.Should().Be(
            JobCreationOutcome.Created, "the refused calls took no key either");
    }

    public static async Task AHeldKeyUnderError_FailsTheWholeCall_NamingTheFirstSuchJobAndItsHolder_AndChangesNothingAsync(
        IJobStore store, Func<Task<long>> countJobs)
    {
        var heldA = (await store.CreateJobAsync(Job(10, key: "order-a"), Node, Ct)).JobId;
        var heldB = (await store.CreateJobAsync(new NewJob("PlainJob", Payload(11), "default", delay: TimeSpan.FromDays(1), uniqueKey: "order-b"), Node, Ct)).JobId;
        var heldC = (await store.CreateJobAsync(Job(12, key: "order-c"), Node, Ct)).JobId;
        var before = await SnapshotAsync(store, heldA, heldB, heldC);
        NewJob[] jobs =
        [
            Job(0),
            Job(1, key: "order-a", policy: DuplicatePolicy.Ignore),
            Job(2, key: "order-free", policy: DuplicatePolicy.Error),
            Job(3, key: "order-b", policy: DuplicatePolicy.Error, name: "SendWelcomeEmail"),
            Job(4, key: "order-c", policy: DuplicatePolicy.Error),
            Job(5),
        ];

        var thrown = (await FluentActions.Awaiting(() => store.CreateJobsAsync(jobs, Node, Ct))
            .Should().ThrowAsync<DuplicateJobException>()).Which;

        (thrown.JobName, thrown.UniqueKey, thrown.ExistingJobId).Should().Be(("SendWelcomeEmail", "order-b", heldB), "the first job under Error whose key is held");
        (await countJobs()).Should().Be(3, "none of the call's jobs was stored");
        (await SnapshotAsync(store, heldA, heldB, heldC)).Should().BeEquivalentTo(before, "every holder is left as it was");
        (await store.CreateJobAsync(Job(20, key: "order-free"), Node, Ct)).Outcome.Should().Be(JobCreationOutcome.Created, "the refused call took no key");
    }

    public static async Task AHeldKeyUnderIgnoreOrReplaceSchedule_AnswersItsHolder_AndTheRestOfTheCallIsStoredAsync(
        IJobStore store, Func<Task<long>> countJobs)
    {
        var heldA = (await store.CreateJobAsync(Job(10, key: "order-a"), Node, Ct)).JobId;
        var heldB = (await store.CreateJobAsync(new NewJob("PlainJob", Payload(11), "default", delay: TimeSpan.FromDays(1), uniqueKey: "order-b"), Node, Ct)).JobId;
        var finished = (await store.CreateJobAsync(Job(12, key: "order-c"), Node, Ct)).JobId;
        (await store.CancelJobAsync(finished, "operator", Ct))!.Changed.Should().BeTrue();
        var before = await SnapshotAsync(store, heldA, heldB, finished);
        NewJob[] jobs =
        [
            Job(0),
            Job(1, key: "order-a", policy: DuplicatePolicy.Ignore),
            Job(2, key: "order-b", policy: DuplicatePolicy.ReplaceSchedule),
            Job(3, key: "order-c", policy: DuplicatePolicy.Error),
            Job(4, key: "order-new", policy: DuplicatePolicy.Error),
        ];

        var creations = await store.CreateJobsAsync(jobs, Node, Ct);

        creations.Select(c => c.Outcome).Should().Equal(
            JobCreationOutcome.Created, JobCreationOutcome.Duplicate, JobCreationOutcome.Duplicate, JobCreationOutcome.Created, JobCreationOutcome.Created);
        (creations[1].JobId, creations[2].JobId).Should().Be((heldA, heldB), "a duplicate answers the job that holds its key");
        creations[1].WasDuplicate.Should().BeTrue();
        (await SnapshotAsync(store, heldA, heldB, finished)).Should().BeEquivalentTo(
            before, "nothing is scheduled, so even ReplaceSchedule leaves the holder's time as it was");
        (await countJobs()).Should().Be(6, "the three jobs whose keys were free, or no key at all, were stored");
        foreach (var index in new[] { 0, 3, 4 })
        {
            var job = (await store.GetJobAsync(creations[index].JobId, Ct))!;
            (job.State, job.Payload, job.UniqueKey).Should().Be((JobState.Enqueued, Payload(index), jobs[index].UniqueKey));
        }

        (await store.CreateJobAsync(Job(20, key: "order-c"), Node, Ct)).Should().BeEquivalentTo(
            new JobCreation(creations[3].JobId, JobCreationOutcome.Duplicate), "a key only a finished job held is taken by the call's job");
    }

    public static async Task ACallWithACancelledToken_IsCancelled_AndStoresNothingAsync(IJobStore store, Func<Task<long>> countJobs)
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => store.CreateJobsAsync([Job(0), Job(1)], Node, cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        (await countJobs()).Should().Be(0);
    }

    /// <summary>
    /// A call of <paramref name="count"/> jobs is stored whole, and each result is its own job's id, checked on a sample.
    /// Their retry delays differ in number, so a store that packs them per job is checked to unpack each job's own.
    /// </summary>
    public static async Task ALargeCall_IsStoredWhole_AndEachResultIsItsOwnJobsIdAsync(IJobStore store, Func<Task<long>> countJobs, int count)
    {
        var jobs = Enumerable.Range(0, count)
            .Select(i => new NewJob("PlainJob", Payload(i), "default", retryDelays: DelaysOf(i), uniqueKey: i % 7 == 0 ? $"order-{i}" : null))
            .ToList();

        var creations = await store.CreateJobsAsync(jobs, Node, Ct);

        creations.Should().HaveCount(count).And.OnlyContain(c => c.Outcome == JobCreationOutcome.Created);
        creations.Select(c => c.JobId).Should().OnlyHaveUniqueItems();
        (await countJobs()).Should().Be(count);
        foreach (var index in Enumerable.Range(0, count).Where(i => i < 10 || i % 97 == 0 || i >= count - 10))
        {
            var job = (await store.GetJobAsync(creations[index].JobId, Ct))!;
            (job.Payload, job.UniqueKey).Should().Be((Payload(index), jobs[index].UniqueKey), $"result {index} is job {index}'s id");
            job.RetryDelays.Should().Equal(DelaysOf(index), $"job {index} keeps its own retry delays");
        }
    }

    private static TimeSpan[] DelaysOf(int index) => [.. Enumerable.Range(1, 1 + (index % 4)).Select(n => TimeSpan.FromSeconds(((index % 100) * 10) + n))];

    private static async Task<IReadOnlyList<(JobInfo? Job, int? Transitions)>> SnapshotAsync(IJobStore store, params JobId[] ids)
    {
        var snapshot = new List<(JobInfo?, int?)>();
        foreach (var id in ids)
        {
            snapshot.Add((await store.GetJobAsync(id, Ct), (await store.GetJobHistoryAsync(id, Ct))?.Count));
        }

        return snapshot;
    }
}
