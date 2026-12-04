using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.EvaluationStore;
using static Bellhop.Storage.Conformance.Checks.NotificationCooldownStoreChecks;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The evaluation of rules that watch events, each alerted once per rule name from its version's start, checked the
/// same way on every store through <see cref="EvaluationStore"/>: where a version starts and what makes a new one, the
/// delivered marks kept per name, the events each trigger finds (dead-letters, the Nth failed attempt, missed and late
/// occurrences, lost nodes), paging, the lease check and the evaluation's validation.
/// </summary>
/// <remarks>
/// Every rule has a cooldown of 10 minutes and the cap is 1000 unless a check says otherwise, so a second delivery for a
/// subject within a cooldown is created Suppressed: a check counts deliveries, one per event and rule name, and looks at their
/// state only where the decision matters.
/// </remarks>
internal static class NotificationEvaluationStoreChecks
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static NotificationRule DeadLetters(string name = "dead-letters") =>
        new() { Name = name, Trigger = NotificationTrigger.DeadLettered, Channel = "ops" };

    public static NotificationRule Failures(int threshold, string name = "failures") =>
        new() { Name = name, Trigger = NotificationTrigger.RepeatedFailures, Channel = "ops", Threshold = threshold };

    public static NotificationRule Late(TimeSpan tolerance, string name = "late") =>
        new() { Name = name, Trigger = NotificationTrigger.RecurringLate, Channel = "ops", Tolerance = tolerance };

    public static NotificationRule LostNodes(string name = "lost-nodes") =>
        new() { Name = name, Trigger = NotificationTrigger.NodeLost, Channel = "ops" };

    /// <summary>One rule of every trigger, each valid with the settings its trigger reads.</summary>
    public static IReadOnlyList<NotificationRule> OneOfEachTrigger() =>
    [
        DeadLetters("t-dead"),
        Failures(2, "t-failures"),
        Late(TimeSpan.FromMinutes(5), "t-late"),
        LostNodes("t-nodes"),
        new() { Name = "t-rate", Trigger = NotificationTrigger.FailureRate, Channel = "ops", Threshold = 0.5, Window = TimeSpan.FromMinutes(10) },
        new() { Name = "t-depth", Trigger = NotificationTrigger.QueueDepth, Channel = "ops", Threshold = 100 },
        new() { Name = "t-throttle", Trigger = NotificationTrigger.ThrottleStarved, Channel = "ops", Tolerance = TimeSpan.FromMinutes(5) },
    ];

    /// <summary>
    /// A version's first evaluation records it and creates nothing, so a dead-letter before it is never alerted by it;
    /// one after it is alerted by the next evaluation, once, and evaluating again creates nothing.
    /// </summary>
    public static async Task TheFirstEvaluationOfAVersion_StartsIt_AndCreatesNothing_SoOnlyAnEventAfterItIsAlerted_OnceAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var before = await DeadLetterAsync(s.Store);

        await s.StartAsync(lease, DeadLetters());

        var again = await s.EvaluateAsync(lease, DeadLetters());
        (again.Started, again.Deliveries.Count, again.More).Should().Be((false, 0, false), "job {0} was dead-lettered before the version's start", before);
        var after = await DeadLetterAsync(s.Store);
        var fired = await s.EvaluateAsync(lease, DeadLetters());
        (fired.Started, fired.More).Should().Be((false, false));
        Subjects(fired).Should().Equal([after.Value], "the dead-letter after the start is alerted, with the job's id as subject");
        Kind(fired.Deliveries[0]).Should().Be(Pending);
        (await s.EvaluateAsync(lease, DeadLetters())).Deliveries.Should().BeEmpty("the event is marked delivered for the rule's name");
        (await s.DeliveriesAsync()).Should().Equal(fired.Deliveries, "the evaluations created nothing else");
    }

    /// <summary>Every event trigger starts at its version's first evaluation; a condition trigger never does.</summary>
    public static async Task EveryEventTrigger_StartsAtItsFirstEvaluation_AndNoConditionTriggerEverStartsAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        foreach (var rule in OneOfEachTrigger())
        {
            var watchesEvents = rule.Trigger is NotificationTrigger.DeadLettered or NotificationTrigger.RepeatedFailures
                or NotificationTrigger.RecurringLate or NotificationTrigger.NodeLost;
            var first = await s.EvaluateAsync(lease, rule);
            first.Started.Should().Be(watchesEvents, "{0} watches {1}", rule.Name, rule.Trigger);
            (await s.EvaluateAsync(lease, rule)).Started.Should().BeFalse("the store records {0}'s version now, or keeps none", rule.Name);
        }

        (await s.DeliveriesAsync()).Should().BeEmpty("nothing happened that a rule fires for");
    }

    /// <summary>
    /// An edit of a rule's threshold, tolerance or trigger starts a new version, so what the store recorded before its
    /// first evaluation is not alerted by it; an edit of its channel, template or cooldown keeps the version, which goes on
    /// alerting from where it was.
    /// </summary>
    public static async Task AnEditOfThresholdToleranceOrTrigger_StartsANewVersion_WhoseBacklogIsNotAlerted_ButAnEditOfChannelTemplateOrCooldownDoesNotAsync(
        EvaluationStore s)
    {
        var lease = await s.LeaseAsync();

        // Threshold: the failure at attempt 2 happened before the edited version's start.
        var atOne = Failures(1);
        await s.StartAsync(lease, atOne);
        var job = await CreateAsync(s.Store, Job(maxAttempts: 5));
        await s.FailAndRetryAsync(s.Store, job);
        await s.FailAndRetryAsync(s.Store, job);
        Subjects(await s.EvaluateAsync(lease, atOne)).Should().Equal([job.Value], "the version watching attempt 1 alerts it");
        var atTwo = atOne with { Threshold = 2 };
        await s.StartAsync(lease, atTwo);
        (await s.EvaluateAsync(lease, atTwo)).Deliveries.Should().BeEmpty("the failure at attempt 2 is before the edited version's start");

        // Tolerance: the miss happened before the edited version's start.
        var minute = Late(TimeSpan.FromMinutes(1));
        await s.StartAsync(lease, minute);
        await RecordMissAsync(s.Store, "nightly");
        var twoMinutes = minute with { Tolerance = TimeSpan.FromMinutes(2) };
        await s.StartAsync(lease, twoMinutes);
        (await s.EvaluateAsync(lease, twoMinutes)).Deliveries.Should().BeEmpty("the miss is before the edited version's start");

        // Trigger: the dead-letter, also a failure at attempt 1, happened before the edited version's start.
        var watch = DeadLetters("watch");
        await s.StartAsync(lease, watch);
        var first = await DeadLetterAsync(s.Store);
        Subjects(await s.EvaluateAsync(lease, watch)).Should().Equal([first.Value]);
        await DeadLetterAsync(s.Store);
        var widened = watch with { Trigger = NotificationTrigger.RepeatedFailures, Threshold = 1 };
        await s.StartAsync(lease, widened);
        (await s.EvaluateAsync(lease, widened)).Deliveries.Should().BeEmpty("the failed attempt is before the start of the rule with its new trigger");

        // Channel, template and cooldown: the same version goes on.
        var rule = DeadLetters("kept");
        await s.StartAsync(lease, rule);
        foreach (var edited in new[] { rule with { Channel = "pager" }, rule with { Template = "{{subject}} failed" }, rule with { Cooldown = TimeSpan.FromMinutes(1) } })
        {
            var id = await DeadLetterAsync(s.Store);
            var result = await s.EvaluateAsync(lease, edited);
            (result.Started, Subjects(result)).Should().BeEquivalentTo((false, new[] { id.Value }), "the edit keeps the rule's version: {0}", edited);
        }
    }

    /// <summary>A rule removed and added back with the same name and event settings alerts what happened while it was away, and repeats nothing.</summary>
    public static async Task ARuleRemovedAndAddedBack_ContinuesWhereItStopped_AndAlertsWhatHappenedWhileItWasAwayAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        await s.StartAsync(lease, DeadLetters());
        var first = await DeadLetterAsync(s.Store);
        Subjects(await s.EvaluateAsync(lease, DeadLetters())).Should().Equal([first.Value]);

        var whileAway = new[] { await DeadLetterAsync(s.Store), await DeadLetterAsync(s.Store) };
        var back = await s.EvaluateAsync(lease, DeadLetters());

        back.Started.Should().BeFalse("the store kept the version while no node loaded the rule");
        Subjects(back).Should().Equal(whileAway.Select(id => id.Value), "it alerts what happened while it was away, oldest first, and not job {0} again", first);
    }

    /// <summary>
    /// A tolerance edit that is rolled back: both versions watch the misses. The edited version delivered one miss for the
    /// name; the rolled-back version then alerts the miss that happened after the edited one's last evaluation, but not the
    /// one the edited version delivered; and the edited version, back again, alerts neither.
    /// </summary>
    public static async Task ARolledBackEdit_AlertsWhatItsVersionStillOwes_ButNotWhatTheOtherVersionOfTheNameDeliveredAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var original = Late(TimeSpan.FromMinutes(1));
        var edited = original with { Tolerance = TimeSpan.FromMinutes(2) };
        await s.StartAsync(lease, original);
        await RecordMissAsync(s.Store, "nightly");
        (await s.EvaluateAsync(lease, original)).Deliveries.Should().ContainSingle("the original version alerts the first miss");

        await s.StartAsync(lease, edited);
        await RecordMissAsync(s.Store, "nightly");
        (await s.EvaluateAsync(lease, edited)).Deliveries.Should().ContainSingle("the edited version alerts the second miss, after its start");
        await RecordMissAsync(s.Store, "nightly");

        var rolledBack = await s.EvaluateAsync(lease, original);
        rolledBack.Deliveries.Should().ContainSingle("the original owes the second and third misses, and the second is delivered for the name");
        (await s.EvaluateAsync(lease, edited)).Deliveries.Should().BeEmpty("the third miss is delivered for the name too");
        (await s.EvaluateAsync(lease, original)).Deliveries.Should().BeEmpty();
        (await s.DeliveriesAsync()).Should().HaveCount(3, "three misses, each delivered once for the name");
        (await s.Store.GetRecurringMissesAsync(0, 10, Ct)).Should().HaveCount(3);
    }

    /// <summary>
    /// A rename is a new rule for both marks: the new name starts anew, and when the rename is rolled back the old name
    /// alerts what happened while it was away, including what the new name delivered.
    /// </summary>
    public static async Task ARename_IsANewRuleForBothMarks_AndItsRollbackAlertsWhatHappenedWhileAway_IncludingWhatTheNewNameDeliveredAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var old = DeadLetters("old-name");
        var renamed = old with { Name = "new-name" };
        await s.StartAsync(lease, old);
        var first = await DeadLetterAsync(s.Store);
        Subjects(await s.EvaluateAsync(lease, old)).Should().Equal([first.Value]);

        await s.StartAsync(lease, renamed);
        var second = await DeadLetterAsync(s.Store);
        Subjects(await s.EvaluateAsync(lease, renamed)).Should().Equal([second.Value], "the new name alerts what happened after its start, and not job {0}", first);

        var rolledBack = await s.EvaluateAsync(lease, old);
        Subjects(rolledBack).Should().Equal([second.Value], "the old name alerts what happened while it was away, though the new name delivered it");
        Kind(rolledBack.Deliveries[0]).Should().Be(Pending, "the subject cooldown is the old name's own");
        (await s.EvaluateAsync(lease, renamed)).Deliveries.Should().BeEmpty();
        (await s.DeliveriesAsync()).Select(d => (d.Rule, d.Subject)).Should().Equal(
            ("old-name", first.Value), ("new-name", second.Value), ("old-name", second.Value));
    }

    /// <summary>
    /// An event recorded between an old version's last evaluation and the new version's first, for an edit or a rename
    /// that is not rolled back, is alerted by neither.
    /// </summary>
    public static async Task AnEventBetweenTheOldVersionsLastEvaluationAndTheNewOnesFirst_IsAlertedByNeitherAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var old = DeadLetters("old-name");
        var renamed = old with { Name = "new-name" };
        await s.StartAsync(lease, old);
        await DeadLetterAsync(s.Store);
        (await s.EvaluateAsync(lease, old)).Deliveries.Should().ContainSingle();
        await DeadLetterAsync(s.Store);
        await s.StartAsync(lease, renamed);

        var original = Late(TimeSpan.FromMinutes(1));
        var edited = original with { Tolerance = TimeSpan.FromMinutes(2) };
        await s.StartAsync(lease, original);
        await RecordMissAsync(s.Store, "nightly");
        (await s.EvaluateAsync(lease, original)).Deliveries.Should().ContainSingle();
        await RecordMissAsync(s.Store, "nightly");
        await s.StartAsync(lease, edited);

        for (var pass = 0; pass < 2; pass++)
        {
            (await s.EvaluateAsync(lease, renamed)).Deliveries.Should().BeEmpty("the second dead-letter is before the new name's start");
            (await s.EvaluateAsync(lease, edited)).Deliveries.Should().BeEmpty("the second miss is before the edited version's start");
        }

        (await s.DeliveriesAsync()).Should().HaveCount(2, "only what the old versions found before they were replaced");
    }

    /// <summary>
    /// An evaluation under a token that does not hold the lease returns null and changes nothing: it records no version,
    /// moves no version on, marks no event and creates no delivery, so the holder's evaluations find everything.
    /// </summary>
    public static async Task AnEvaluationUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothingAsync(EvaluationStore s)
    {
        var stale = await s.LeaseAsync("a1", TimeSpan.FromMinutes(2));
        await s.StartAsync(stale, DeadLetters());
        var dead = await DeadLetterAsync(s.Store);
        await s.Store.CreateJobsAsync([Job(queue: "deep"), Job(queue: "deep")], "client", Ct);
        await s.PassTimeAsync(TimeSpan.FromMinutes(3));
        var held = await s.LeaseAsync("a2");
        var depth = new NotificationRule { Name = "depth", Trigger = NotificationTrigger.QueueDepth, Channel = "ops", Threshold = 1 };

        await s.SettleAsync();
        foreach (var token in new[] { stale.Token, "a-token-no-node-was-given" })
        {
            foreach (var rule in new[] { DeadLetters(), DeadLetters("never-started"), depth })
            {
                (await s.Store.EvaluateNotificationRuleAsync(token, Evaluation(rule), Ct)).Should().BeNull("the lease is not held under {0}", token);
            }
        }

        (await s.DeliveriesAsync()).Should().BeEmpty();
        await s.StartAsync(held, DeadLetters("never-started"));
        Subjects(await s.EvaluateAsync(held, DeadLetters())).Should().Equal([dead.Value], "the refused evaluations marked nothing and moved nothing on");
        Subjects(await s.EvaluateAsync(held, depth)).Should().Equal(["deep"], "the refused evaluation opened no subject cooldown");
    }

    /// <summary>
    /// A delivery the cooldowns create Suppressed, by the cap or as a duplicate, still marks its event delivered, so the
    /// event is not delivered again once the cooldowns have ended.
    /// </summary>
    public static async Task AnEventWhoseDeliveryIsCreatedSuppressed_IsStillMarked_SoItIsNeverDeliveredAgainAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        await s.StartAsync(lease, DeadLetters());
        var first = await DeadLetterAsync(s.Store);
        var second = await DeadLetterAsync(s.Store);

        var capped = await s.EvaluateAsync(lease, DeadLetters(), cap: 1);
        capped.Deliveries.Select(d => (d.Subject, Kind(d))).Should().Equal((first.Value, Pending), (second.Value, Capped));

        // A subject cooldown opened for the third job before it is dead-lettered makes its delivery a duplicate.
        var third = await CreateAsync(s.Store);
        var opener = await FireAsync(s.Store, lease, third.Value, cap: 1000, rule: "dead-letters");
        await EndAttemptAsync(s.Store, third, await ClaimAsync(s.Store, third), JobTransitionReason.AttemptsExhausted, retry: false);
        var duplicate = await s.EvaluateAsync(lease, DeadLetters());
        duplicate.Deliveries.Select(d => (d.Subject, Kind(d))).Should().Equal((third.Value, Duplicate));

        await FailAsync(s.Store, lease, capped.Deliveries[0].Id);
        await FailAsync(s.Store, lease, opener.Id);
        await s.PassTimeAsync(Cooldown);
        (await s.EvaluateAsync(lease, DeadLetters(), cap: 1)).Deliveries.Should().BeEmpty("every event was marked, though two deliveries were suppressed");
        (await s.DeliveriesAsync()).Should().HaveCount(4, "three events and the opener the test fired");
    }

    /// <summary>Two rules watching the same events each alert each event once, with deliveries of their own.</summary>
    public static async Task TwoRulesWatchingTheSameEvents_EachAlertEachEventOnceAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        await s.StartAsync(lease, DeadLetters("ops"));
        await s.StartAsync(lease, DeadLetters("crm"));
        var id = await DeadLetterAsync(s.Store);

        foreach (var name in new[] { "ops", "crm" })
        {
            var fired = await s.EvaluateAsync(lease, DeadLetters(name));
            fired.Deliveries.Select(d => (d.Subject, Kind(d))).Should().Equal([(id.Value, Pending)], "{0} has its own marks and cooldowns", name);
            (await s.EvaluateAsync(lease, DeadLetters(name))).Deliveries.Should().BeEmpty();
        }
    }

    /// <summary>
    /// A job dead-lettered, requeued (one, or several as a bulk requeue does) and dead-lettered again gets a delivery for
    /// each dead-letter: each recorded state change is its own event.
    /// </summary>
    public static async Task AJobDeadLetteredRequeuedAndDeadLetteredAgain_GetsADeliveryForEachDeadLetterAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        await s.StartAsync(lease, DeadLetters());
        var single = await DeadLetterAsync(s.Store);
        var bulk = new[] { await DeadLetterAsync(s.Store), await DeadLetterAsync(s.Store) };
        (await s.EvaluateAsync(lease, DeadLetters())).Deliveries.Should().HaveCount(3);

        foreach (var id in bulk.Prepend(single))
        {
            await RequeueAsync(s.Store, id);
            await EndAttemptAsync(s.Store, id, await ClaimAsync(s.Store, id), JobTransitionReason.AttemptsExhausted, retry: false);
        }

        var again = await s.EvaluateAsync(lease, DeadLetters());
        Subjects(again).Should().Equal(bulk.Prepend(single).Select(id => id.Value), "each second dead-letter is a new event");
        (await s.DeliveriesAsync()).GroupBy(d => d.Subject).Should().OnlyContain(g => g.Count() == 2);
    }

    /// <summary>
    /// A job deleted, or removed by retention, before an evaluation found its dead-letter is not alerted; a dead-letter of a
    /// job still stored is.
    /// </summary>
    public static async Task AnEventWhoseJobWasRemovedBeforeAnEvaluationFoundIt_IsNotAlertedAsync(EvaluationStore s)
    {
        var first = await s.LeaseAsync();
        await s.StartAsync(first, DeadLetters());
        var deleted = await DeadLetterAsync(s.Store);
        var expired = await DeadLetterAsync(s.Store);

        (await s.Store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();
        await s.PassTimeAsync(TimeSpan.FromDays(31));
        var retention = TimeSpan.FromDays(30);
        (await s.Store.RemoveExpiredJobsAsync(retention, retention, retention, 100, "sweeper", Ct)).Jobs.Select(j => j.Id).Should().Equal(expired);
        var kept = await DeadLetterAsync(s.Store);
        var lease = await s.LeaseAsync("a2");

        Subjects(await s.EvaluateAsync(lease, DeadLetters())).Should().Equal([kept.Value], "the removed jobs' dead-letters are not alerted");
    }

    /// <summary>
    /// MaxFirings pages the events, oldest first: a full page says More and the next evaluation goes on from it. For a rule
    /// that also watches a condition (RecurringLate), the condition is read by every evaluation but the one that starts
    /// the version, a full page of events or not, and a full page of its subjects says More too.
    /// </summary>
    public static async Task MaxFirings_PagesTheEventsOldestFirst_WithMore_AndTheNotStartedConditionRunsEvenWhenAPageIsFullAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        await s.StartAsync(lease, DeadLetters());
        var ids = new List<JobId>();
        for (var n = 0; n < 5; n++)
        {
            ids.Add(await DeadLetterAsync(s.Store));
        }

        var pages = new List<(int Count, bool More)>();
        var subjects = new List<string>();
        for (var call = 0; call < 4; call++)
        {
            var page = await s.EvaluateAsync(lease, DeadLetters(), maxFirings: 2);
            pages.Add((page.Deliveries.Count, page.More));
            subjects.AddRange(Subjects(page));
        }

        pages.Should().Equal((2, true), (2, true), (1, false), (0, false));
        subjects.Should().Equal(ids.Select(id => id.Value), "oldest first, each once");

        var late = Late(TimeSpan.FromMinutes(5));
        await s.StartAsync(lease, late);
        for (var n = 0; n < 3; n++)
        {
            await RecordMissAsync(s.Store, "nightly");
        }

        await AddRecurringAsync(s.Store, EvaluationStore.Recurring("overdue", await s.NowAsync() - TimeSpan.FromMinutes(30)));
        var full = await s.EvaluateAsync(lease, late, maxFirings: 2);
        (string.Join(", ", Subjects(full)), full.More).Should().Be(
            ("nightly, nightly, overdue", true), "a full page of misses, and the job that has not started read in the same call");
        var rest = await s.EvaluateAsync(lease, late, maxFirings: 2);
        (string.Join(", ", Subjects(rest)), rest.More).Should().Be(("nightly", false), "the last miss; the condition skips overdue, whose cooldown is open");

        // A version started after every miss: a full page of the condition's subjects says More on its own.
        var other = Late(TimeSpan.FromMinutes(5), "late-other");
        await s.StartAsync(lease, other);
        foreach (var name in new[] { "overdue-2", "overdue-3" })
        {
            await AddRecurringAsync(s.Store, EvaluationStore.Recurring(name, await s.NowAsync() - TimeSpan.FromMinutes(30)));
        }

        var conditions = await s.EvaluateAsync(lease, other, maxFirings: 2);
        (string.Join(", ", Subjects(conditions)), conditions.More).Should().Be(("overdue, overdue-2", true), "no event, and a full page of subjects");
        var last = await s.EvaluateAsync(lease, other, maxFirings: 2);
        (string.Join(", ", Subjects(last)), last.More).Should().Be(("overdue-3", false));
    }

    /// <summary>
    /// A rule that watches the third failed attempt, of a job with five, alerts that attempt only, with the job's id as
    /// subject; with three, the final attempt that dead-letters the job counts; a timeout counts; with a threshold of six,
    /// a job of five attempts never fires it.
    /// </summary>
    public static async Task RepeatedFailures_AlertTheAttemptWhoseNumberIsTheThreshold_TheFinalOneAndATimeoutIncluded_AndNoOtherAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var third = Failures(3, "third");
        var sixth = Failures(6, "sixth");
        await s.StartAsync(lease, third);
        await s.StartAsync(lease, sixth);

        var five = await CreateAsync(s.Store, Job(maxAttempts: 5));
        var perAttempt = new List<int>();
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            if (attempt < 5)
            {
                await s.FailAndRetryAsync(s.Store, five, attempt == 4 ? JobTransitionReason.Timeout : JobTransitionReason.Failed);
            }
            else
            {
                await EndAttemptAsync(s.Store, five, await ClaimAsync(s.Store, five), JobTransitionReason.AttemptsExhausted, retry: false);
            }

            var fired = await s.EvaluateAsync(lease, third);
            perAttempt.Add(fired.Deliveries.Count);
            Subjects(fired).Should().OnlyContain(subject => subject == five.Value);
        }

        perAttempt.Should().Equal([0, 0, 1, 0, 0], "only the third failed attempt makes the third failure");
        (await s.Store.GetJobAsync(five, Ct))!.State.Should().Be(JobState.DeadLettered);

        var three = await CreateAsync(s.Store, Job(maxAttempts: 3));
        await s.FailAndRetryAsync(s.Store, three);
        await s.FailAndRetryAsync(s.Store, three);
        await EndAttemptAsync(s.Store, three, await ClaimAsync(s.Store, three), JobTransitionReason.AttemptsExhausted, retry: false);
        Subjects(await s.EvaluateAsync(lease, third)).Should().Equal([three.Value], "the final attempt, which dead-lettered the job, counts");

        var timedOut = await CreateAsync(s.Store, Job(maxAttempts: 5));
        await s.FailAndRetryAsync(s.Store, timedOut);
        await s.FailAndRetryAsync(s.Store, timedOut);
        await s.FailAndRetryAsync(s.Store, timedOut, JobTransitionReason.Timeout);
        Subjects(await s.EvaluateAsync(lease, third)).Should().Equal([timedOut.Value], "an attempt that timed out failed");

        (await s.EvaluateAsync(lease, sixth)).Deliveries.Should().BeEmpty("no job had a sixth attempt");
    }

    /// <summary>
    /// The third attempt interrupted by a lease expiry, or released at shutdown, is not a failed attempt. A release takes
    /// the attempt back, so the next claim is the third again and its failure fires the rule; after an interruption the
    /// next is the fourth, which does not.
    /// </summary>
    public static async Task AThirdAttemptInterruptedOrReleased_IsNoFailure_AndOnlyAReleaseLeavesTheNextClaimTheThirdAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var third = Failures(3);
        await s.StartAsync(lease, third);
        var interrupted = await CreateAsync(s.Store, Job(maxAttempts: 5));
        var released = await CreateAsync(s.Store, Job(maxAttempts: 5));
        foreach (var id in new[] { interrupted, released })
        {
            await s.FailAndRetryAsync(s.Store, id);
            await s.FailAndRetryAsync(s.Store, id);
        }

        await s.InterruptAsync(s.Store, interrupted);
        await ReleaseAsync(s.Store, released);
        (await s.EvaluateAsync(lease, third)).Deliveries.Should().BeEmpty("neither third attempt failed");

        foreach (var id in new[] { interrupted, released })
        {
            await s.FailAndRetryAsync(s.Store, id);
        }

        (await s.Store.GetJobAsync(interrupted, Ct))!.Attempt.Should().Be(4);
        (await s.Store.GetJobAsync(released, Ct))!.Attempt.Should().Be(3);
        Subjects(await s.EvaluateAsync(lease, third)).Should().Equal([released.Value], "the released job's failure was its third attempt; the other's its fourth");
    }

    /// <summary>A requeue starts the attempt count again, so the job's third failed attempt after it is alerted again.</summary>
    public static async Task ARequeue_StartsTheAttemptCountAgain_SoTheNextThirdFailureIsAlertedAgainAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var third = Failures(3);
        await s.StartAsync(lease, third);
        var id = await CreateAsync(s.Store, Job(maxAttempts: 3));

        for (var round = 0; round < 2; round++)
        {
            if (round == 1)
            {
                await RequeueAsync(s.Store, id);
            }

            await s.FailAndRetryAsync(s.Store, id);
            await s.FailAndRetryAsync(s.Store, id);
            (await s.EvaluateAsync(lease, third)).Deliveries.Should().BeEmpty("round {0}: two attempts failed", round);
            await EndAttemptAsync(s.Store, id, await ClaimAsync(s.Store, id), JobTransitionReason.AttemptsExhausted, retry: false);
            Subjects(await s.EvaluateAsync(lease, third)).Should().Equal([id.Value], "round {0}: the third attempt failed", round);
        }
    }

    /// <summary>
    /// Each record of missed instants is one delivery, with the recurring job's name as subject, whether a trigger, a
    /// schedule change or a pause wrote it, and however many instants it covers; a miss is alerted though the next
    /// occurrence ran and finished after it. Instants that fall due while the job is paused are no miss and alert nothing.
    /// </summary>
    public static async Task EachRecordOfMissedInstants_IsOneDelivery_WhicheverWriteRecordedIt_EvenOnceTheNextOccurrenceFinishedAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var late = Late(TimeSpan.FromMinutes(5));
        await s.StartAsync(lease, late);

        await RecordMissAsync(s.Store, "by-trigger", RecurringMissDropReason.MisfirePolicy);
        await RecordMissAsync(s.Store, "by-schedule", RecurringMissDropReason.ScheduleChange);
        await RecordMissAsync(s.Store, "by-pause", RecurringMissDropReason.Paused);

        // A trigger missing three instants, which runs the next one at once; its job finishes before any evaluation.
        var now = await s.NowAsync();
        var read = await AddRecurringAsync(s.Store, EvaluationStore.Recurring("finished", now));
        var result = await WriteAsync(s.Store, RecurringJobWrite.Trigger(
            read, now.AddHours(1), null, [Occurrence("finished", now)], new MissedInstants(now.AddHours(-3), now.AddHours(-1), 3, 3, RecurringMissDropReason.MisfirePolicy)));
        var occurrenceJob = result.Occurrences.Single().Job!.Id;
        await SucceedAsync(s.Store, occurrenceJob);

        var fired = await s.EvaluateAsync(lease, late);
        Subjects(fired).Should().BeEquivalentTo(["by-trigger", "by-schedule", "by-pause", "finished"], "one delivery per record, and the occurrence started within the tolerance");
        (await s.Store.GetJobAsync(occurrenceJob, Ct))!.State.Should().Be(JobState.Succeeded);

        foreach (var pending in fired.Deliveries.Where(d => d.State == NotificationDeliveryState.Pending))
        {
            await SendAsync(s.Store, lease, pending.Id);
        }

        await s.PassTimeAsync(TimeSpan.FromHours(4));
        Subjects(await s.EvaluateAsync(lease, late)).Should().BeEquivalentTo(
            ["by-trigger", "by-schedule", "finished"], "the active jobs' next runs are hours overdue now, but instants that fell due while by-pause was paused are no miss");
    }

    /// <summary>
    /// An occurrence whose job was created more than the tolerance after its due time is alerted once; one created
    /// within the tolerance is not.
    /// </summary>
    public static async Task AnOccurrenceStartedMoreThanTheToleranceLate_IsAlertedOnce_AndOneWithinItIsNotAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var late = Late(TimeSpan.FromMinutes(5));
        await s.StartAsync(lease, late);
        var now = await s.NowAsync();
        var tardy = await AddRecurringAsync(s.Store, EvaluationStore.Recurring("tardy", now.AddMinutes(10)));
        var timely = await AddRecurringAsync(s.Store, EvaluationStore.Recurring("timely", now.AddMinutes(18)));
        await s.PassTimeAsync(TimeSpan.FromMinutes(20));

        // Read again: a store whose time passes by moving its stored times has moved the next runs.
        foreach (var read in new[] { await ReadRecurringAsync(s.Store, tardy.Name), await ReadRecurringAsync(s.Store, timely.Name) })
        {
            await WriteAsync(s.Store, RecurringJobWrite.Trigger(read, read.NextRunAt!.Value.AddHours(1), null, [Occurrence(read.Name, read.NextRunAt.Value)], null));
        }

        Subjects(await s.EvaluateAsync(lease, late)).Should().Equal(["tardy"], "its job was created about 10 minutes after its due time; timely's about 2");
        (await s.EvaluateAsync(lease, late)).Deliveries.Should().BeEmpty("the late start is one event");
    }

    /// <summary>
    /// An occurrence whose job was created late, but which is no longer stored when the rule reads the start, fires
    /// nothing: its lateness is judged from the occurrence.
    /// </summary>
    public static async Task ALateStartWhoseOccurrenceIsNoLongerStored_FiresNothingAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var late = Late(TimeSpan.FromMinutes(5));
        await s.StartAsync(lease, late);
        await AddRecurringAsync(s.Store, EvaluationStore.Recurring("tardy", (await s.NowAsync()).AddMinutes(10)));
        await s.PassTimeAsync(TimeSpan.FromMinutes(20));
        var read = await ReadRecurringAsync(s.Store, "tardy");
        var written = await WriteAsync(s.Store, RecurringJobWrite.Trigger(read, read.NextRunAt!.Value.AddHours(1), null, [Occurrence("tardy", read.NextRunAt.Value)], null));
        var job = written.Occurrences.Single().Job!.Id;

        await s.RemoveOccurrencesAsync("tardy");

        (await s.EvaluateAsync(lease, late)).Deliveries.Should().BeEmpty("the occurrence job {0} started about 10 minutes late, but its occurrence is gone", job);
        (await s.Store.GetJobAsync(job, Ct)).Should().NotBeNull("only the occurrence was removed");
    }

    /// <summary>
    /// An active recurring job whose stored next run is more than the tolerance in the past, as when no worker runs its
    /// trigger, fires the rule as a condition; one within the tolerance, and a paused one, do not; and while the subject
    /// cooldown is open the condition records nothing more.
    /// </summary>
    public static async Task ARecurringJobWhoseNextRunIsMoreThanTheToleranceInThePast_FiresAsNotStarted_ButOneWithinItOrPausedDoesNotAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var late = Late(TimeSpan.FromMinutes(5));
        await s.StartAsync(lease, late);
        var now = await s.NowAsync();
        await AddRecurringAsync(s.Store, EvaluationStore.Recurring("stuck", now.AddMinutes(1)));
        await AddRecurringAsync(s.Store, EvaluationStore.Recurring("soon", now.AddMinutes(8)));
        await AddRecurringAsync(s.Store, EvaluationStore.Recurring("paused", now.AddMinutes(1), RecurringJobState.Paused));
        await s.PassTimeAsync(TimeSpan.FromMinutes(10));

        var fired = await s.EvaluateAsync(lease, late);
        fired.Deliveries.Select(d => (d.Subject, Kind(d))).Should().Equal([("stuck", Pending)], "stuck is about 9 minutes overdue, soon about 2, and paused is paused");
        (await s.EvaluateAsync(lease, late)).Deliveries.Should().BeEmpty("a condition records nothing while its subject cooldown is open");
        (await s.DeliveriesAsync()).Should().ContainSingle();
    }

    /// <summary>
    /// A node silent for NodeLostAfter is alerted once, with its id as subject, and one silent for less is not; a node that
    /// keeps sending heartbeats never is; with NodeLostAfter at 2 minutes, a node 2 minutes silent is.
    /// </summary>
    public static async Task ANodeSilentForNodeLostAfter_IsAlertedOnce_ButOneSilentForLessOrStillBeatingIsNotAsync(EvaluationStore s, TimeSpan nodeLostAfter)
    {
        var lease = await s.LeaseAsync();
        var rule = LostNodes();
        await s.StartAsync(lease, rule, nodeLostAfter);
        await HeartbeatAsync(s.Store, "silent");
        await HeartbeatAsync(s.Store, "beating");
        await s.PassTimeAsync(nodeLostAfter / 2);
        await HeartbeatAsync(s.Store, "beating");
        await HeartbeatAsync(s.Store, "recent");

        await s.PassTimeAsync(nodeLostAfter / 2);
        await HeartbeatAsync(s.Store, "beating");
        Subjects(await s.EvaluateAsync(lease, rule, nodeLostAfter: nodeLostAfter)).Should().Equal(["silent"], "silent sent nothing for {0}; recent for half of it", nodeLostAfter);

        for (var beat = 0; beat < 3; beat++)
        {
            await s.PassTimeAsync(nodeLostAfter / 2);
            await HeartbeatAsync(s.Store, "beating");
            var later = await s.EvaluateAsync(lease, rule, nodeLostAfter: nodeLostAfter);
            Subjects(later).Should().Equal(beat == 0 ? ["recent"] : [], "beating never went silent, and each loss is one event");
        }
    }

    /// <summary>
    /// A node that recorded a clean stop is not alerted, until a heartbeat clears the stop; a node lost, beating again and
    /// lost again is alerted twice; a node lost before the version's start is not alerted by it.
    /// </summary>
    public static async Task ACleanStopIsNotAlerted_UntilAHeartbeatClearsIt_AndANodeLostTwiceIsAlertedTwice_ButOneLostBeforeTheStartNeverAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var rule = LostNodes();
        var lostAfter = TimeSpan.FromMinutes(5);
        await HeartbeatAsync(s.Store, "before-start");
        await s.PassTimeAsync(lostAfter + TimeSpan.FromMinutes(1));
        await s.StartAsync(lease, rule);

        await HeartbeatAsync(s.Store, "stopped");
        await HeartbeatAsync(s.Store, "flapping");
        await s.Store.RecordNodeStoppedAsync("stopped", Ct);
        (await s.Store.GetNodesAsync(Ct)).Single(n => n.Node == "stopped").StoppedAt.Should().NotBeNull();
        await s.Store.RecordNodeStoppedAsync("a-node-never-seen", Ct);
        await s.PassTimeAsync(lostAfter + TimeSpan.FromMinutes(1));
        Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal(["flapping"], "stopped stopped cleanly, and before-start was lost before the version's start");

        await HeartbeatAsync(s.Store, "stopped");
        await HeartbeatAsync(s.Store, "flapping");
        (await s.Store.GetNodesAsync(Ct)).Select(n => (n.Node, n.StoppedAt)).Should().BeEquivalentTo(
            [("before-start", (DateTimeOffset?)null), ("stopped", null), ("flapping", null)], "a heartbeat clears the stop, and an unknown node's stop records nothing");
        await s.PassTimeAsync(lostAfter + TimeSpan.FromMinutes(1));
        Subjects(await s.EvaluateAsync(lease, rule)).Should().BeEquivalentTo(["stopped", "flapping"], "each went silent after a new heartbeat");
        (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty();
        (await s.DeliveriesAsync()).Select(d => d.Subject).Should().NotContain("before-start");
    }

    /// <summary>
    /// An evaluation that is not valid is refused before anything is read or written: no version is recorded, so a later
    /// valid evaluation still starts it. A clean stop of a node that is not a valid id is refused.
    /// </summary>
    public static async Task EvaluationsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(EvaluationStore s)
    {
        var lease = await s.LeaseAsync();
        var rule = DeadLetters();
        var valid = Evaluation(rule);

        await FluentActions.Awaiting(() => s.Store.EvaluateNotificationRuleAsync(lease.Token, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => s.Store.EvaluateNotificationRuleAsync(null!, valid, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => s.Store.EvaluateNotificationRuleAsync(lease.Token, valid with { Rule = null! }, Ct)).Should().ThrowAsync<ArgumentNullException>();
        var invalid = new NotificationEvaluation[]
        {
            valid with { Rule = rule with { Channel = "" } },
            valid with { Rule = Failures(3) with { Threshold = null } },
            valid with { Rule = rule with { Threshold = 2 } },
            valid with { MaxDeliveriesPerCooldown = 0 },
            valid with { NodeLostAfter = TimeSpan.Zero },
            valid with { NodeLostAfter = TimeSpan.FromSeconds(-1) },
            valid with { NodeLostAfter = NotificationRule.MaxDuration + TimeSpan.FromTicks(1) },
            valid with { MaxFirings = 0 },
            valid with { MaxFirings = NotificationEvaluation.MaxFiringsLimit + 1 },
        };
        foreach (var evaluation in invalid)
        {
            await FluentActions.Awaiting(() => s.Store.EvaluateNotificationRuleAsync(lease.Token, evaluation, Ct))
                .Should().ThrowAsync<ArgumentException>("{0} is not valid", evaluation);
        }

        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            await FluentActions.Awaiting(() => s.Store.EvaluateNotificationRuleAsync(lease.Token, valid, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        }

        await s.StartAsync(lease, rule);
        (await s.EvaluateAsync(lease, rule, maxFirings: 1)).Started.Should().BeFalse();
        (await s.EvaluateAsync(lease, rule, maxFirings: NotificationEvaluation.MaxFiringsLimit, nodeLostAfter: NotificationRule.MaxDuration)).Started.Should().BeFalse();
        (await s.DeliveriesAsync()).Should().BeEmpty();

        await FluentActions.Awaiting(() => s.Store.RecordNodeStoppedAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => s.Store.RecordNodeStoppedAsync("", Ct)).Should().ThrowAsync<ArgumentException>();
        (await s.Store.GetNodesAsync(Ct)).Should().BeEmpty();
    }
}
