using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;
using static Bellhop.Storage.Conformance.Checks.EvaluationStore;
using static Bellhop.Storage.Conformance.Checks.NotificationCooldownStoreChecks;
using static Bellhop.Storage.Conformance.Checks.NotificationEvaluationStoreChecks;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The evaluation of rules that watch conditions read again at every evaluation (the failure rate of a job name, a
/// queue's depth, a throttle key's starved jobs), how a lasting condition repeats under the cooldowns, and that one lease
/// holder evaluates every namespace of the store, checked the same way on every store through
/// <see cref="EvaluationStore"/>.
/// </summary>
/// <remarks>
/// The PostgreSQL store counts failure rates from its first evaluation of a failure-rate rule, in whole minutes; the
/// in-memory store counts them exactly over the jobs' histories. So each failure-rate check evaluates once before it makes
/// the attempts it counts, and keeps every attempt it counts minutes away from the window's edge.
/// </remarks>
internal static class NotificationConditionStoreChecks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static NotificationRule Rate(double threshold, TimeSpan window, string name = "failure-rate") =>
        new() { Name = name, Trigger = NotificationTrigger.FailureRate, Channel = "ops", Threshold = threshold, Window = window };

    public static NotificationRule Depth(int threshold, string name = "queue-depth") =>
        new() { Name = name, Trigger = NotificationTrigger.QueueDepth, Channel = "ops", Threshold = threshold };

    public static NotificationRule Starved(TimeSpan tolerance, string name = "throttles") =>
        new() { Name = name, Trigger = NotificationTrigger.ThrottleStarved, Channel = "ops", Tolerance = tolerance };

    /// <summary>Ends attempts of jobs named <paramref name="name"/>: each failure dead-letters a job, each success finishes one.</summary>
    public static async Task EndAttemptsAsync(IJobStore store, string name, int failed, int succeeded)
    {
        for (var n = 0; n < failed; n++)
        {
            await DeadLetterAsync(store, name);
        }

        for (var n = 0; n < succeeded; n++)
        {
            await SucceedAsync(store, await CreateAsync(store, Job(name)));
        }
    }

    /// <summary>
    /// A job name whose failed attempts are more than the threshold of its ended attempts in the window fires the rule,
    /// with the name as subject, each name its own; at the threshold, or below, it does not. An attempt interrupted by a
    /// lease expiry or released at shutdown is neither a failure nor an ended attempt.
    /// </summary>
    public static async Task AFailureRateAboveTheThreshold_FiresPerJobName_ButOneAtItOrBelowDoesNot_AndInterruptionsAreNoFailuresAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var rule = Rate(0.5, TimeSpan.FromMinutes(30));
        (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty("nothing has ended yet");

        await EndAttemptsAsync(s.Store, "above", failed: 2, succeeded: 1);
        await EndAttemptsAsync(s.Store, "at", failed: 1, succeeded: 1);
        await EndAttemptsAsync(s.Store, "below", failed: 1, succeeded: 3);
        await EndAttemptsAsync(s.Store, "succeeding", failed: 0, succeeded: 2);

        // Counted as failures, the interruptions would put "interrupted-at" above the threshold; counted as ended attempts,
        // they would put "interrupted-above" below it.
        await EndAttemptsAsync(s.Store, "interrupted-at", failed: 1, succeeded: 1);
        await EndAttemptsAsync(s.Store, "interrupted-above", failed: 2, succeeded: 1);
        foreach (var name in new[] { "interrupted-at", "interrupted-above" })
        {
            await s.InterruptAsync(s.Store, await CreateAsync(s.Store, Job(name, maxAttempts: 5)));
            await s.InterruptAsync(s.Store, await CreateAsync(s.Store, Job(name, maxAttempts: 5)));
            await ReleaseAsync(s.Store, await CreateAsync(s.Store, Job(name, maxAttempts: 5)));
        }

        var fired = await s.EvaluateAsync(lease, rule);
        fired.Deliveries.Select(d => (d.Subject, Kind(d))).Should().Equal(
            [("above", Pending), ("interrupted-above", Pending)], "2 of 3 is above a half; 1 of 2 is at it; 1 of 4 and 0 of 2 below it");
    }

    /// <summary>Failures that lie outside the window do not count towards the rate.</summary>
    public static async Task FailuresOutsideTheWindow_DoNotCountAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var rule = Rate(0.5, TimeSpan.FromMinutes(10));
        (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty();

        await EndAttemptsAsync(s.Store, "outside", failed: 3, succeeded: 0);
        await s.PassTimeAsync(TimeSpan.FromMinutes(15));
        await EndAttemptsAsync(s.Store, "outside", failed: 0, succeeded: 1);
        await EndAttemptsAsync(s.Store, "inside", failed: 3, succeeded: 1);

        Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal(["inside"], "outside's failures ended 15 minutes ago, outside a window of 10");
    }

    /// <summary>
    /// A queue with more Enqueued jobs than the threshold fires the rule, with the queue as subject, each queue its own; a
    /// paused queue counts as any other; a queue at the threshold, or whose other jobs are processing, does not.
    /// </summary>
    public static async Task AQueueDeeperThanTheThreshold_FiresWithTheQueueAsSubject_EachQueueItsOwn_ButOneAtTheThresholdDoesNotAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        foreach (var (queue, jobs) in new[] { ("deep", 3), ("at", 2), ("deeper", 5), ("paused", 3), ("busy", 3) })
        {
            await s.Store.CreateJobsAsync([.. Enumerable.Range(0, jobs).Select(_ => Job(queue: queue))], "client", Ct);
        }

        (await s.Store.SetQueuePausedAsync("paused", true, Ct)).Should().BeTrue();
        var busy = (await s.Store.QueryJobsAsync(new JobQuery(), new JobIndexPage(100, null), Ct)).First(j => j.Queue == "busy");
        await ClaimAsync(s.Store, busy.Id);

        var fired = await s.EvaluateAsync(lease, Depth(2));
        fired.Deliveries.Select(d => (d.Subject, Kind(d))).Should().Equal(("deep", Pending), ("deeper", Pending), ("paused", Pending));
    }

    /// <summary>
    /// A throttle key at its limit (a concurrency key with as many processing jobs as its Max, a rate-limit key whose
    /// window's starts are used up) whose held-back job has waited Enqueued longer than the tolerance fires the rule, each
    /// key its own; a key whose job waited less, whose job waits in a paused queue, or that is not at its limit (nothing
    /// is processing it) does not; nor does any key while the maintenance pause is on.
    /// </summary>
    public static async Task AThrottleKeyAtItsLimitWithAJobWaitingLongerThanTheTolerance_Fires_ButNotForOtherHoldsAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var rule = Starved(TimeSpan.FromMinutes(1));
        (await s.Store.SetRateLimitAsync("rate-used", new RateLimit(1, TimeSpan.FromHours(1), RateLimitWindow.Sliding), Ct)).Should().BeTrue();
        (await s.Store.SetConcurrencyKeyMaxAsync("two-slots", 2, Ct)).Should().BeTrue();

        foreach (var key in new[] { "full", "in-paused-queue", "two-slots", "two-slots" })
        {
            await ClaimAsync(s.Store, await CreateAsync(s.Store, Job(concurrencyKey: key)));
        }

        await ClaimAsync(s.Store, await CreateAsync(s.Store, Job(rateLimitKey: "rate-used")));
        await CreateAsync(s.Store, Job(concurrencyKey: "full"));
        await CreateAsync(s.Store, Job(concurrencyKey: "free"));
        await CreateAsync(s.Store, Job(queue: "held", concurrencyKey: "in-paused-queue"));
        await CreateAsync(s.Store, Job(concurrencyKey: "two-slots"));
        await CreateAsync(s.Store, Job(rateLimitKey: "rate-used"));
        (await s.Store.SetQueuePausedAsync("held", true, Ct)).Should().BeTrue();
        await s.PassTimeAsync(TimeSpan.FromMinutes(2));
        await ClaimAsync(s.Store, await CreateAsync(s.Store, Job(concurrencyKey: "recent")));
        await CreateAsync(s.Store, Job(concurrencyKey: "recent"));

        (await s.Store.SetMaintenanceAsync(true, Ct)).Should().BeTrue();
        (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty("nothing is starved while the maintenance pause holds everything back");
        (await s.Store.SetMaintenanceAsync(false, Ct)).Should().BeTrue();

        Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal(
            ["full", "rate-used", "two-slots"], "free is processed by none, in-paused-queue's job waits in a paused queue, and recent's waited less than a minute");
    }

    /// <summary>
    /// A lasting condition records nothing while its subject cooldown is open, or once the cap suppressed it in the open
    /// rule cooldown, so the digest lists it once; it fires again once the cooldowns end, and at once after its delivery
    /// failed.
    /// </summary>
    public static async Task ALastingCondition_RecordsNothingWhileItsCooldownsHoldIt_FiresAgainAfterThem_AndAtOnceAfterAFailureAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var rule = Depth(0);
        await CreateAsync(s.Store, Job(queue: "q1"));
        await CreateAsync(s.Store, Job(queue: "q2"));

        var first = await s.EvaluateAsync(lease, rule, cap: 1);
        first.Deliveries.Select(d => (d.Subject, Kind(d))).Should().Equal(("q1", Pending), ("q2", Capped));
        for (var pass = 0; pass < 3; pass++)
        {
            (await s.EvaluateAsync(lease, rule, cap: 1)).Deliveries.Should().BeEmpty(
                "q1's subject cooldown is open, and the cap already suppressed q2 in the open rule cooldown");
        }

        await SendAsync(s.Store, lease, first.Deliveries[0].Id);
        await s.PassTimeAsync(Cooldown);
        ExpectDigest((await DigestsAsync(s.Store, lease)).Should().ContainSingle().Subject, rule.Name, 1, 1, "q2");
        (await s.EvaluateAsync(lease, rule, cap: 1)).Deliveries.Select(d => (d.Subject, Kind(d))).Should().Equal(
            [("q1", Pending), ("q2", Capped)], "the cooldowns ended while the queues stayed deep");

        var other = Depth(0, "other-depth");
        var opened = await s.EvaluateAsync(lease, other);
        opened.Deliveries.Select(d => (d.Subject, Kind(d))).Should().Equal(("q1", Pending), ("q2", Pending));
        await FailAsync(s.Store, lease, opened.Deliveries[0].Id);
        (await s.EvaluateAsync(lease, other)).Deliveries.Select(d => (d.Subject, Kind(d))).Should().Equal(
            [("q1", Pending)], "q1's delivery failed, which closed its subject cooldown; q2's is still open");
    }

    /// <summary>
    /// MaxFirings bounds the subjects one evaluation fires, in ordinal order; the subjects it skips for an open cooldown are
    /// not counted, so the next evaluation fires the rest.
    /// </summary>
    public static async Task MaxFirings_BoundsTheSubjectsFired_InOrder_AndSkippedSubjectsDoNotCountAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        foreach (var queue in new[] { "c", "a", "b" })
        {
            await CreateAsync(s.Store, Job(queue: queue));
        }

        var pages = new List<(string[] Subjects, bool More)>();
        for (var call = 0; call < 3; call++)
        {
            var page = await s.EvaluateAsync(lease, Depth(0), maxFirings: 2);
            pages.Add(([.. Subjects(page)], page.More));
        }

        pages.Select(p => (string.Join(", ", p.Subjects), p.More)).Should().Equal(("a, b", true), ("c", false), ("", false));
    }

    /// <summary>
    /// A lease holder bound to namespace a evaluates every namespace: dead-letters, failed attempts, misses, late starts,
    /// jobs not started, lost nodes, deep queues, starved keys and failure rates of namespace b fire a's rules, and a queue's
    /// depth is summed over both. a's own reads still see nothing of b's.
    /// </summary>
    public static async Task AHolderBoundToOneNamespace_AlertsWhatHappensInAnother_WhileItsOwnReadsStillDoNotSeeItAsync(EvaluationStore s)
    {
        var a = await s.NamespaceAsync("a");
        var b = await s.NamespaceAsync("b");
        var lease = (await a.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        var rules = new[] { DeadLetters(), Failures(1), Late(TimeSpan.FromMinutes(5)), LostNodes() };
        foreach (var rule in rules)
        {
            await s.StartAsync(lease, rule, through: a);
        }

        var rate = Rate(0.5, TimeSpan.FromMinutes(30));
        (await s.EvaluateAsync(lease, rate, through: a)).Deliveries.Should().BeEmpty();

        var now = await s.NowAsync();
        var dead = await DeadLetterAsync(b);
        await RecordMissAsync(b, "b-nightly");
        var tardy = await AddRecurringAsync(b, EvaluationStore.Recurring("b-tardy", now.AddMinutes(1)));
        await AddRecurringAsync(b, EvaluationStore.Recurring("b-stuck", now.AddMinutes(1)));
        await HeartbeatAsync(b, "b-worker");
        await a.CreateJobsAsync([Job(queue: "shared"), Job(queue: "shared")], "client", Ct);
        await CreateAsync(b, Job(queue: "shared"));
        await ClaimAsync(b, await CreateAsync(b, Job(concurrencyKey: "b-key")));
        await CreateAsync(b, Job(concurrencyKey: "b-key"));
        await s.PassTimeAsync(TimeSpan.FromMinutes(8));
        tardy = await ReadRecurringAsync(b, tardy.Name);
        await WriteAsync(b, RecurringJobWrite.Trigger(tardy, tardy.NextRunAt!.Value.AddHours(1), null, [Occurrence("b-tardy", tardy.NextRunAt.Value)], null));

        Subjects(await s.EvaluateAsync(lease, DeadLetters(), through: a)).Should().Equal([dead.Value]);
        Subjects(await s.EvaluateAsync(lease, Failures(1), through: a)).Should().Equal([dead.Value]);
        Subjects(await s.EvaluateAsync(lease, Late(TimeSpan.FromMinutes(5)), through: a)).Should().BeEquivalentTo(["b-nightly", "b-tardy", "b-stuck"]);
        Subjects(await s.EvaluateAsync(lease, LostNodes(), through: a)).Should().Equal(["b-worker"]);
        Subjects(await s.EvaluateAsync(lease, Depth(2), through: a)).Should().Equal(["shared"], "two jobs of a and one of b wait in it");
        Subjects(await s.EvaluateAsync(lease, Starved(TimeSpan.FromMinutes(1)), through: a)).Should().Equal(["b-key"]);
        Subjects(await s.EvaluateAsync(lease, rate, through: a)).Should().Equal([Name], "b's dead-letter is its job name's only ended attempt");

        (await a.GetJobAsync(dead, Ct)).Should().BeNull("a's reads see a's jobs only");
        (await a.GetQueueDepthsAsync(Ct)).GetValueOrDefault("shared").Should().Be(2, "a counts its own jobs in a queue");
        (await a.GetNodesAsync(Ct)).Should().BeEmpty();
        (await a.GetRecurringMissesAsync(0, 10, Ct)).Should().BeEmpty();
        (await a.GetRecurringJobsAsync(Ct)).Should().BeEmpty();
        (await b.GetJobAsync(dead, Ct)).Should().NotBeNull();
    }
}
