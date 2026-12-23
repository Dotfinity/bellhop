using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>Which job a claim takes: the worker's queues in order, then priority, then the order jobs entered Enqueued.</summary>
public sealed class ClaimOrderTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-111")]
    public async Task WithinAQueue_TheHighestPriorityIsClaimedFirst_ThenTheJobEnqueuedFirst()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        var a = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: 0), "client", Ct)).JobId;
        var b = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: 5), "client", Ct)).JobId;
        var c = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: 5), "client", Ct)).JobId;
        var claim = new JobClaim("node", ["default"], ["PlainJob"], _lease);

        var order = new List<JobId>();
        while (await store.ClaimJobAsync(claim, Ct) is { } claimed)
        {
            order.Add(claimed.Job.Id);
        }

        order.Should().Equal(b, c, a);
    }

    [Fact]
    [Trait("Req", "INV-111")]
    public async Task NegativePriorities_AreClaimedAfterTheDefault()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        var low = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: -3), "client", Ct)).JobId;
        var normal = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var claim = new JobClaim("node", ["default"], ["PlainJob"], _lease);

        (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(normal);
        (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(low);
    }

    [Fact]
    [Trait("Req", "INV-111")]
    public async Task AJobThatReturnsToEnqueued_IsClaimedAfterTheJobsOfItsPriorityAlreadyWaiting()
    {
        var clock = new ManualClock(ConformanceTime.Start);
        var memory = new InMemoryJobStore(clock);
        IJobStore store = memory;

        // Created first, as a retry waiting for its retryAt, and as a scheduled job.
        var retried = memory.InsertForTest(new NewJob("PlainJob", "{}", "default"), JobState.Failed, retryAt: ConformanceTime.Start.AddSeconds(1), attempt: 1);
        var scheduled = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", delay: TimeSpan.FromSeconds(1)), "client", Ct)).JobId;
        var b = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var c = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        clock.Now = ConformanceTime.Start.AddSeconds(1);
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node", Ct)).Promoted.Should().HaveCount(2);
        var d = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        var claim = new JobClaim("node", ["default"], ["PlainJob"], _lease);
        var order = new List<JobId>();
        while (await store.ClaimJobAsync(claim, Ct) is { } claimed)
        {
            order.Add(claimed.Job.Id);
        }

        order.Should().Equal([b, c, retried, scheduled, d], "a job is ordered by when it last entered Enqueued, not when it was created");
        store.Job(retried).Attempt.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "INV-110")]
    public async Task AWorker_ClaimsFromItsFirstQueueUntilItHasNoClaimableJob_AndOnlyThenFromTheNext()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        var d1 = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: 9), "client", Ct)).JobId;
        var c1 = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "critical"), "client", Ct)).JobId;
        var d2 = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var c2 = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "critical", priority: -1), "client", Ct)).JobId;
        var claim = new JobClaim("node", ["critical", "default"], ["PlainJob"], _lease);

        var order = new List<JobId>();
        while (await store.ClaimJobAsync(claim, Ct) is { } claimed)
        {
            order.Add(claimed.Job.Id);
        }

        order.Should().Equal([c1, c2, d1, d2], "a job's priority orders it only within its own queue");
    }

    [Fact]
    [Trait("Req", "INV-110")]
    [Trait("Req", "INV-113")]
    [Trait("Req", "INV-107")]
    public async Task AFirstQueueThatIsPausedOrAtItsLimit_HasNoClaimableJob_SoTheNextQueueIsClaimed()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        var critical = new List<JobId>();
        for (var i = 0; i < 3; i++)
        {
            critical.Add((await store.CreateJobAsync(new NewJob("PlainJob", "{}", "critical"), "client", Ct)).JobId);
        }

        var d1 = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var d2 = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var claim = new JobClaim("node", ["critical", "default"], ["PlainJob"], _lease);

        (await store.SetQueuePausedAsync("critical", true, Ct)).Should().BeTrue();
        (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(d1, "critical is paused");

        (await store.SetQueuePausedAsync("critical", false, Ct)).Should().BeTrue();
        (await store.SetQueueConcurrencyLimitAsync("critical", 1, Ct)).Should().BeTrue();
        var first = await store.ClaimJobAsync(claim, Ct);
        first!.Job.Id.Should().Be(critical[0]);
        (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(d2, "critical has its limit of 1 processing");
        (await store.ClaimJobAsync(claim, Ct)).Should().BeNull("critical is still at its limit and default is empty");

        (await store.EndRunAsync(critical[0], first.LeaseToken, "node", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(critical[1], "one of critical's jobs ended");
        store.Job(critical[2]).State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "INV-110")]
    [Trait("Req", "INV-111")]
    public async Task JobsThisNodeCannotRun_HoldBackNeitherTheJobsBehindThemNorTheNextQueue()
    {
        IJobStore store = new InMemoryJobStore(new ManualClock(ConformanceTime.Start));
        var foreignCritical = (await store.CreateJobAsync(new NewJob("other", "{}", "critical", priority: 5), "client", Ct)).JobId;
        var foreignDefault = (await store.CreateJobAsync(new NewJob("other", "{}", "default", priority: 5), "client", Ct)).JobId;
        var low = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: -5), "client", Ct)).JobId;
        var claim = new JobClaim("node", ["critical", "default"], ["PlainJob"], _lease);

        (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(low);
        (store.Job(foreignCritical).State, store.Job(foreignDefault).State).Should().Be((JobState.Enqueued, JobState.Enqueued));
    }

    [Fact]
    [Trait("Req", "INV-110")]
    [Trait("Req", "INV-111")]
    [Trait("Req", "INV-113")]
    [Trait("Req", "INV-114")]
    [Trait("Req", "INV-107")]
    [Trait("Req", "REQ-123")]
    public void ClaimOrder_FollowsQueueListPriorityAndEnqueueOrder_AndSkipsPausedFullQueuesAndMaintenance_ForRandomOperations()
    {
        string[] queues = ["q0", "q1", "q2"];
        RandomCases.ForAll(60, random =>
        {
            var clock = new ManualClock(ConformanceTime.Start);
            IJobStore store = new InMemoryJobStore(clock);
            var waiting = new List<(JobId Id, string Name, string Queue, int Priority, long Order)>();
            var processing = new List<(JobId Id, string Queue, string Token, int Attempt)>();
            var paused = new HashSet<string>();
            var limits = new Dictionary<string, int>();
            var maintenance = false;
            long order = 0;

            for (var step = 0; step < 300; step++)
            {
                switch (random.Next(10))
                {
                    case 0 or 1 or 2:
                    {
                        var job = new NewJob(random.Chance() ? "PlainJob" : "other", "{}", random.Pick(queues), priority: random.Next(-2, 3));
                        var id = Sync(store.CreateJobAsync(job, "client", Ct)).JobId;
                        waiting.Add((id, job.Name, job.Queue, job.Priority, ++order));
                        break;
                    }

                    case 3 or 4 or 5:
                    {
                        var list = queues.OrderBy(_ => random.Next()).Take(random.Next(1, 4)).ToArray();
                        string[] names = random.Chance() ? ["PlainJob"] : ["PlainJob", "other"];
                        var expected = maintenance
                            ? null
                            : list
                                .Where(q => !paused.Contains(q) && (!limits.TryGetValue(q, out var limit) || processing.Count(p => p.Queue == q) < limit))
                                .Select(q => waiting
                                    .Where(w => w.Queue == q && names.Contains(w.Name))
                                    .OrderByDescending(w => w.Priority).ThenBy(w => w.Order)
                                    .Select(w => (JobId?)w.Id)
                                    .FirstOrDefault())
                                .FirstOrDefault(id => id is not null);

                        var now = clock.Now;
                        var claimed = Sync(store.ClaimJobAsync(new JobClaim("node", list, names, _lease), Ct));
                        if (expected is null)
                        {
                            claimed.Should().BeNull();
                            break;
                        }

                        claimed.Should().NotBeNull();
                        claimed!.Job.Id.Should().Be(expected);
                        var before = waiting.Single(w => w.Id == expected);
                        waiting.Remove(before);
                        (claimed.Job.State, claimed.Job.LeaseOwner, claimed.Job.LeaseExpiresAt, claimed.Job.Attempt)
                            .Should().Be((JobState.Processing, "node", now + _lease, 1), "the claim takes the job for the node with a new lease");
                        processing.Add((expected, before.Queue, claimed.LeaseToken, 1));
                        if (limits.TryGetValue(before.Queue, out var queueLimit))
                        {
                            processing.Count(p => p.Queue == before.Queue).Should().BeLessThanOrEqualTo(queueLimit);
                        }

                        break;
                    }

                    case 6 when processing.Count > 0:
                    {
                        var ended = random.Pick(processing);
                        processing.Remove(ended);
                        Sync(store.EndRunAsync(ended.Id, ended.Token, "node", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
                        break;
                    }

                    case 7:
                    {
                        var queue = random.Pick(queues);
                        var pause = random.Chance();
                        Sync(store.SetQueuePausedAsync(queue, pause, Ct)).Should().Be(pause ? paused.Add(queue) : paused.Remove(queue));
                        break;
                    }

                    case 8:
                    {
                        var queue = random.Pick(queues);
                        int? limit = random.Chance() ? null : random.Next(1, 3);
                        var changed = limits.GetValueOrDefault(queue) != (limit ?? 0);
                        Sync(store.SetQueueConcurrencyLimitAsync(queue, limit, Ct)).Should().Be(changed);
                        if (limit is { } value)
                        {
                            limits[queue] = value;
                        }
                        else
                        {
                            limits.Remove(queue);
                        }

                        break;
                    }

                    case 9:
                    {
                        var on = random.Next(4) == 0;
                        Sync(store.SetMaintenanceAsync(on, Ct)).Should().Be(on != maintenance);
                        maintenance = on;
                        break;
                    }
                }

                clock.Now += TimeSpan.FromMilliseconds(random.Next(0, 500));
            }

            var controls = Sync(store.GetProcessingControlsAsync(Ct));
            controls.MaintenanceOn.Should().Be(maintenance);
            controls.Queues.Select(q => (q.Name, q.IsPaused, q.ConcurrencyLimit)).Should().Equal(
                queues.Where(q => paused.Contains(q) || limits.ContainsKey(q))
                    .Select(q => (q, paused.Contains(q), limits.TryGetValue(q, out var l) ? (int?)l : null)));
            foreach (var job in waiting)
            {
                (store.Job(job.Id).State, store.Job(job.Id).Attempt).Should().Be((JobState.Enqueued, 0), "a pause changes no job");
            }
        });
    }

    private static T Sync<T>(Task<T> task) => task.GetAwaiter().GetResult();
}
