using Bellhop.Notifications;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A rule's firing decided by the store, and the digests of the rule cooldowns that ended, checked the same way on every
/// store: each store's tests call these with an empty store of its own and how to let the store's time pass.
/// </summary>
/// <remarks>
/// <para>
/// The cooldown is 10 minutes throughout. <c>passTime</c> lets at least the span of the store's time pass, and no more than
/// that plus a moment much shorter than a minute, so no check depends on what happens within a second of a cooldown's
/// end; the in-memory store's own tests check the exact end.
/// </para>
/// <para>
/// What a firing decided is read from the delivery: Pending, Suppressed as a duplicate (not capped), or Suppressed by the
/// cap (<see cref="NotificationDelivery.IsCapped"/>). The cooldowns themselves are the store's own: the checks see them
/// only through the decisions and digests they lead to.
/// </para>
/// </remarks>
internal static class NotificationCooldownStoreChecks
{
    public const string Pending = "pending";
    public const string Duplicate = "duplicate";
    public const string Capped = "capped";
    public const string RuleName = "dead-letters";

    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan LongLease = TimeSpan.FromDays(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What a firing decided, or the state of any other delivery.</summary>
    public static string Kind(NotificationDelivery delivery) => (delivery.State, delivery.IsCapped) switch
    {
        (NotificationDeliveryState.Pending, false) => Pending,
        (NotificationDeliveryState.Suppressed, false) => Duplicate,
        (NotificationDeliveryState.Suppressed, true) => Capped,
        _ => delivery.IsCapped ? $"{delivery.State}, capped" : delivery.State.ToString(),
    };

    public static NotificationFiring Firing(string subject, int cap, string rule = RuleName, TimeSpan? cooldown = null) =>
        new() { Rule = rule, Subject = subject, Cooldown = cooldown ?? Cooldown, MaxDeliveriesPerCooldown = cap };

    /// <summary>
    /// Each branch of the decision: Pending opens the subject and the rule cooldown, a firing for the same subject is a
    /// duplicate, one for another subject is Pending inside the open rule cooldown until the cap is reached and capped
    /// after; where both apply it is a duplicate, not capped. The deliveries are read back as returned.
    /// </summary>
    public static async Task EachBranchOfTheDecision_IsTakenAsTheOpenCooldownsDecide_AndADuplicateWinsOverTheCapAsync(IJobStore store)
    {
        var lease = await TakeAsync(store);

        var first = await FireAsync(store, lease, "a", cap: 2);
        first.Should().BeEquivalentTo(new
        {
            Rule = RuleName,
            Subject = "a",
            State = NotificationDeliveryState.Pending,
            IsTest = false,
            IsDigest = false,
            IsCapped = false,
            Attempts = 0,
            Node = "a1",
            LastError = (string?)null,
            Digest = (NotificationDigest?)null,
        });
        (first.UpdatedAt, first.NextAttemptAt).Should().Be((first.CreatedAt, first.CreatedAt), "a Pending delivery is due at once");

        var duplicate = await FireAsync(store, lease, "a", cap: 2);
        duplicate.Should().BeEquivalentTo(new { State = NotificationDeliveryState.Suppressed, IsCapped = false, Attempts = 0, Node = "a1", Digest = (NotificationDigest?)null });
        duplicate.Id.Should().BeGreaterThan(first.Id);
        Kind(await FireAsync(store, lease, "b", cap: 2)).Should().Be(Pending, "b has no subject cooldown, and the rule cooldown a opened has room for a second");
        var capped = await FireAsync(store, lease, "c", cap: 2);
        capped.Should().BeEquivalentTo(new { State = NotificationDeliveryState.Suppressed, IsCapped = true, IsDigest = false, Attempts = 0, Node = "a1" }, "two were created Pending in the open rule cooldown");
        Kind(await FireAsync(store, lease, "a", cap: 2)).Should().Be(Duplicate, "a's subject cooldown is open and the cap is reached: it is a duplicate, not capped");
        Kind(await FireAsync(store, lease, "c", cap: 2)).Should().Be(Capped, "a capped delivery opened no subject cooldown for c");

        var stored = await AllAsync(store);
        stored.Select(d => (d.Subject, Kind(d))).Should().Equal(
            ("a", Pending), ("a", Duplicate), ("b", Pending), ("c", Capped), ("a", Duplicate), ("c", Capped));
        stored[0].Should().Be(first, "the deliveries are read back as the firings returned them");
        stored[1].Should().Be(duplicate);
        stored[3].Should().Be(capped);
    }

    /// <summary>
    /// A Pending firing inside an open rule cooldown opens its own subject cooldown but does not restart the rule
    /// cooldown: the rule cooldown ends at the length after the firing that opened it.
    /// </summary>
    public static async Task APendingFiringInsideAnOpenRuleCooldown_OpensItsSubjectCooldown_ButDoesNotRestartTheRuleCooldownAsync(
        IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var a = await FireAsync(store, lease, "a", cap: 2);
        Kind(a).Should().Be(Pending);
        await SendAsync(store, lease, a.Id);

        await passTime(TimeSpan.FromMinutes(6));
        var b = await FireAsync(store, lease, "b", cap: 2);
        Kind(b).Should().Be(Pending, "the rule cooldown a opened has room for a second");
        await SendAsync(store, lease, b.Id);
        Kind(await FireAsync(store, lease, "c", cap: 2)).Should().Be(Capped, "the rule cooldown is open with two created Pending in it");

        await passTime(TimeSpan.FromMinutes(5));
        Kind(await FireAsync(store, lease, "c", cap: 2)).Should().Be(Pending, "the rule cooldown ended 10 minutes after a: b did not restart it");
        Kind(await FireAsync(store, lease, "b", cap: 2)).Should().Be(Duplicate, "b's own subject cooldown runs 10 minutes from b");
    }

    /// <summary>
    /// A firing every minute for one subject with the first delivery sent at once: the first is Pending, the next nine
    /// are duplicates, and the one 10 minutes after the first is Pending, so a suppressed delivery extends nothing.
    /// </summary>
    public static async Task AFiringEveryMinute_WithTheFirstSentAtOnce_IsPendingOnceEveryCooldown_SoASuppressedOneExtendsNothingAsync(
        IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var cap = new BellhopOptions().NotificationMaxDeliveriesPerCooldown;
        var kinds = new List<string>();
        for (var minute = 0; minute <= 10; minute++)
        {
            var created = await FireAsync(store, lease, "sync-crm", cap);
            kinds.Add(Kind(created));
            if (created.State == NotificationDeliveryState.Pending)
            {
                await SendAsync(store, lease, created.Id);
            }

            await passTime(TimeSpan.FromMinutes(1));
        }

        kinds.Should().Equal([Pending, .. Enumerable.Repeat(Duplicate, 9), Pending]);
        (await AllAsync(store)).Count(d => d.State == NotificationDeliveryState.Sent).Should().Be(2, "one delivery is sent per subject cooldown");
    }

    /// <summary>
    /// A delivery created Pending that is marked Failed closes its subject cooldown but still counts towards its rule
    /// cooldown's cap, and leaves the rule cooldown open: with the cap reached, the next firing for its subject is capped,
    /// not a duplicate, and listed in the digest.
    /// </summary>
    public static async Task AFailedDelivery_StillCountsTowardsTheCap_SoTheNextFiringForItsSubjectIsCappedAndDigested_NotADuplicateAsync(
        IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var a = await FireAsync(store, lease, "a", cap: 2);
        var b = await FireAsync(store, lease, "b", cap: 2);
        await FailAsync(store, lease, a.Id);

        Kind(await FireAsync(store, lease, "c", cap: 2)).Should().Be(Capped, "the failed delivery still counts: two were created Pending in the rule cooldown");
        Kind(await FireAsync(store, lease, "a", cap: 2)).Should().Be(Capped, "a's subject cooldown closed when it failed, and the cap is reached");
        (await DigestsAsync(store, lease)).Should().BeEmpty("a failure does not end the rule cooldown");

        await SendAsync(store, lease, b.Id);
        await passTime(Cooldown);
        var digest = (await DigestsAsync(store, lease)).Should().ContainSingle().Subject;
        ExpectDigest(digest, RuleName, deliveries: 2, subjectCount: 2, "c", "a");
        Kind(await FireAsync(store, lease, "a", cap: 2)).Should().Be(Pending, "a new rule cooldown opens");
    }

    /// <summary>
    /// A delivery created Pending that is marked Failed closes its subject cooldown at once, before its length has
    /// passed: the next firing for the subject is Pending, and opens a new subject cooldown.
    /// </summary>
    public static async Task AFailedOpener_ClosesItsSubjectCooldownAtOnce_SoTheNextFiringForTheSubjectIsPendingAsync(IJobStore store)
    {
        var lease = await TakeAsync(store);
        var cap = new BellhopOptions().NotificationMaxDeliveriesPerCooldown;
        var first = await FireAsync(store, lease, "a", cap);
        Kind(await FireAsync(store, lease, "a", cap)).Should().Be(Duplicate);
        await RejectAsync(store, lease, first.Id, attempts: 4);
        Kind(await FireAsync(store, lease, "a", cap)).Should().Be(Duplicate, "a delivery still being retried keeps its subject cooldown open");

        await FailAsync(store, lease, first.Id);

        var second = await FireAsync(store, lease, "a", cap);
        Kind(second).Should().Be(Pending, "the failed delivery closed its subject cooldown: the failure must not silence the subject");
        Kind(await FireAsync(store, lease, "a", cap)).Should().Be(Duplicate, "the second opened a subject cooldown of its own");
        await SendAsync(store, lease, second.Id);
        Kind(await FireAsync(store, lease, "a", cap)).Should().Be(Duplicate, "a sent delivery keeps its subject cooldown open until its length has passed");
    }

    /// <summary>
    /// Test deliveries and digests open, hold and count towards no cooldown: a test delivery requested while both
    /// cooldowns are open and the cap is reached is created Pending; one with the subject <c>test</c> opens no subject
    /// cooldown; pending ones hold no rule cooldown open past its length; and failed ones close nothing.
    /// </summary>
    public static async Task TestDeliveriesAndDigests_OpenHoldAndCountTowardsNoCooldown_AndTheirFailuresCloseNothingAsync(
        IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        (await store.PublishNotificationRulesAsync(lease.Token, [new(NotificationStoreChecks.Rule(RuleName), NotificationRuleOrigin.Code, false)], Ct))
            .Should().BeTrue();
        var firstTest = (await store.RequestNotificationTestAsync(RuleName, "dash-1", Ct))!;

        var opener = await FireAsync(store, lease, NotificationDelivery.TestSubject, cap: 2);
        Kind(opener).Should().Be(Pending, "a pending test delivery opens no subject cooldown, even for the subject test, and is not counted");
        Kind(await FireAsync(store, lease, NotificationDelivery.TestSubject, cap: 2)).Should().Be(Duplicate);
        var b = await FireAsync(store, lease, "b", cap: 2);
        Kind(b).Should().Be(Pending, "the test delivery is not counted, so b is the second of two");
        Kind(await FireAsync(store, lease, "c", cap: 2)).Should().Be(Capped);

        await SendAsync(store, lease, firstTest.Id);
        var secondTest = await store.RequestNotificationTestAsync(RuleName, "dash-1", Ct);
        secondTest.Should().BeEquivalentTo(
            new { State = NotificationDeliveryState.Pending, IsTest = true, IsCapped = false, Subject = NotificationDelivery.TestSubject },
            "a test requested while both cooldowns are open and the cap is reached is created Pending, outside them");
        secondTest!.Id.Should().BeGreaterThan(firstTest.Id);
        Kind(await FireAsync(store, lease, "d", cap: 2)).Should().Be(Capped, "the test delivery took none of the cap");

        await SendAsync(store, lease, opener.Id);
        await SendAsync(store, lease, b.Id);
        await passTime(Cooldown);
        var firstDigest = (await DigestsAsync(store, lease)).Should().ContainSingle("a pending test delivery holds no rule cooldown open").Subject;
        ExpectDigest(firstDigest, RuleName, deliveries: 2, subjectCount: 2, "c", "d");
        await FailAsync(store, lease, secondTest.Id);

        // Phase two, with the first digest still pending: it is not counted and holds nothing open.
        var c = await FireAsync(store, lease, "c", cap: 2);
        Kind(c).Should().Be(Pending, "a new rule cooldown opened, and c's capped delivery opened no subject cooldown");
        var d = await FireAsync(store, lease, "d", cap: 2);
        Kind(d).Should().Be(Pending, "the pending digest is not counted");
        Kind(await FireAsync(store, lease, "e", cap: 2)).Should().Be(Capped);
        Kind(await FireAsync(store, lease, NotificationDelivery.DigestSubject, cap: 2)).Should().Be(Capped, "a digest opens no subject cooldown for the subject digest");
        await SendAsync(store, lease, c.Id);
        await SendAsync(store, lease, d.Id);
        await passTime(Cooldown);
        var secondDigest = (await DigestsAsync(store, lease)).Should().ContainSingle("a pending digest holds no rule cooldown open").Subject;
        ExpectDigest(secondDigest, RuleName, deliveries: 2, subjectCount: 2, "e", NotificationDelivery.DigestSubject);

        // Phase three: failures of a digest and a test delivery close no subject cooldown and no rule cooldown.
        var thirdTest = (await store.RequestNotificationTestAsync(RuleName, "dash-1", Ct))!;
        var e = await FireAsync(store, lease, "e", cap: 1);
        Kind(e).Should().Be(Pending);
        await FailAsync(store, lease, firstDigest.Id);
        await FailAsync(store, lease, secondDigest.Id);
        await FailAsync(store, lease, thirdTest.Id);
        Kind(await FireAsync(store, lease, "e", cap: 1)).Should().Be(Duplicate, "the failed digests and test delivery closed nothing");
        Kind(await FireAsync(store, lease, "f", cap: 1)).Should().Be(Capped, "the rule cooldown is still open and full");

        var stored = await AllAsync(store);
        stored.Where(x => x.IsTest).Select(x => (x.State, x.IsCapped)).Should().Equal(
            (NotificationDeliveryState.Sent, false), (NotificationDeliveryState.Failed, false), (NotificationDeliveryState.Failed, false));
        stored.Where(x => x.IsDigest).Select(x => x.Id).Should().Equal(firstDigest.Id, secondDigest.Id);
    }

    /// <summary>
    /// A delivery created with CreateNotificationDeliveryAsync is created exactly as given, outside every cooldown: it is
    /// never suppressed by one, opens none, holds none open and takes none of the cap.
    /// </summary>
    public static async Task ADeliveryCreatedAsGiven_IsOutsideEveryCooldown_OpeningHoldingAndCountingTowardsNoneAsync(
        IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var plain = (await store.CreateNotificationDeliveryAsync(lease.Token, Given("a"), Ct))!;
        Kind(plain).Should().Be(Pending);

        var a = await FireAsync(store, lease, "a", cap: 2);
        Kind(a).Should().Be(Pending, "the delivery created as given opened no subject cooldown");
        var inside = (await store.CreateNotificationDeliveryAsync(lease.Token, Given("a"), Ct))!;
        Kind(inside).Should().Be(Pending, "a delivery created as given is not suppressed by a's open subject cooldown");
        var suppressed = (await store.CreateNotificationDeliveryAsync(lease.Token, Given("z", NotificationDeliveryState.Suppressed), Ct))!;
        Kind(suppressed).Should().Be(Duplicate, "it is Suppressed as given, and never capped");
        var b = await FireAsync(store, lease, "b", cap: 2);
        Kind(b).Should().Be(Pending, "the two created as given took none of the cap");
        Kind(await FireAsync(store, lease, "c", cap: 2)).Should().Be(Capped);

        await SendAsync(store, lease, a.Id);
        await SendAsync(store, lease, b.Id);
        await passTime(Cooldown);
        ExpectDigest((await DigestsAsync(store, lease)).Should().ContainSingle("pending deliveries created as given hold no rule cooldown open").Subject, RuleName, 1, 1, "c");
        Kind(await FireAsync(store, lease, "a", cap: 2)).Should().Be(Pending, "nor do they hold a's subject cooldown open");
        (await AllAsync(store)).Where(x => x.Id == plain.Id || x.Id == inside.Id).Should().OnlyContain(x => x.State == NotificationDeliveryState.Pending);

        static NewNotificationDelivery Given(string subject, NotificationDeliveryState state = NotificationDeliveryState.Pending) =>
            new() { Rule = RuleName, Subject = subject, State = state };
    }

    /// <summary>
    /// A firing or digest pass under a token that does not hold the lease, or whose lease expired, returns null and
    /// changes nothing: no delivery, no cooldown opened, no rule cooldown ended.
    /// </summary>
    public static async Task AFiringOrDigestPassUnderATokenThatDoesNotHoldTheLease_ReturnsNull_AndChangesNothingAsync(
        IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var shortLease = TimeSpan.FromMinutes(5);
        var a1 = (await store.TakeNotificationLeaseAsync("a1", shortLease, Ct))!;
        var a = await FireAsync(store, a1, "a", cap: 1);
        Kind(await FireAsync(store, a1, "b", cap: 1)).Should().Be(Capped);
        await SendAsync(store, a1, a.Id);
        var before = Rows(await AllAsync(store));

        const string NotTheHolders = "0000000000000999999";
        (await store.CreateRuleNotificationDeliveryAsync(NotTheHolders, Firing("c", 1), Ct)).Should().BeNull("no take issued that token");
        (await store.CreateNotificationDigestsAsync(NotTheHolders, Ct)).Should().BeNull();

        await passTime(shortLease + TimeSpan.FromSeconds(1));
        (await store.CreateRuleNotificationDeliveryAsync(a1.Token, Firing("c", 1), Ct)).Should().BeNull("a1's lease expired, though nobody took it yet");
        (await store.CreateNotificationDigestsAsync(a1.Token, Ct)).Should().BeNull();
        var a2 = (await store.TakeNotificationLeaseAsync("a2", LongLease, Ct))!;
        (await store.CreateRuleNotificationDeliveryAsync(a1.Token, Firing("d", 1), Ct)).Should().BeNull("a2 holds the lease");
        Rows(await AllAsync(store)).Should().Equal(before, "a refused firing writes no delivery; the store's time moved, so the times are not compared");

        Kind(await FireAsync(store, a2, "c", cap: 1)).Should().Be(Capped, "the refused firing for c opened no subject cooldown and took none of the cap");
        await passTime(Cooldown);
        (await store.CreateNotificationDigestsAsync(a1.Token, Ct)).Should().BeNull("a1 can no longer end a rule cooldown");
        var digest = (await DigestsAsync(store, a2)).Should().ContainSingle("the refused passes ended nothing").Subject;
        ExpectDigest(digest, RuleName, 2, 2, "b", "c");
        digest.Node.Should().Be("a2");
    }

    /// <summary>A firing that is not valid is refused before anything is written, and so is a missing token.</summary>
    public static async Task FiringsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(IJobStore store)
    {
        var lease = await TakeAsync(store);
        var valid = Firing("a", 1);

        await Refused<ArgumentNullException>(null!, "no firing");
        await Refused<ArgumentNullException>(valid with { Rule = null! }, "no rule");
        await Refused<ArgumentNullException>(valid with { Subject = null! }, "no subject");
        await Refused<ArgumentException>(valid with { Rule = "" }, "an empty rule");
        await Refused<ArgumentException>(valid with { Rule = "  " }, "a blank rule");
        await Refused<ArgumentException>(valid with { Subject = "\t" }, "a blank subject");
        await Refused<ArgumentException>(valid with { Rule = new string('r', NewNotificationDelivery.MaxTextLength + 1) }, "an over-long rule");
        await Refused<ArgumentException>(valid with { Subject = new string('s', NewNotificationDelivery.MaxTextLength + 1) }, "an over-long subject");
        await Refused<ArgumentException>(valid with { Subject = "job\0" + "1" }, "a subject with a NUL");
        await Refused<ArgumentException>(valid with { Subject = "job" + (char)0xD800 }, "a subject with a lone surrogate");
        await Refused<ArgumentException>(valid with { Cooldown = TimeSpan.Zero }, "a cooldown of zero");
        await Refused<ArgumentException>(valid with { Cooldown = TimeSpan.FromTicks(-1) }, "a negative cooldown");
        await Refused<ArgumentException>(valid with { Cooldown = NotificationRule.MaxDuration + TimeSpan.FromTicks(1) }, "a cooldown over the longest");
        await Refused<ArgumentException>(valid with { Cooldown = TimeSpan.MaxValue }, "the longest TimeSpan");
        await Refused<ArgumentException>(valid with { MaxDeliveriesPerCooldown = 0 }, "a cap of 0");
        await Refused<ArgumentException>(valid with { MaxDeliveriesPerCooldown = -1 }, "a negative cap");
        await FluentActions.Awaiting(() => store.CreateRuleNotificationDeliveryAsync(null!, valid, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.CreateNotificationDigestsAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        using (var cancelled = new CancellationTokenSource())
        {
            await cancelled.CancelAsync();
            await FluentActions.Awaiting(() => store.CreateRuleNotificationDeliveryAsync(lease.Token, valid, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
            await FluentActions.Awaiting(() => store.CreateNotificationDigestsAsync(lease.Token, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        }

        (await AllAsync(store)).Should().BeEmpty("a refused firing writes nothing");
        Kind(await FireAsync(store, lease, "a", cap: 1)).Should().Be(Pending, "no refused firing opened a cooldown");

        var longest = valid with { Rule = new string('r', NewNotificationDelivery.MaxTextLength), Subject = new string('s', NewNotificationDelivery.MaxTextLength), Cooldown = NotificationRule.MaxDuration };
        Kind((await store.CreateRuleNotificationDeliveryAsync(lease.Token, longest, Ct))!).Should().Be(Pending, "the longest rule, subject and cooldown are kept");
        Kind((await store.CreateRuleNotificationDeliveryAsync(lease.Token, longest, Ct))!).Should().Be(Duplicate);
        Kind((await store.CreateRuleNotificationDeliveryAsync(lease.Token, Firing("tiny", 1, "tiny-rule", TimeSpan.FromTicks(TimeSpan.TicksPerMicrosecond)), Ct))!)
            .Should().Be(Pending, "a cooldown of one microsecond is valid");

        async Task Refused<T>(NotificationFiring firing, string because)
            where T : Exception =>
            await FluentActions.Awaiting(() => store.CreateRuleNotificationDeliveryAsync(lease.Token, firing, Ct)).Should().ThrowAsync<T>("{0} is not valid", because);
    }

    /// <summary>
    /// One rule fires for many subjects within one rule cooldown: the first <paramref name="cap"/> are Pending, the rest
    /// capped; at most the cap are sent; and when the rule cooldown ends one digest names the capped ones, in order.
    /// </summary>
    public static async Task ARuleFiringForManySubjects_CreatesTheCapPending_AndTheRestCapped_ThenOneDigestOfThemAsync(
        IJobStore store, Func<TimeSpan, Task> passTime, int cap, int subjects)
    {
        var lease = await TakeAsync(store);
        var created = new List<NotificationDelivery>();
        for (var s = 1; s <= subjects; s++)
        {
            created.Add(await FireAsync(store, lease, $"s{s}", cap));
        }

        created.Select(Kind).Should().Equal([.. Enumerable.Repeat(Pending, cap), .. Enumerable.Repeat(Capped, subjects - cap)]);
        foreach (var pending in created.Where(d => d.State == NotificationDeliveryState.Pending))
        {
            await SendAsync(store, lease, pending.Id);
        }

        (await AllAsync(store)).Count(d => d.State == NotificationDeliveryState.Sent).Should().Be(cap, "no more than the cap are sent in the rule cooldown");
        await passTime(Cooldown);
        var digest = (await DigestsAsync(store, lease)).Should().ContainSingle("a flood gives the cap's messages and one digest, never silence").Subject;
        var capped = Enumerable.Range(cap + 1, subjects - cap).Select(s => $"s{s}").ToArray();
        ExpectDigest(digest, RuleName, capped.Length, capped.Length, [.. capped.Take(NotificationDigest.MaxSubjects)]);
    }

    /// <summary>
    /// The cap counts the rule cooldown, the rule's own period, not a subject cooldown: subjects whose cooldowns opened
    /// at different moments share one count, and the count starts again only when the rule cooldown ends.
    /// </summary>
    public static async Task TheCap_CountsPerRuleCooldown_NotPerSubjectCooldownAsync(IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var a = await FireAsync(store, lease, "a", cap: 2);
        await SendAsync(store, lease, a.Id);
        await passTime(TimeSpan.FromMinutes(4));
        var b = await FireAsync(store, lease, "b", cap: 2);
        Kind(b).Should().Be(Pending);
        await SendAsync(store, lease, b.Id);
        await passTime(TimeSpan.FromMinutes(4));
        Kind(await FireAsync(store, lease, "c", cap: 2)).Should().Be(Capped, "a and b, opened 4 minutes apart, both count in the rule cooldown a opened");

        await passTime(TimeSpan.FromMinutes(3));
        Kind(await FireAsync(store, lease, "c", cap: 2)).Should().Be(Pending, "the rule cooldown ended 10 minutes after a, and a new one opens");
        Kind(await FireAsync(store, lease, "b", cap: 2)).Should().Be(Duplicate, "b's subject cooldown, opened 4 minutes later, is still open");
        Kind(await FireAsync(store, lease, "d", cap: 2)).Should().Be(Pending, "the new rule cooldown counts c only");
        Kind(await FireAsync(store, lease, "e", cap: 2)).Should().Be(Capped);
    }

    /// <summary>
    /// Two rules have cooldowns and caps of their own, and rules and subjects compare ordinally: a subject differing only
    /// in case is another subject, and a rule differing only in case another rule. Their digests come in the order their
    /// rule cooldowns opened.
    /// </summary>
    public static async Task TwoRules_HaveCooldownsAndCapsOfTheirOwn_AndRulesAndSubjectsCompareOrdinallyAsync(
        IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var kinds = new List<string>
        {
            Kind(await FireAsync(store, lease, "a", 2, "second")),
            Kind(await FireAsync(store, lease, "a", 2, "first")),
            Kind(await FireAsync(store, lease, "A", 2, "first")),
            Kind(await FireAsync(store, lease, "a", 2, "First")),
            Kind(await FireAsync(store, lease, "b", 2, "first")),
            Kind(await FireAsync(store, lease, "b", 2, "second")),
            Kind(await FireAsync(store, lease, "c", 2, "second")),
            Kind(await FireAsync(store, lease, "A", 2, "first")),
            Kind(await FireAsync(store, lease, "a", 2, "second")),
        };

        kinds.Should().Equal(Pending, Pending, Pending, Pending, Capped, Pending, Capped, Duplicate, Duplicate);
        foreach (var pending in (await AllAsync(store)).Where(d => d.State == NotificationDeliveryState.Pending))
        {
            await SendAsync(store, lease, pending.Id);
        }

        await passTime(Cooldown);
        var digests = await DigestsAsync(store, lease);
        digests.Select(d => d.Rule).Should().Equal(["second", "first"], "one digest per rule whose cap suppressed, in the order the rule cooldowns opened; First capped nothing");
        ExpectDigest(digests[0], "second", 1, 1, "c");
        ExpectDigest(digests[1], "first", 1, 1, "b");
    }

    /// <summary>
    /// The previous rule cooldown's digest, created and sent within the next rule cooldown, takes none of its cap.
    /// </summary>
    public static async Task ThePreviousRuleCooldownsDigest_SentWithinTheNextRuleCooldown_IsNotCountedAsync(IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        await SendAsync(store, lease, (await FireAsync(store, lease, "a", cap: 2)).Id);
        await SendAsync(store, lease, (await FireAsync(store, lease, "b", cap: 2)).Id);
        Kind(await FireAsync(store, lease, "c", cap: 2)).Should().Be(Capped);
        await passTime(Cooldown);

        Kind(await FireAsync(store, lease, "x", cap: 2)).Should().Be(Pending, "the ended rule cooldown no longer counts, though its digest is not yet created");
        var digest = (await DigestsAsync(store, lease)).Should().ContainSingle().Subject;
        ExpectDigest(digest, RuleName, 1, 1, "c");
        await SendAsync(store, lease, digest.Id);

        Kind(await FireAsync(store, lease, "y", cap: 2)).Should().Be(Pending, "the digest is never counted: x is the only one created Pending in this rule cooldown");
        Kind(await FireAsync(store, lease, "z", cap: 2)).Should().Be(Capped);
    }

    /// <summary>
    /// A delivery created Pending that keeps being retried past the cooldown's length holds its subject cooldown and its
    /// rule cooldown open: its subject's firings are duplicates, other subjects are capped and no digest is created. Once
    /// it is sent, both end.
    /// </summary>
    public static async Task APendingOpener_KeepsBothCooldownsOpenPastTheirLength_AndOnceItIsSentBothEndAsync(IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var a = await FireAsync(store, lease, "a", cap: 1);
        Kind(await FireAsync(store, lease, "b", cap: 1)).Should().Be(Capped);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await RejectAsync(store, lease, a.Id, attempt);
            await passTime(TimeSpan.FromMinutes(8));
        }

        Kind(await FireAsync(store, lease, "a", cap: 1)).Should().Be(Duplicate, "24 minutes on, a is still pending, so its subject cooldown is open");
        Kind(await FireAsync(store, lease, "c", cap: 1)).Should().Be(Capped, "and so is its rule cooldown");
        (await DigestsAsync(store, lease)).Should().BeEmpty("no digest while a delivery created in the rule cooldown is pending");

        await SendAsync(store, lease, a.Id);
        var digest = (await DigestsAsync(store, lease)).Should().ContainSingle("the rule cooldown ended when a was sent").Subject;
        ExpectDigest(digest, RuleName, 2, 2, "b", "c");
        Kind(await FireAsync(store, lease, "a", cap: 1)).Should().Be(Pending, "a's subject cooldown ended when it was sent, its length long passed");
    }

    /// <summary>
    /// A delivery created Pending that fails after the cooldown's length closes its subject cooldown at once; the rule
    /// cooldown ends once no other delivery created in it is pending.
    /// </summary>
    public static async Task AFailedOpenerInstead_ClosesItsSubjectCooldown_AndTheRuleCooldownEndsOnceNothingCreatedInItIsPendingAsync(
        IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var a = await FireAsync(store, lease, "a", cap: 3);
        var b = await FireAsync(store, lease, "b", cap: 3);
        await passTime(TimeSpan.FromMinutes(5));
        await FailAsync(store, lease, a.Id);

        var again = await FireAsync(store, lease, "a", cap: 3);
        Kind(again).Should().Be(Pending, "a's failure closed its subject cooldown before its length had passed");
        Kind(await FireAsync(store, lease, "c", cap: 3)).Should().Be(Capped, "the failed a, b and the new a fill the rule cooldown, which the failure did not close");

        await passTime(TimeSpan.FromMinutes(10));
        (await DigestsAsync(store, lease)).Should().BeEmpty("b and the second a, created in the rule cooldown, are pending");
        await FailAsync(store, lease, b.Id);
        (await DigestsAsync(store, lease)).Should().BeEmpty("the second a is still pending");
        await FailAsync(store, lease, again.Id);
        var digest = (await DigestsAsync(store, lease)).Should().ContainSingle("its length has passed and nothing created in it is pending").Subject;
        ExpectDigest(digest, RuleName, 1, 1, "c");
    }

    /// <summary>
    /// The digest is created only once the rule cooldown has ended, and only once: a pending delivery delays it, a second
    /// pass creates none, a subject capped twice is two deliveries of one subject, and the digest is a Pending delivery
    /// due at once that is updated like any other.
    /// </summary>
    public static async Task ADigest_IsCreatedOnceWhenTheRuleCooldownEnds_SayingHowManyAndForWhichSubjects_AndIsSentLikeAnyDeliveryAsync(
        IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var cap = new BellhopOptions().NotificationMaxDeliveriesPerCooldown;
        var created = new List<NotificationDelivery>();
        foreach (var subject in Enumerable.Range(1, 15).Select(s => $"s{s}").Append("s12"))
        {
            created.Add(await FireAsync(store, lease, subject, cap));
        }

        created.Count(d => d.IsCapped).Should().Be(6);
        (await DigestsAsync(store, lease)).Should().BeEmpty("the rule cooldown is open");
        foreach (var pending in created.Where(d => d.State == NotificationDeliveryState.Pending).Skip(1))
        {
            await SendAsync(store, lease, pending.Id);
        }

        await passTime(Cooldown);
        (await DigestsAsync(store, lease)).Should().BeEmpty("s1, created in the rule cooldown, is still pending");
        await SendAsync(store, lease, created[0].Id);
        var before = await AllAsync(store);

        var digest = (await DigestsAsync(store, lease)).Should().ContainSingle().Subject;

        digest.Should().BeEquivalentTo(new
        {
            Rule = RuleName,
            Subject = NotificationDelivery.DigestSubject,
            State = NotificationDeliveryState.Pending,
            IsDigest = true,
            IsTest = false,
            IsCapped = false,
            Attempts = 0,
            Node = "a1",
            LastError = (string?)null,
        });
        (digest.UpdatedAt, digest.NextAttemptAt).Should().Be((digest.CreatedAt, digest.CreatedAt), "a digest is due at once");
        ExpectDigest(digest, RuleName, deliveries: 6, subjectCount: 5, "s11", "s12", "s13", "s14", "s15");
        digest.Id.Should().BeGreaterThan(before.Max(d => d.Id));
        (await AllAsync(store)).Should().Equal([.. before, digest], "the pass wrote the digest and nothing else, read back as returned");
        (await DigestsAsync(store, lease)).Should().BeEmpty("a rule cooldown gets one digest");
        (await store.GetDueNotificationDeliveriesAsync(10, Ct)).Should().Equal([digest], "the digest is due like any pending delivery");

        var retried = (await store.UpdateNotificationDeliveryAsync(
            lease.Token, new() { Id = digest.Id, State = NotificationDeliveryState.Pending, Attempts = 1, LastError = "The channel answered 503.", RetryAfter = TimeSpan.FromSeconds(10) }, Ct))!;
        retried.Should().BeEquivalentTo(digest with { Attempts = 1, LastError = "The channel answered 503." }, o => o.Excluding(d => d.UpdatedAt).Excluding(d => d.NextAttemptAt));
        var sent = await SendAsync(store, lease, digest.Id);
        (sent.State, sent.IsDigest, sent.Digest).Should().Be((NotificationDeliveryState.Sent, true, digest.Digest), "the update keeps what the digest says");
        await passTime(Cooldown);
        (await DigestsAsync(store, lease)).Should().BeEmpty("nothing was capped since");
    }

    /// <summary>A rule cooldown in which nothing was suppressed, or only duplicates, ends without a digest.</summary>
    public static async Task ARuleCooldownWithNothingCapped_EndsWithoutADigest_EvenWithDuplicatesAsync(IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var a = await FireAsync(store, lease, "a", cap: 1);
        await SendAsync(store, lease, a.Id);
        await passTime(Cooldown);
        (await DigestsAsync(store, lease)).Should().BeEmpty("nothing was suppressed");

        var b = await FireAsync(store, lease, "b", cap: 1);
        Kind(await FireAsync(store, lease, "b", cap: 1)).Should().Be(Duplicate);
        Kind(await FireAsync(store, lease, "b", cap: 1)).Should().Be(Duplicate, "the cap is reached too, but a duplicate is never capped");
        await SendAsync(store, lease, b.Id);
        await passTime(Cooldown);
        (await DigestsAsync(store, lease)).Should().BeEmpty("only duplicates were suppressed");
        (await AllAsync(store)).Should().NotContain(d => d.IsDigest);

        Kind(await FireAsync(store, lease, "b", cap: 1)).Should().Be(Pending, "the rule cooldown ended though it had no digest");
    }

    /// <summary>
    /// More than <see cref="NotificationDigest.MaxSubjects"/> distinct subjects capped: the digest lists the first of
    /// them, in the order each was first capped, and counts them all.
    /// </summary>
    public static async Task ADigestOfMoreSubjectsThanItLists_ListsTheFirstInOrder_AndCountsThemAllAsync(IJobStore store, Func<TimeSpan, Task> passTime)
    {
        var lease = await TakeAsync(store);
        var opener = await FireAsync(store, lease, "opener", cap: 1);
        var subjects = Enumerable.Range(0, NotificationDigest.MaxSubjects + 30).Select(i => $"job-{(i * 37) % 1000:D3}").ToList();
        foreach (var subject in subjects.Concat(subjects.Take(5)))
        {
            Kind(await FireAsync(store, lease, subject, cap: 1)).Should().Be(Capped);
        }

        await SendAsync(store, lease, opener.Id);
        await passTime(Cooldown);
        var digest = (await DigestsAsync(store, lease)).Should().ContainSingle().Subject;

        digest.Digest!.SuppressedDeliveries.Should().Be(subjects.Count + 5);
        digest.Digest.SuppressedSubjects.Should().Be(subjects.Count);
        digest.Digest.Subjects.Should().Equal(subjects.Take(NotificationDigest.MaxSubjects), "the first 100 distinct subjects, in the order each was first capped, not sorted");
        (await AllAsync(store)).Single(d => d.IsDigest).Digest.Should().Be(digest.Digest);
    }

    /// <summary>
    /// The lease moves from a1 to a2, by release or by expiry, inside open cooldowns: a2's firings see them, the cap's
    /// count is not reset, a1's stale token writes nothing, and a2 creates the digest when the rule cooldown ends.
    /// </summary>
    public static async Task ALeaseHandoverInsideOpenCooldowns_KeepsThem_SoTheNewHoldersFiringsAreSuppressed_AndTheCountIsNotResetAsync(
        IJobStore store, Func<TimeSpan, Task> passTime, bool expire)
    {
        var lease = TimeSpan.FromMinutes(2);
        var a1 = (await store.TakeNotificationLeaseAsync("a1", lease, Ct))!;
        var a = await FireAsync(store, a1, "a", cap: 2);
        await SendAsync(store, a1, a.Id);
        var b = await FireAsync(store, a1, "b", cap: 2);
        Kind(await FireAsync(store, a1, "c", cap: 2)).Should().Be(Capped);

        if (expire)
        {
            await passTime(lease + TimeSpan.FromSeconds(1));
        }
        else
        {
            (await store.ReleaseNotificationLeaseAsync(a1.Token, Ct)).Should().BeTrue();
        }

        var a2 = (await store.TakeNotificationLeaseAsync("a2", LongLease, Ct))!;
        var aAgain = await FireAsync(store, a2, "a", cap: 2);
        aAgain.Should().BeEquivalentTo(new { State = NotificationDeliveryState.Suppressed, IsCapped = false, Node = "a2" }, "a's subject cooldown, opened under a1, is still open");
        Kind(await FireAsync(store, a2, "b", cap: 2)).Should().Be(Duplicate, "b is still pending");
        Kind(await FireAsync(store, a2, "d", cap: 2)).Should().Be(Capped, "the count of the rule cooldown a1 opened was not reset");
        var before = await AllAsync(store);

        (await store.CreateRuleNotificationDeliveryAsync(a1.Token, Firing("e", 2), Ct)).Should().BeNull("a1 no longer holds the lease");
        (await store.CreateNotificationDigestsAsync(a1.Token, Ct)).Should().BeNull();
        (await store.UpdateNotificationDeliveryAsync(a1.Token, new() { Id = b.Id, State = NotificationDeliveryState.Sent, Attempts = 1 }, Ct)).Should().BeNull();
        (await AllAsync(store)).Should().Equal(before, "a1's stale token writes nothing");

        await SendAsync(store, a2, b.Id);
        await passTime(Cooldown);
        (await store.CreateNotificationDigestsAsync(a1.Token, Ct)).Should().BeNull();
        var digest = (await DigestsAsync(store, a2)).Should().ContainSingle().Subject;
        ExpectDigest(digest, RuleName, 2, 2, "c", "d");
        digest.Node.Should().Be("a2");
    }

    /// <summary>
    /// Two firings at once for one rule and subject, round after round, spread over the given stores: exactly one is
    /// Pending and the other a duplicate.
    /// </summary>
    public static async Task TwoFiringsAtOnceForOneRuleAndSubject_GiveOnePendingAndOneDuplicateAsync(IReadOnlyList<IJobStore> stores, int rounds)
    {
        var lease = await TakeAsync(stores[0]);
        for (var round = 0; round < rounds; round++)
        {
            var subject = $"job-{round}";
            var created = await AtOnceAsync(2, n => stores[(round + n) % stores.Count].CreateRuleNotificationDeliveryAsync(lease.Token, Firing(subject, 1000), Ct));

            created.Select(d => Kind(d!)).Should().BeEquivalentTo([Pending, Duplicate], "round {0}: the two firings took turns", round);
        }

        var stored = await AllAsync(stores[0]);
        stored.Should().HaveCount(2 * rounds);
        stored.GroupBy(d => d.Subject).Should().OnlyContain(g => g.Count(d => d.State == NotificationDeliveryState.Pending) == 1);
    }

    /// <summary>
    /// More firings at once than the cap leaves room for, each for a subject of its own, round after round on a rule of
    /// the round's own: exactly the cap are Pending, the rest capped.
    /// </summary>
    public static async Task MoreFiringsAtOnceThanTheCap_ForDifferentSubjects_GiveExactlyTheCapPendingAsync(IReadOnlyList<IJobStore> stores, int rounds)
    {
        var lease = await TakeAsync(stores[0]);
        for (var round = 0; round < rounds; round++)
        {
            var cap = 1 + (round % 5);
            var firings = round % 2 == 0 ? cap + 1 : 2 * cap + 1;
            var rule = $"rule-{round}";
            var created = await AtOnceAsync(firings, n => stores[n % stores.Count].CreateRuleNotificationDeliveryAsync(lease.Token, Firing($"job-{n}", cap, rule), Ct));

            created.Count(d => Kind(d!) == Pending).Should().Be(cap, "round {0}: {1} firings at once against a cap of {2}", round, firings, cap);
            created.Count(d => Kind(d!) == Capped).Should().Be(firings - cap, "round {0}", round);
        }
    }

    /// <summary>
    /// Digest passes at once with firings, on rules whose cooldowns ended with deliveries capped: each rule cooldown gets
    /// exactly one digest across every pass, and each new rule cooldown takes exactly the cap.
    /// </summary>
    public static async Task DigestPassesAtOnceWithFirings_CreateEachRuleCooldownsDigestOnceAsync(
        IReadOnlyList<IJobStore> stores, Func<TimeSpan, Task> passTime, int rounds)
    {
        var lease = await TakeAsync(stores[0]);
        const int Rules = 4;
        for (var round = 0; round < rounds; round++)
        {
            var rules = Enumerable.Range(0, Rules).Select(r => $"round-{round}-rule-{r}").ToList();
            foreach (var rule in rules)
            {
                await SendAsync(stores[0], lease, (await FireAsync(stores[0], lease, "a", 1, rule)).Id);
                Kind(await FireAsync(stores[0], lease, "b", 1, rule)).Should().Be(Capped);
            }

            await passTime(Cooldown);
            var calls = await AtOnceAsync(
                (Rules * 3) + 3,
                async n => n < Rules * 3
                    ? (Fired: await stores[n % stores.Count].CreateRuleNotificationDeliveryAsync(lease.Token, Firing($"c{n / Rules}", 1, rules[n % Rules]), Ct), Digests: (IReadOnlyList<NotificationDelivery>?)null)
                    : (Fired: null, Digests: await stores[n % stores.Count].CreateNotificationDigestsAsync(lease.Token, Ct)));

            var digests = calls.SelectMany(c => c.Digests ?? []).ToList();
            digests.Select(d => d.Rule).Should().BeEquivalentTo(rules, "round {0}: every pass at once created each ended rule cooldown's digest once", round);
            digests.Should().OnlyContain(d => d.Digest!.Subjects.Count == 1 && d.Digest.Subjects[0] == "b");
            foreach (var rule in rules)
            {
                calls.Where(c => c.Fired?.Rule == rule).Select(c => Kind(c.Fired!)).Should().BeEquivalentTo(
                    [Pending, Capped, Capped], "round {0}: the firings for {1} opened one new rule cooldown with a cap of 1", round, rule);
            }

            foreach (var pending in calls.Select(c => c.Fired).Where(d => d?.State == NotificationDeliveryState.Pending))
            {
                await SendAsync(stores[0], lease, pending!.Id);
            }

            await passTime(Cooldown);
            var next = await DigestsAsync(stores[0], lease);
            next.Select(d => d.Rule).Should().BeEquivalentTo(rules, "round {0}: the new rule cooldowns ended with their own digests", round);
            next.Should().OnlyContain(d => d.Digest!.SuppressedDeliveries == 2);
            (await AllAsync(stores[0])).Where(d => d.IsDigest && rules.Contains(d.Rule)).Should().HaveCount(2 * Rules, "round {0}", round);
        }
    }

    public static void ExpectDigest(NotificationDelivery digest, string rule, int deliveries, int subjectCount, params string[] subjects)
    {
        (digest.Rule, digest.Subject, digest.IsDigest, digest.IsTest, digest.IsCapped).Should().Be((rule, NotificationDelivery.DigestSubject, true, false, false));
        digest.Digest.Should().NotBeNull("a digest made by a digest pass says what was capped");
        (digest.Digest!.SuppressedDeliveries, digest.Digest.SuppressedSubjects).Should().Be((deliveries, subjectCount));
        digest.Digest.Subjects.Should().Equal(subjects);
    }

    public static async Task<NotificationLease> TakeAsync(IJobStore store) => (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;

    public static async Task<NotificationDelivery> FireAsync(IJobStore store, NotificationLease lease, string subject, int cap, string rule = RuleName)
    {
        var created = await store.CreateRuleNotificationDeliveryAsync(lease.Token, Firing(subject, cap, rule), Ct);
        created.Should().NotBeNull("{0} holds the lease", lease.Node);
        (created!.Rule, created.Subject, created.IsTest, created.IsDigest, created.Attempts).Should().Be((rule, subject, false, false, 0));
        return created;
    }

    public static async Task<IReadOnlyList<NotificationDelivery>> DigestsAsync(IJobStore store, NotificationLease lease)
    {
        var digests = await store.CreateNotificationDigestsAsync(lease.Token, Ct);
        digests.Should().NotBeNull("{0} holds the lease", lease.Node);
        return digests!;
    }

    public static Task<NotificationDelivery> SendAsync(IJobStore store, NotificationLease lease, long id) =>
        WriteAsync(store, lease, new() { Id = id, State = NotificationDeliveryState.Sent, Attempts = 1 });

    public static Task<NotificationDelivery> RejectAsync(IJobStore store, NotificationLease lease, long id, int attempts) =>
        WriteAsync(store, lease, new() { Id = id, State = NotificationDeliveryState.Pending, Attempts = attempts, LastError = "The channel answered 503." });

    public static Task<NotificationDelivery> FailAsync(IJobStore store, NotificationLease lease, long id) =>
        WriteAsync(store, lease, new() { Id = id, State = NotificationDeliveryState.Failed, Attempts = 5, LastError = "The channel answered 503." });

    private static List<(long Id, string Subject, NotificationDeliveryState State, bool IsCapped, int Attempts, string Node)> Rows(IEnumerable<NotificationDelivery> deliveries) =>
        [.. deliveries.Select(d => (d.Id, d.Subject, d.State, d.IsCapped, d.Attempts, d.Node))];

    public static async Task<IReadOnlyList<NotificationDelivery>> AllAsync(IJobStore store) => await store.GetNotificationDeliveriesAsync(0, 100_000, Ct);

    private static async Task<NotificationDelivery> WriteAsync(IJobStore store, NotificationLease lease, NotificationDeliveryUpdate update)
    {
        var written = await store.UpdateNotificationDeliveryAsync(lease.Token, update, Ct);
        written.Should().NotBeNull("delivery {0} is pending and {1} holds the lease", update.Id, lease.Node);
        return written!;
    }

    /// <summary>Starts the calls together behind one gate, each on a thread of its own, and returns their results.</summary>
    private static async Task<T[]> AtOnceAsync<T>(int count, Func<int, Task<T>> call)
    {
        using var go = new ManualResetEventSlim();
        var calls = Enumerable.Range(0, count)
            .Select(n => Task.Run(
                async () =>
                {
                    go.Wait(Ct);
                    return await call(n);
                },
                Ct))
            .ToList();
        go.Set();
        return await Task.WhenAll(calls);
    }
}
