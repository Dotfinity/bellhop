using Bellhop.Hosting;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Bellhop.Storage.Conformance.Checks.EvaluationStore;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// How the lease holder's notification checks evaluate the rules through the store, and how a worker records its clean
/// stop, in hosts the tests build on one in-memory store whose clock only the test moves; each node's own clock paces its
/// checks and heartbeats. A rule version's first evaluation is logged, a rule whose evaluation fails is logged and the
/// others still run, a full page is followed by another evaluation up to the bound of one check, and a lease lost in the
/// middle ends the check. Also what an alerts-only node finds from the recurring jobs' writes and the workers' heartbeats.
/// </summary>
public sealed class NotificationEvaluationDutyTests
{
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(20);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-411")]
    public async Task ARuleVersionsFirstEvaluation_IsLoggedAsItsStart_OnceForEachRuleThatWatchesEvents()
    {
        var (store, _) = NewStore();
        await using var node = await StartAsync(store, b => b.AddAlerts(a =>
        {
            a.AddRule(NotificationEvaluationStoreChecks.DeadLetters());
            a.AddRule(NotificationEvaluationStoreChecks.LostNodes());
            a.AddRule(NotificationConditionStoreChecks.Depth(1000));
        }));

        await RunChecksAsync(node, 3);

        var started = node.Logged("NotificationRuleStarted");
        started.Select(e => (e.Level, e.EventId.Id, e.Value("Rule"), e.Value("Trigger"))).Should().BeEquivalentTo(
        [
            (LogLevel.Information, 1078, (object?)"dead-letters", (object?)NotificationTrigger.DeadLettered),
            (LogLevel.Information, 1078, "lost-nodes", NotificationTrigger.NodeLost),
        ], "the queue-depth rule watches a condition, which has no start, and each version starts once");
        node.Logged("NotificationRulesEvaluated").Should().HaveCount(4);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-405")]
    [Trait("Req", "REQ-414")]
    public async Task ARuleWhoseEvaluationFails_IsLogged_AndTheNextRuleIsStillEvaluated_AndTheDigestsStillRun()
    {
        var (store, _) = NewStore();
        await CreateAsync(store, Job(queue: "deep"));
        var broken = new InvalidOperationException("the evaluation failed");
        var node = JobNode.Create(store, client: false, recordTimers: true, configure: b => b.AddAlerts(a =>
        {
            a.AddRule(NotificationEvaluationStoreChecks.DeadLetters("a-broken"));
            a.AddRule(NotificationConditionStoreChecks.Depth(0, "b-depth"));
        }));
        node.Store.BeforeEvaluation = (_, evaluation) => evaluation.Rule.Name == "a-broken" ? Task.FromException(broken) : Task.CompletedTask;
        await using var started = await StartAsync(node);

        var failed = node.Logged("NotificationRuleEvaluationFailed").Should().ContainSingle().Subject;
        (failed.Level, failed.EventId.Id, failed.Value("Rule"), failed.Value("FailedChecks"), failed.Exception)
            .Should().Be((LogLevel.Warning, 1079, (object?)"a-broken", (object?)1, (Exception?)broken));
        node.Store.Evaluations.Select(e => (e.Evaluation.Rule.Name, e.Result?.Deliveries.Count)).Should().Equal([("b-depth", (int?)1)], "b-depth is evaluated after a-broken failed");
        node.Store.DigestPasses.Should().Be(1, "the digests run after the rules, whichever failed");
        node.Logged("NotificationRulesEvaluated").Should().ContainSingle();
        node.Logged("NotificationCheckFailed").Should().BeEmpty("one rule's failure does not fail the check");

        await RunChecksAsync(node, 1);
        node.Logged("NotificationRuleEvaluationFailed").Should().ContainSingle("within a minute of the warning, a failure in a row is logged at Debug");
        var still = node.Logged("NotificationRuleEvaluationStillFailing").Should().ContainSingle("the rule is evaluated again at the next check").Subject;
        (still.Level, still.EventId.Id, still.Value("Rule"), still.Value("FailedChecks")).Should().Be((LogLevel.Debug, 1081, (object?)"a-broken", (object?)2));
        node.Store.DigestPasses.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    public async Task AFullPage_IsFollowedByAnotherEvaluation_UpToTenOfAHundredFiringsInOneCheck_AndTheNextCheckTakesTheRest()
    {
        var (store, _) = NewStore();
        await using var node = await StartAsync(store, b => b.AddAlerts(a => a.AddRule(NotificationEvaluationStoreChecks.DeadLetters())));
        for (var n = 0; n < 1050; n++)
        {
            await DeadLetterAsync(store);
        }

        var pages = new List<IReadOnlyList<int>>();
        for (var check = 0; check < 3; check++)
        {
            var before = node.Store.Evaluations.Count;
            await RunChecksAsync(node, 1);
            pages.Add([.. node.Store.Evaluations.Skip(before).Select(e => e.Result!.Deliveries.Count)]);
        }

        pages[0].Should().Equal(Enumerable.Repeat(NotificationDuty.MaxFiringsPerEvaluation, NotificationDuty.MaxEvaluationsPerRule), "each full page is followed by another, ten in one check");
        pages[1].Should().Equal([50], "the next check takes the rest");
        pages[2].Should().Equal([0]);
        node.Store.Evaluations.Should().OnlyContain(e => e.Evaluation.MaxFirings == NotificationDuty.MaxFiringsPerEvaluation);
        (await store.GetNotificationDeliveriesAsync(0, 10_000, Ct)).Should().HaveCount(1050);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-438")]
    public async Task AnEvaluationThatFindsTheLeaseGone_EndsTheCheck_SoNoLaterRuleIsEvaluated_NorDigestCreated()
    {
        var (store, _) = NewStore();
        var node = JobNode.Create(store, client: false, recordTimers: true, configure: b => b.AddAlerts(a =>
        {
            a.AddRule(NotificationEvaluationStoreChecks.DeadLetters("a-first"));
            a.AddRule(NotificationEvaluationStoreChecks.DeadLetters("b-second"));
        }));
        await using var started = await StartAsync(node);
        node.Store.Evaluations.Select(e => e.Evaluation.Rule.Name).Should().Equal("a-first", "b-second");
        var lost = false;
        node.Store.BeforeEvaluation = async (token, _) =>
        {
            if (!lost)
            {
                lost = true;
                (await store.ReleaseNotificationLeaseAsync(token, Ct)).Should().BeTrue("the lease is given up as if it had ended");
            }
        };

        await RunChecksAsync(node, 1);

        // The first check reached both rules, so this one starts with the rule after its first.
        node.Store.Evaluations.Skip(2).Select(e => (e.Evaluation.Rule.Name, e.Result)).Should().Equal([("b-second", (NotificationEvaluationResult?)null)]);
        node.Store.DigestPasses.Should().Be(1, "only the first check reached the digests");
        node.Logged("NotificationRulesEvaluated").Should().ContainSingle("the check that lost the lease ended at its first rule");

        await RunChecksAsync(node, 1);
        node.Logged("NotificationLeaseLost").Should().ContainSingle("the next check finds the lease gone at its renewal, and takes it again");
        node.Store.Evaluations.Skip(3).Select(e => e.Evaluation.Rule.Name).Should().Equal(
            ["b-second", "a-first"], "the check that lost the lease reached no rule, so the next starts where it did");
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-438")]
    public async Task ACheckStartsNoEvaluationOnceAThirdOfTheLeaseHasPassedSinceItsRenewal_StillRunsTheDigests_AndTheNextStartsWithTheFirstRuleNotReached()
    {
        var (store, _) = NewStore();
        var node = JobNode.Create(store, client: false, recordTimers: true, configure: b => b.AddAlerts(a =>
        {
            foreach (var name in (string[])["r1", "r2", "r3", "r4"])
            {
                a.AddRule(NotificationEvaluationStoreChecks.DeadLetters(name));
            }
        }));
        await using var started = await StartAsync(node);
        Evaluated(node, 0).Should().Equal(["r1", "r2", "r3", "r4"]);

        // A slow store: each evaluation takes 7 seconds of the node's clock, so the third ends past the 20-second budget.
        node.Store.BeforeEvaluation = async (_, _) => await Task.Run(() => node.Clock.Advance(TimeSpan.FromSeconds(7)));
        await RunChecksAsync(node, 1);
        Evaluated(node, 4).Should().Equal(["r2", "r3", "r4"], "the first check reached every rule, so this one starts one further, and stops at the budget");
        node.Store.DigestPasses.Should().Be(2, "the digests still run after the budget stopped the rules");
        node.Logged("NotificationRulesEvaluated")[^1].Value("RuleCount").Should().Be(3);

        await RunChecksAsync(node, 1);
        Evaluated(node, 7).Should().Equal(["r1", "r2", "r3"], "the next check starts with the first rule the last one did not reach");
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "INV-412")]
    public async Task ARuleWithMoreToFire_IsEvaluatedAgainOnlyWhileTheChecksBudgetLasts()
    {
        var (store, _) = NewStore();
        var node = JobNode.Create(store, client: false, recordTimers: true, configure: b => b.AddAlerts(a => a.AddRule(NotificationEvaluationStoreChecks.DeadLetters())));
        await using var started = await StartAsync(node);
        for (var n = 0; n < 500; n++)
        {
            await DeadLetterAsync(store);
        }

        node.Store.BeforeEvaluation = async (_, _) => await Task.Run(() => node.Clock.Advance(TimeSpan.FromSeconds(7)));
        await RunChecksAsync(node, 1);

        node.Store.Evaluations.Skip(1).Select(e => (e.Result!.Deliveries.Count, e.Result.More)).Should().Equal(
            [(100, true), (100, true), (100, true)], "after 21 seconds of a 20-second budget no further page is read, though more wait");
    }

    [Fact]
    [Trait("Req", "INV-411")]
    public async Task ACheckThatReachesEveryRule_StartsTheNextCheckOneRuleFurtherOn()
    {
        var (store, _) = NewStore();
        var node = JobNode.Create(store, client: false, recordTimers: true, configure: b => b.AddAlerts(a =>
        {
            foreach (var name in (string[])["r1", "r2", "r3"])
            {
                a.AddRule(NotificationEvaluationStoreChecks.DeadLetters(name));
            }
        }));
        await using var started = await StartAsync(node);

        await RunChecksAsync(node, 3);

        Enumerable.Range(0, 4).Select(check => string.Join(" ", Evaluated(node, 3 * check).Take(3))).Should().Equal(
            "r1 r2 r3", "r2 r3 r1", "r3 r1 r2", "r1 r2 r3");
    }

    [Fact]
    [Trait("Req", "INV-411")]
    public async Task ARuleThatKeepsFailing_IsWarnedOnceAMinute_LoggedAtDebugInBetween_AndItsRecoveryIsLoggedWithTheStreak()
    {
        var (store, _) = NewStore();
        var failing = true;
        var node = JobNode.Create(store, client: false, recordTimers: true, configure: b => b.AddAlerts(a => a.AddRule(NotificationEvaluationStoreChecks.DeadLetters("broken"))));
        node.Store.BeforeEvaluation = (_, _) => failing ? Task.FromException(new InvalidOperationException("the evaluation failed")) : Task.CompletedTask;
        await using var started = await StartAsync(node);

        await RunChecksAsync(node, 3);
        failing = false;
        await RunChecksAsync(node, 2);

        node.Logs.Entries.Where(e => e.EventId.Name?.StartsWith("NotificationRuleEvaluation", StringComparison.Ordinal) == true)
            .Select(e => (e.EventId.Id, e.Level, e.Value("FailedChecks")))
            .Should().Equal(
                [(1079, LogLevel.Warning, (object?)1), (1081, LogLevel.Debug, 2), (1081, LogLevel.Debug, 3), (1079, LogLevel.Warning, 4), (1082, LogLevel.Information, 4)],
                "a warning at the first failure and once a minute after, Debug in between, and one recovery with the failures in a row");
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-410")]
    public async Task AFailingRuleThatIsRemoved_LosesItsStreak_SoWhenItComesBackItsFirstFailureStartsANewOne()
    {
        var (store, _) = NewStore();
        var withBroken = new Dictionary<string, string?>
        {
            ["Bellhop:Notifications:Rules:broken:Trigger"] = "DeadLettered",
            ["Bellhop:Notifications:Rules:broken:Channel"] = "ops",
            ["Bellhop:Notifications:Rules:keep:Trigger"] = "QueueDepth",
            ["Bellhop:Notifications:Rules:keep:Channel"] = "ops",
            ["Bellhop:Notifications:Rules:keep:Threshold"] = "1000",
        };
        var configuration = new ReloadableConfiguration(withBroken);
        var node = JobNode.Create(store, client: false, configure: b => b.AddAlerts(), recordTimers: true);
        ((Microsoft.Extensions.Configuration.IConfigurationBuilder)node.Host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()).Add(configuration);
        node.Store.BeforeEvaluation = (_, evaluation) =>
            evaluation.Rule.Name == "broken" ? Task.FromException(new InvalidOperationException("the evaluation failed")) : Task.CompletedTask;
        await using var started = await StartAsync(node);
        await RunChecksAsync(node, 1);

        configuration.Reload(withBroken.Where(e => !e.Key.Contains(":broken:", StringComparison.Ordinal)).ToDictionary());
        await RunChecksAsync(node, 1);
        configuration.Reload(withBroken);
        await RunChecksAsync(node, 1);

        node.Logs.Entries.Where(e => e.EventId.Name?.StartsWith("NotificationRuleEvaluation", StringComparison.Ordinal) == true)
            .Select(e => (e.EventId.Id, e.Value("FailedChecks")))
            .Should().Equal([(1079, (object?)1), (1081, 2), (1079, 1)], "the streak of the removed rule was dropped, not continued at 3");
    }

        [Fact]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "REQ-60")]
    public async Task AWorkerThatStopsCleanly_RecordsTheStopInTheStore()
    {
        var (store, clock) = NewStore();
        var node = await JobNode.StartAsync(store, worker: true, claims: false);
        var id = node.Id;
        await Eventually.Async(() => node.Store.HeartbeatCalls >= 1, "the worker sent its first heartbeat");

        await node.DisposeAsync();

        node.Store.StopRecords.Should().Be(1);
        (await store.GetNodesAsync(Ct)).Single(n => n.Node == id).StoppedAt.Should().Be(clock.Now, "the stop is recorded by the store's clock");
        node.Logged("NodeStopNotRecorded").Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "REQ-60")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARecordOfTheStopThatFailsOrHangs_IsLogged_AndTheStopStillCompletesWithinFiveSeconds(bool hangs)
    {
        var (store, _) = NewStore();
        var node = await JobNode.StartAsync(store, worker: true, claims: false);
        await Eventually.Async(() => node.Store.HeartbeatCalls >= 1, "the worker sent its first heartbeat");
        node.Store.StopRecordFailure = hangs ? null : new TimeoutException("the store is unreachable");
        node.Store.HoldStopRecords = hangs;

        var id = node.Id;
        var stopping = node.Host.StopAsync(Ct);
        await Eventually.Async(() => node.Store.StopRecords == 1, "the node is recording its stop");
        var recordingFrom = node.Clock.GetUtcNow();
        if (hangs)
        {
            node.Clock.Advance(HeartbeatStoreCallLimit - TimeSpan.FromTicks(1));
            stopping.IsCompleted.Should().BeFalse("the record may take up to five seconds");
            node.Clock.Advance(TimeSpan.FromTicks(1));
        }

        await stopping.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var logged = node.Logged("NodeStopNotRecorded").Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Id, logged.Value("NodeLostAfter")).Should().Be((LogLevel.Warning, 1080, (object?)new BellhopOptions().NodeLostAfter));
        logged.Exception.Should().BeAssignableTo(hangs ? typeof(OperationCanceledException) : typeof(TimeoutException));
        (node.Clock.GetUtcNow() - recordingFrom).Should().Be(hangs ? HeartbeatStoreCallLimit : TimeSpan.Zero);
        node.Host.Node().State.Should().Be(NodeState.Stopped, "a failed record never fails the stop");
        (await store.GetNodesAsync(Ct)).Single(n => n.Node == id).StoppedAt.Should().BeNull();
        node.Host.Dispose();
    }

    [Fact]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "REQ-60")]
    public async Task WithHeartbeats_AnAlertsOnlyNodeReportsTheWorkerThatWentSilent_NotTheOneThatStoppedCleanly_NorTheOneStillBeating()
    {
        var (store, clock) = NewStore();
        await using var alerts = await StartAsync(store, b => b.AddAlerts(a => a.AddRule(NotificationEvaluationStoreChecks.LostNodes())));
        var crashed = await JobNode.StartAsync(store, worker: true, claims: false);
        var stopped = await JobNode.StartAsync(store, worker: true, claims: false);
        await using var beating = await JobNode.StartAsync(store, worker: true, claims: false);
        foreach (var worker in new[] { crashed, stopped, beating })
        {
            await Eventually.Async(() => worker.Store.HeartbeatCalls >= 1, "the worker sent its first heartbeat");
        }

        var crashedId = crashed.Id;

        // A crash leaves no record of the stop: none of the node's calls reach the store any more.
        crashed.Store.StopRecordFailure = new IOException("the process died");
        await crashed.DisposeAsync();
        await stopped.DisposeAsync();

        var lostAfter = new BellhopOptions().NodeLostAfter;
        for (var passed = TimeSpan.Zero; passed <= lostAfter; passed += TimeSpan.FromMinutes(1))
        {
            clock.Now += TimeSpan.FromMinutes(1);
            await beating.RunHeartbeatsAsync();
            await RunChecksAsync(alerts, 1);
        }

        (await store.GetNotificationDeliveriesAsync(0, 10, Ct)).Select(d => (d.Rule, d.Subject)).Should().Equal(
            [("lost-nodes", crashedId)], "only the crashed worker sent no heartbeat for NodeLostAfter without a clean stop");
    }

    [Fact]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-242")]
    public async Task WithTheRecurringWrites_AnAlertsOnlyNodeReportsJobsNotStarted_ThenEachMissAndLateStartTheWritesRecord()
    {
        var (store, clock) = NewStore();
        clock.Now = new DateTimeOffset(2026, 11, 10, 1, 0, 0, TimeSpan.Zero);
        await using var alerts = await StartAsync(store, b => b.AddAlerts(a =>
        {
            a.AddRule(NotificationEvaluationStoreChecks.Late(TimeSpan.FromMinutes(5)));
            a.AddChannel(new NotificationChannel { Name = "ops", Type = NotificationChannelType.Logger });
        }));
        await using var operatorNode = await JobNode.StartAsync(store, attributedJob: false);
        var manager = operatorNode.Host.Services.GetRequiredService<IRecurringJobManager>();
        await manager.AddAsync<PlainJob>("by-trigger", "0 * * * *", options: new RecurringJobOptions { MisfirePolicy = MisfirePolicy.Skip }, ct: Ct);
        await manager.AddAsync<PlainJob>("by-schedule", "0 * * * *", ct: Ct);
        await manager.AddAsync<PlainJob>("by-pause", "0 * * * *", ct: Ct);
        await manager.AddAsync<PlainJob>("late-start", "0 * * * *", ct: Ct);

        // No worker runs while three instants fall due: the alerts-only node finds each job not started.
        clock.Now = new DateTimeOffset(2026, 11, 10, 4, 10, 0, TimeSpan.Zero);
        await RunChecksAsync(alerts, 1);
        var notStarted = await store.GetNotificationDeliveriesAsync(0, 100, Ct);
        notStarted.Select(d => d.Subject).Should().BeEquivalentTo(["by-trigger", "by-schedule", "by-pause", "late-start"]);

        await manager.PauseAsync("by-pause", Ct);
        await manager.AddOrUpdateAsync<PlainJob>("by-schedule", "30 4 * * *", ct: Ct);
        await using var worker = await JobNode.StartAsync(store, worker: true, claims: false, attributedJob: false);
        await worker.RunTriggersAsync();
        await RunChecksAsync(alerts, 2);

        var misses = (await store.GetRecurringMissesAsync(0, 100, Ct)).ToDictionary(m => m.RecurringJobName);
        misses.Keys.Should().BeEquivalentTo(["by-pause", "by-schedule", "by-trigger", "late-start"], "one record per write that passed over the instants");
        (misses["by-pause"].DroppedBy, misses["by-schedule"].DroppedBy, misses["by-trigger"].DroppedBy).Should().Be(
            (RecurringMissDropReason.Paused, RecurringMissDropReason.ScheduleChange, RecurringMissDropReason.MisfirePolicy));
        (await store.GetOccurrencesAsync("late-start", Ct)).Should().ContainSingle().Which.ScheduledFor.Should().Be(clock.Now.AddMinutes(-10));
        var all = await store.GetNotificationDeliveriesAsync(0, 100, Ct);
        all.GroupBy(d => d.Subject).ToDictionary(g => g.Key, g => g.Count()).Should().BeEquivalentTo(new Dictionary<string, int>
        {
            ["by-trigger"] = 2,
            ["by-schedule"] = 2,
            ["by-pause"] = 2,
            ["late-start"] = 3,
        }, "each job not started, then each miss record, and the occurrence late-start ran 10 minutes after its 04:00 instant");
        all.Skip(notStarted.Count).Should().OnlyContain(d => d.State == NotificationDeliveryState.Suppressed, "each subject's cooldown, opened when it had not started, merges the rest");
    }

    private static TimeSpan HeartbeatStoreCallLimit => Bellhop.Nodes.HeartbeatDuty.StoreCallLimit;

    private static (InMemoryJobStore Store, ManualClock Clock) NewStore()
    {
        var clock = new ManualClock(JobNode.Start);
        return (new InMemoryJobStore(clock), clock);
    }

    /// <summary>Starts an alerts node with no client or worker, and waits until its first check is done.</summary>
    private static Task<JobNode> StartAsync(IJobStore store, Action<BellhopBuilder> configure) =>
        StartAsync(JobNode.Create(store, client: false, configure: configure, recordTimers: true));

    private static async Task<JobNode> StartAsync(JobNode node)
    {
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => Checks(node) >= 1, "the node's first notification check was done");
        return node;
    }

    /// <summary>Runs that many more checks on the node: each is done once the node waits for the next.</summary>
    private static async Task RunChecksAsync(JobNode node, int checks)
    {
        for (var i = 0; i < checks; i++)
        {
            var done = Checks(node);
            node.Clock.Advance(_interval);
            await Eventually.Async(() => Checks(node) > done, "the node's notification check was done");
        }
    }

    // The rules the node's evaluations named, from the one at <paramref name="skip"/> on.
    private static IReadOnlyList<string> Evaluated(JobNode node, int skip) => [.. node.Store.Evaluations.Skip(skip).Select(e => e.Evaluation.Rule.Name)];

    // A check ends by starting the wait for the next one; an alerts-only node starts no other timer of that length.
    private static int Checks(JobNode node) => node.Timers!.StartsOf(_interval).Count;
}
