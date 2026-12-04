using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Bellhop.Notifications;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The notification lease, the rules published under it and the lease-checked delivery writes, checked the same way on
/// every store: each store's tests call these with an empty store of its own, a lease short enough to wait out, and how
/// to let that much of the store's time pass.
/// </summary>
/// <remarks>
/// The store's time is the authority: the checks never compare it with a node's clock. A store whose clock is a
/// database's may step back a little between statements, so no check compares store times read by two statements
/// except where one statement decided between them, or on frozen time. A store may pass time by moving its stored
/// times back, so no check compares a time read before a pass of time with one read after it.
/// </remarks>
internal static class NotificationStoreChecks
{
    private static readonly TimeSpan LongLease = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static NotificationRule Rule(string name, NotificationTrigger trigger = NotificationTrigger.DeadLettered) => trigger switch
    {
        NotificationTrigger.RepeatedFailures => new() { Name = name, Trigger = trigger, Channel = "ops", Threshold = 3 },
        NotificationTrigger.FailureRate => new() { Name = name, Trigger = trigger, Channel = "ops", Threshold = 0.25, Window = TimeSpan.FromMinutes(15) },
        NotificationTrigger.QueueDepth => new() { Name = name, Trigger = trigger, Channel = "ops", Threshold = 1000 },
        NotificationTrigger.RecurringLate => new() { Name = name, Trigger = trigger, Channel = "ops", Tolerance = TimeSpan.Zero },
        NotificationTrigger.ThrottleStarved => new() { Name = name, Trigger = trigger, Channel = "ops", Tolerance = TimeSpan.FromMinutes(5) },
        _ => new() { Name = name, Trigger = trigger, Channel = "ops" },
    };

    public static NewNotificationDelivery Delivery(string subject = "job-1", NotificationDeliveryState state = NotificationDeliveryState.Pending) =>
        new() { Rule = "dead-letters", Subject = subject, State = state };

    /// <summary>
    /// A free lease is taken by one node until it expires, then another takes it with a new token, stamped from the store's
    /// time of the take. It reads the store's time and then takes the lease in separate calls, so a store whose clock can
    /// step back between two calls runs it on frozen time.
    /// </summary>
    public static async Task AFreeLease_IsTakenByOneNode_UntilItExpires_ThenAnotherTakesItWithANewTokenAsync(
        IJobStore store, TimeSpan shortLease, TimeSpan clockStepBack, Func<TimeSpan, Task> letPass)
    {
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull("no node has taken the lease yet");

        var a1 = await store.TakeNotificationLeaseAsync("a1", shortLease, Ct);
        a1.Should().NotBeNull();
        a1!.Node.Should().Be("a1");
        (await store.TakeNotificationLeaseAsync("a2", shortLease, Ct)).Should().BeNull("a1's lease is unexpired");
        (await store.TakeNotificationLeaseAsync("a1", shortLease, Ct)).Should().BeNull("a holder renews; it does not take again");
        (await store.GetNotificationLeaseAsync(Ct)).Should().Be(a1);

        // ClockStepBack more, so a take stamped from a1's expiry stays before the earliest the take's time can be.
        await letPass(shortLease + clockStepBack);

        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull("the lease expired");
        var now = await store.GetUtcNowAsync(Ct);
        var a2 = await store.TakeNotificationLeaseAsync("a2", LongLease, Ct);
        a2.Should().NotBeNull("an expired lease is free");
        a2!.Token.Should().NotBe(a1.Token, "every take has a token of its own");
        (a2.ExpiresAt - LongLease).Should().BeOnOrAfter(now - clockStepBack, "the take is stamped from the store's time of the take, which is past a1's expiry");
        (await store.GetNotificationLeaseAsync(Ct))!.Node.Should().Be("a2");
    }

    public static async Task ARenewal_ExtendsTheHoldersLease_AndIsRefusedForAnyOtherOrExpiredTokenAsync(
        IJobStore store, TimeSpan shortLease, Func<TimeSpan, Task> letPass)
    {
        var lease = (await store.TakeNotificationLeaseAsync("a1", shortLease, Ct))!;

        var renewed = await store.RenewNotificationLeaseAsync(lease.Token, LongLease, Ct);
        renewed.Should().NotBeNull();
        renewed!.Value.Should().BeAfter(lease.ExpiresAt);
        (await store.GetNotificationLeaseAsync(Ct))!.ExpiresAt.Should().Be(renewed.Value);
        (await store.RenewNotificationLeaseAsync(lease.Token, shortLease, Ct)).Should().Be(renewed, "a renewal never shortens the lease");
        (await store.RenewNotificationLeaseAsync("0000000000000999999", LongLease, Ct)).Should().BeNull("no take issued that token");

        (await store.ReleaseNotificationLeaseAsync(lease.Token, Ct)).Should().BeTrue();
        var second = (await store.TakeNotificationLeaseAsync("a1", shortLease, Ct))!;
        await letPass(shortLease);

        (await store.RenewNotificationLeaseAsync(second.Token, LongLease, Ct)).Should().BeNull(
            "an expired lease is not renewed, even while no other node took it");
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull();
    }

    public static async Task AReleasedLease_IsFreeAtOnce_AndOnlyItsHolderCanReleaseItAsync(IJobStore store)
    {
        var a1 = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;

        (await store.ReleaseNotificationLeaseAsync("0000000000000999999", Ct)).Should().BeFalse();
        (await store.GetNotificationLeaseAsync(Ct)).Should().Be(a1, "a release under another token changes nothing");
        (await store.ReleaseNotificationLeaseAsync(a1.Token, Ct)).Should().BeTrue();
        (await store.ReleaseNotificationLeaseAsync(a1.Token, Ct)).Should().BeFalse("it is released once");
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull();

        var a2 = await store.TakeNotificationLeaseAsync("a2", LongLease, Ct);
        a2.Should().NotBeNull("a released lease can be taken at once, without waiting for it to expire");
        (await store.RenewNotificationLeaseAsync(a1.Token, LongLease, Ct)).Should().BeNull("the released take holds nothing");
    }

    /// <summary>Given a1 holds the lease, a write under any other token fails and the store is unchanged.</summary>
    public static async Task AWriteUnderTheHoldersToken_Lands_AndAnyOtherTokensWriteChangesNothingAsync(IJobStore store)
    {
        var a1 = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        var created = await store.CreateNotificationDeliveryAsync(a1.Token, Delivery(), Ct);
        created.Should().NotBeNull();
        created!.Should().BeEquivalentTo(
            new { Rule = "dead-letters", Subject = "job-1", State = NotificationDeliveryState.Pending, IsTest = false, IsDigest = false, Attempts = 0, Node = "a1" });
        created.UpdatedAt.Should().Be(created.CreatedAt);
        (await store.PublishNotificationRulesAsync(a1.Token, [Published(Rule("dead-letters"))], Ct)).Should().BeTrue();
        var before = await SnapshotAsync(store);

        const string NotTheHolders = "0000000000000999999";
        (await store.CreateNotificationDeliveryAsync(NotTheHolders, Delivery("job-2"), Ct)).Should().BeNull();
        (await store.UpdateNotificationDeliveryAsync(NotTheHolders, new() { Id = created.Id, State = NotificationDeliveryState.Sent, Attempts = 1 }, Ct)).Should().BeNull();
        (await store.PublishNotificationRulesAsync(NotTheHolders, [], Ct)).Should().BeFalse();

        (await SnapshotAsync(store)).Should().BeEquivalentTo(before, "a write the lease does not cover changes nothing");
    }

    /// <summary>
    /// A holder whose lease expired during a pause and was taken by another node lands a write it prepared before the
    /// pause: it fails, and so does every later one under its old token.
    /// </summary>
    public static async Task AStaleHoldersPreparedWrites_FailOnceAnotherNodeTookTheExpiredLeaseAsync(
        IJobStore store, TimeSpan shortLease, Func<TimeSpan, Task> letPass)
    {
        var a1 = (await store.TakeNotificationLeaseAsync("a1", shortLease, Ct))!;
        var pending = (await store.CreateNotificationDeliveryAsync(a1.Token, Delivery(), Ct))!;
        var prepared = Delivery("job-2");
        var update = new NotificationDeliveryUpdate { Id = pending.Id, State = NotificationDeliveryState.Sent, Attempts = 1 };

        await letPass(shortLease);
        (await store.CreateNotificationDeliveryAsync(a1.Token, prepared, Ct)).Should().BeNull("a1's lease expired, though nobody took it yet");
        var a2 = (await store.TakeNotificationLeaseAsync("a2", LongLease, Ct))!;
        var before = await SnapshotAsync(store);

        (await store.CreateNotificationDeliveryAsync(a1.Token, prepared, Ct)).Should().BeNull();
        (await store.UpdateNotificationDeliveryAsync(a1.Token, update, Ct)).Should().BeNull();
        (await store.PublishNotificationRulesAsync(a1.Token, [], Ct)).Should().BeFalse();
        (await store.RenewNotificationLeaseAsync(a1.Token, LongLease, Ct)).Should().BeNull();
        (await store.ReleaseNotificationLeaseAsync(a1.Token, Ct)).Should().BeFalse("a1 can no longer end a2's lease");
        (await SnapshotAsync(store)).Should().BeEquivalentTo(before);
        (await store.GetNotificationLeaseAsync(Ct))!.Token.Should().Be(a2.Token);

        var updated = await store.UpdateNotificationDeliveryAsync(a2.Token, update, Ct);
        updated.Should().NotBeNull("the new holder writes the delivery a1 created");
        updated!.Node.Should().Be("a2");
    }

    public static async Task AnUpdate_WritesAPendingDeliveryOnly_UntilItIsSentOrFailedAsync(IJobStore store)
    {
        var lease = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        var pending = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery(), Ct))!;
        var suppressed = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("job-2", NotificationDeliveryState.Suppressed), Ct))!;

        var retried = await store.UpdateNotificationDeliveryAsync(lease.Token, new() { Id = pending.Id, State = NotificationDeliveryState.Pending, Attempts = 1 }, Ct);
        retried!.Should().BeEquivalentTo(pending with { Attempts = 1 }, o => o.Excluding(d => d.UpdatedAt).Excluding(d => d.NextAttemptAt));
        retried.NextAttemptAt.Should().Be(retried.UpdatedAt, "a pending write with no retry delay is due at once");
        var sent = await store.UpdateNotificationDeliveryAsync(lease.Token, new() { Id = pending.Id, State = NotificationDeliveryState.Sent, Attempts = 2 }, Ct);
        (sent!.State, sent.Attempts).Should().Be((NotificationDeliveryState.Sent, 2));

        (await store.UpdateNotificationDeliveryAsync(lease.Token, new() { Id = pending.Id, State = NotificationDeliveryState.Failed, Attempts = 3 }, Ct)).Should().BeNull("a sent delivery is final");
        (await store.UpdateNotificationDeliveryAsync(lease.Token, new() { Id = suppressed.Id, State = NotificationDeliveryState.Sent, Attempts = 1 }, Ct)).Should().BeNull("a suppressed delivery is final");
        (await store.UpdateNotificationDeliveryAsync(lease.Token, new() { Id = 999_999, State = NotificationDeliveryState.Sent, Attempts = 1 }, Ct)).Should().BeNull("no such delivery");
        var stored = await store.GetNotificationDeliveriesAsync(0, 10, Ct);
        stored.Select(d => (d.Id, d.State, d.Attempts)).Should().Equal((pending.Id, NotificationDeliveryState.Sent, 2), (suppressed.Id, NotificationDeliveryState.Suppressed, 0));
    }

    public static async Task DeliveriesAndUpdatesThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(IJobStore store)
    {
        var lease = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;

        await FluentActions.Awaiting(() => store.CreateNotificationDeliveryAsync(lease.Token, Delivery(state: NotificationDeliveryState.Sent), Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.CreateNotificationDeliveryAsync(lease.Token, Delivery("bad\0subject"), Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.CreateNotificationDeliveryAsync(lease.Token, Delivery(" "), Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.UpdateNotificationDeliveryAsync(lease.Token, new() { Id = 1, State = NotificationDeliveryState.Suppressed, Attempts = 0 }, Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.UpdateNotificationDeliveryAsync(lease.Token, new() { Id = 1, State = NotificationDeliveryState.Sent, Attempts = -1 }, Ct))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.TakeNotificationLeaseAsync("a1", TimeSpan.Zero, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.TakeNotificationLeaseAsync("bad\nnode", LongLease, Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.GetNotificationDeliveriesAsync(-1, 10, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.PublishNotificationRulesAsync(lease.Token, [Published(Rule("same")), Published(Rule("SAME"))], Ct))
            .Should().ThrowAsync<ArgumentException>("rule names are unique, ignoring case");
        await FluentActions.Awaiting(() => store.PublishNotificationRulesAsync(lease.Token, [Published(Rule("x") with { Cooldown = TimeSpan.Zero })], Ct))
            .Should().ThrowAsync<ArgumentException>();

        (await store.GetNotificationDeliveriesAsync(0, 10, Ct)).Should().BeEmpty();
        (await store.GetNotificationRulesAsync(Ct)).Should().BeNull();
    }

    public static async Task PublishedRules_ReplaceTheOnesBefore_AndAreReadBackWithEverySettingAsync(IJobStore store)
    {
        (await store.GetNotificationRulesAsync(Ct)).Should().BeNull("nothing was published yet");
        var lease = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        var everyTrigger = Enum.GetValues<NotificationTrigger>()
            .Select(t => Published(Rule($"rule-{t}", t) with { Template = $"{t} on {{subject}}", Cooldown = TimeSpan.FromTicks(36_000_000_017) }))
            .Reverse()
            .Append(new PublishedNotificationRule(Rule("from-configuration"), NotificationRuleOrigin.Configuration, false))
            .Append(new PublishedNotificationRule(Rule("Code-over-configuration"), NotificationRuleOrigin.Code, true))
            .ToList();

        (await store.PublishNotificationRulesAsync(lease.Token, everyTrigger, Ct)).Should().BeTrue();

        var read = (await store.GetNotificationRulesAsync(Ct))!;
        read.Node.Should().Be("a1");
        read.Rules.Should().Equal(everyTrigger.OrderBy(r => r.Rule.Name, StringComparer.Ordinal), "the rules come back exactly, in ordinal order of their names");

        (await store.PublishNotificationRulesAsync(lease.Token, [Published(Rule("only"))], Ct)).Should().BeTrue();
        (await store.GetNotificationRulesAsync(Ct))!.Rules.Should().Equal(Published(Rule("only")));
        (await store.PublishNotificationRulesAsync(lease.Token, [], Ct)).Should().BeTrue();
        var none = (await store.GetNotificationRulesAsync(Ct))!;
        none.Rules.Should().BeEmpty("a node with no rules publishes that it has none");
        none.Node.Should().Be("a1");

        (await store.ReleaseNotificationLeaseAsync(lease.Token, Ct)).Should().BeTrue();
        (await store.GetNotificationRulesAsync(Ct)).Should().NotBeNull("published rules stay once their node's lease ends");
    }

    public static async Task Deliveries_AreReadInIdOrder_PageByPageAsync(IJobStore store)
    {
        var lease = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        var ids = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add((await store.CreateNotificationDeliveryAsync(lease.Token, Delivery($"job-{i}"), Ct))!.Id);
        }

        ids.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        var first = await store.GetNotificationDeliveriesAsync(0, 2, Ct);
        var rest = await store.GetNotificationDeliveriesAsync(first[^1].Id, 10, Ct);
        first.Concat(rest).Select(d => d.Id).Should().Equal(ids);
        (await store.GetNotificationDeliveriesAsync(ids[^1], 10, Ct)).Should().BeEmpty();
    }

    /// <summary>Many nodes race for a free lease, round after round; each time exactly one takes it.</summary>
    public static async Task ManyNodesRacingForAFreeLease_AreEachTimeWonByExactlyOneAsync(IJobStore store, int nodes, int rounds)
    {
        for (var round = 0; round < rounds; round++)
        {
            var taken = (await RaceGate.RunAsync(nodes, n => store.TakeNotificationLeaseAsync($"a{n}", LongLease, Ct))).OfType<NotificationLease>().ToList();

            taken.Should().ContainSingle("round {0}: one node takes a free lease", round);
            (await store.ReleaseNotificationLeaseAsync(taken[0].Token, Ct)).Should().BeTrue();
        }
    }

    /// <summary>
    /// Under concurrency: nodes take, renew and release the lease and create and update deliveries at random moments, some
    /// pausing past the lease, while the store's time moves on. Every write the store accepts came from the take that held
    /// the unexpired lease when it landed, and every other write changes nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The checks are made from what the calls returned, so they hold however the store serialises its calls; they cannot
    /// tell a store that checks the lease without locking it from one that locks it, when no call happens to land in the
    /// gap. The lock is the store's own to prove.
    /// </para>
    /// <para>
    /// A store may pass time by moving its stored times back, which moves the times it returns between two passes. A
    /// delivery written before the run, which no node writes, is read again after every pass to show by how much, and each
    /// time a call returns is moved by that much before it is compared with one read in another spell between passes. No
    /// call spans a pass: each holds one of the nodes' permits, and a pass all of them.
    /// </para>
    /// </remarks>
    /// <param name="store">The store.</param>
    /// <param name="nodes">How many nodes contend.</param>
    /// <param name="steps">How many operations each node makes.</param>
    /// <param name="lease">How long each take and renewal lasts.</param>
    /// <param name="passTime">Lets at least that much of the store's time pass; a node passes up to half the lease before each operation.</param>
    /// <param name="seed">Seeds the random moments and choices.</param>
    [SuppressMessage("ApiDesign", "RS0030:Do not use banned APIs", Justification = "Real time orders the nodes' calls against each other; the store's time is never read from it.")]
    public static async Task NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLeaseAsync(
        IJobStore store, int nodes, int steps, TimeSpan lease, Func<TimeSpan, Task> passTime, int seed)
    {
        var clock = Stopwatch.StartNew();
        var takes = new ConcurrentBag<(string Node, NotificationLease Lease, DateTimeOffset Began, TimeSpan ReturnedAt)>();
        var expiries = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var writes = new ConcurrentBag<Write>();
        var released = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var ruler = await RulerAsync(store);
        var moved = TimeSpan.Zero;
        using var calls = new SemaphoreSlim(nodes);
        using var passing = new SemaphoreSlim(1);

        async Task PauseAsync(Random random)
        {
            await passing.WaitAsync(Ct);
            var permits = 0;
            try
            {
                for (; permits < nodes; permits++)
                {
                    await calls.WaitAsync(Ct);
                }

                await passTime(lease * random.Next(0, 50) / 100);
                moved = ruler.CreatedAt - (await store.GetNotificationDeliveriesAsync(ruler.Id - 1, 1, Ct))[0].CreatedAt;
            }
            finally
            {
                if (permits > 0)
                {
                    calls.Release(permits);
                }

                passing.Release();
            }

            await Task.Yield();
        }

        async Task RunAsync(int index)
        {
            var random = new Random(seed * 31 + index);
            var node = $"a{index}";
            NotificationLease? held = null;
            var mine = new List<long>();
            for (var step = 0; step < steps; step++)
            {
                await PauseAsync(random);
                await calls.WaitAsync(Ct);
                try
                {
                    var shift = moved;
                    switch (random.Next(10))
                    {
                        case 0 or 1 or 2:
                            if (await store.TakeNotificationLeaseAsync(node, lease, Ct) is { } taken)
                            {
                                held = taken;
                                takes.Add((node, taken, taken.ExpiresAt + shift - lease, clock.Elapsed));
                                expiries[taken.Token] = taken.ExpiresAt + shift;
                            }

                            break;
                        case 3 or 4 when held is not null:
                            if (await store.RenewNotificationLeaseAsync(held.Token, lease, Ct) is { } renewed)
                            {
                                var until = renewed + shift;
                                expiries.AddOrUpdate(held.Token, until, (_, was) => until > was ? until : was);
                            }

                            break;
                        case 5 when held is not null && random.Next(4) == 0:
                            if (await store.ReleaseNotificationLeaseAsync(held.Token, Ct))
                            {
                                released[held.Token] = true;
                            }

                            break;
                        case 6 or 7 when mine.Count > 0:
                            {
                                // Every node also tries writes under a token it never held, as a node without the lease would.
                                var token = held?.Token ?? "0000000000000999999";
                                var startedAt = clock.Elapsed;
                                var updated = await store.UpdateNotificationDeliveryAsync(
                                    token, new() { Id = mine[random.Next(mine.Count)], State = NotificationDeliveryState.Pending, Attempts = step }, Ct);
                                writes.Add(new(node, token, startedAt, updated, updated?.UpdatedAt + shift, IsCreate: false));
                                break;
                            }

                        default:
                            {
                                var token = held?.Token ?? "0000000000000999999";
                                var startedAt = clock.Elapsed;
                                var created = await store.CreateNotificationDeliveryAsync(token, Delivery($"{node}-{step}"), Ct);
                                writes.Add(new(node, token, startedAt, created, created?.UpdatedAt + shift, IsCreate: true));
                                if (created is not null)
                                {
                                    mine.Add(created.Id);
                                }

                                break;
                            }
                    }
                }
                finally
                {
                    calls.Release();
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, nodes).Select(n => Task.Run(() => RunAsync(n), Ct)));

        var byToken = takes.ToDictionary(t => t.Lease.Token, StringComparer.Ordinal);
        var accepted = writes.Where(w => w.Result is not null).ToList();
        takes.Should().NotBeEmpty("seed {0}: some node took the lease", seed);
        accepted.Should().NotBeEmpty("seed {0}: some write landed", seed);

        // At no instant of the store's clock did two takes hold an unexpired lease: each take began after the last
        // expiry of the take before it, as the take's own statement decided, unless that one was released first.
        // Takes are in the order the store issued their tokens, not by expiry: a lease released at the instant it was
        // taken shares its expiry with the next take, and a database's clock can step back between statements.
        var ordered = takes.OrderBy(t => long.Parse(t.Lease.Token, CultureInfo.InvariantCulture)).ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            if (released.ContainsKey(ordered[i - 1].Lease.Token))
            {
                continue;
            }

            ordered[i].Began.Should().BeAfter(
                expiries[ordered[i - 1].Lease.Token], "seed {0}: take {1} began only after take {2} expired", seed, ordered[i].Lease.Token, ordered[i - 1].Lease.Token);
        }

        foreach (var write in accepted)
        {
            byToken.Should().ContainKey(write.Token, "seed {0}: only a token a take issued writes", seed);
            var take = byToken[write.Token];
            write.Result!.Node.Should().Be(take.Node, "seed {0}: the store records the holder as the writer", seed);
            write.UpdatedAt.Should().BeOnOrBefore(expiries[write.Token], "seed {0}: a write lands only while its take's lease is unexpired", seed);

            // A later take that had returned before this write began had ended the writer's hold.
            takes.Where(t => IsLater(t.Lease.Token, write.Token) && t.ReturnedAt < write.StartedAt)
                .Should().BeEmpty("seed {0}: a write under {1} began after a later take returned, and must have failed", seed, write.Token);
        }

        var stored = (await AllDeliveriesAsync(store)).Where(d => d.Id != ruler.Id).ToList();
        stored.Select(d => d.Id).Should().BeEquivalentTo(
            accepted.Where(w => w.IsCreate).Select(w => w.Result!.Id),
            "seed {0}: every stored delivery is one an accepted create made, and a refused create stored nothing", seed);
        foreach (var delivery in stored)
        {
            var last = accepted.Where(w => w.Result!.Id == delivery.Id).MaxBy(w => w.Result!.Attempts)!;
            delivery.Attempts.Should().Be(last.Result!.Attempts, "seed {0}: a refused update changed nothing", seed);
        }
    }

    /// <summary>
    /// A delivery is due when it is created; each update that keeps it pending makes it due its retry delay after the
    /// store's time of that write, and the update that makes it sent or failed keeps the due time it had.
    /// </summary>
    /// <param name="store">The store.</param>
    /// <param name="resolution">The finest time the store keeps: a retry delay is kept to a whole number of these.</param>
    public static async Task ADelivery_IsDueAtItsCreation_AndAPendingUpdateMakesItDueItsRetryDelayAfterTheWrite_WhileSentOrFailedKeepTheDueTimeAsync(
        IJobStore store, TimeSpan resolution)
    {
        var lease = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        var pending = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery(), Ct))!;
        var suppressed = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("job-2", NotificationDeliveryState.Suppressed), Ct))!;
        var failing = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("job-3"), Ct))!;

        (pending.NextAttemptAt, pending.LastError).Should().Be((pending.CreatedAt, null), "a new delivery is due at once and has not failed");
        suppressed.NextAttemptAt.Should().Be(suppressed.CreatedAt);
        TimeSpan[] delays = [TimeSpan.Zero, TimeSpan.FromSeconds(3), TimeSpan.FromTicks(123_456_789_013), NotificationDeliveryUpdate.MaxRetryAfter];
        for (var i = 0; i < delays.Length; i++)
        {
            var written = (await store.UpdateNotificationDeliveryAsync(
                lease.Token, new() { Id = pending.Id, State = NotificationDeliveryState.Pending, Attempts = i + 1, RetryAfter = delays[i] }, Ct))!;

            (written.NextAttemptAt - written.UpdatedAt).Should().Be(Truncated(delays[i], resolution), "a retry delay of {0} counts from the store's time of the write", delays[i]);
            (await ReadAsync(store, pending.Id)).Should().Be(written, "the due time is read back as written");
        }

        var dueBefore = (await ReadAsync(store, pending.Id)).NextAttemptAt;
        var sent = (await store.UpdateNotificationDeliveryAsync(
            lease.Token, new() { Id = pending.Id, State = NotificationDeliveryState.Sent, Attempts = 5, RetryAfter = TimeSpan.FromMinutes(5) }, Ct))!;
        sent.NextAttemptAt.Should().Be(dueBefore, "a sent delivery keeps the due time it had, whatever retry delay the write gave");

        var retried = (await store.UpdateNotificationDeliveryAsync(
            lease.Token, new() { Id = failing.Id, State = NotificationDeliveryState.Pending, Attempts = 1, RetryAfter = TimeSpan.FromSeconds(10) }, Ct))!;
        var failed = (await store.UpdateNotificationDeliveryAsync(
            lease.Token, new() { Id = failing.Id, State = NotificationDeliveryState.Failed, Attempts = 2, RetryAfter = NotificationDeliveryUpdate.MaxRetryAfter }, Ct))!;
        failed.NextAttemptAt.Should().Be(retried.NextAttemptAt, "a failed delivery keeps the due time it had");
        (await ReadAsync(store, suppressed.Id)).Should().Be(suppressed, "no write touched the suppressed delivery");
    }

    public static async Task AnUpdatesError_IsWritten_KeptWhenALaterUpdateGivesNone_AndReplacedWhenItGivesOneAsync(IJobStore store)
    {
        var lease = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        var delivery = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery(), Ct))!;
        var other = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("job-2"), Ct))!;
        const string Answered = "The channel answered 503.";
        const string Silent = "The channel did not answer within 10 s.";
        var longest = new string('e', NotificationDeliveryUpdate.MaxErrorLength);

        (await UpdateAsync(store, lease, delivery.Id, NotificationDeliveryState.Pending, 1, null)).LastError.Should().BeNull("no attempt failed yet");
        (await UpdateAsync(store, lease, delivery.Id, NotificationDeliveryState.Pending, 1, Answered)).LastError.Should().Be(Answered);
        (await UpdateAsync(store, lease, delivery.Id, NotificationDeliveryState.Pending, 2, null)).LastError.Should().Be(Answered, "an update without an error keeps the one stored");
        (await UpdateAsync(store, lease, delivery.Id, NotificationDeliveryState.Pending, 2, Silent)).LastError.Should().Be(Silent, "a new error replaces the one before");
        (await UpdateAsync(store, lease, delivery.Id, NotificationDeliveryState.Sent, 3, null)).LastError.Should().Be(Silent, "a delivery sent on a later attempt keeps why the one before failed");
        (await ReadAsync(store, delivery.Id)).LastError.Should().Be(Silent);

        (await UpdateAsync(store, lease, other.Id, NotificationDeliveryState.Pending, 1, longest)).LastError.Should().Be(longest, "an error of the longest length is kept whole");
        (await UpdateAsync(store, lease, other.Id, NotificationDeliveryState.Failed, 2, Answered)).LastError.Should().Be(Answered);
        (await ReadAsync(store, other.Id)).Should().BeEquivalentTo(new { State = NotificationDeliveryState.Failed, Attempts = 2, LastError = Answered });
    }

    public static async Task RetryDelaysErrorsAndReadsThatAreNotValid_AreRefused_AndNothingIsWrittenAsync(IJobStore store)
    {
        var lease = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        (await store.PublishNotificationRulesAsync(lease.Token, [Published(Rule("dead-letters"))], Ct)).Should().BeTrue();
        var delivery = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery(), Ct))!;
        var before = await SnapshotAsync(store);

        TimeSpan[] delays = [TimeSpan.FromTicks(-1), TimeSpan.MinValue, NotificationDeliveryUpdate.MaxRetryAfter + TimeSpan.FromTicks(1), TimeSpan.MaxValue];
        foreach (var delay in delays)
        {
            foreach (var state in new[] { NotificationDeliveryState.Pending, NotificationDeliveryState.Sent, NotificationDeliveryState.Failed })
            {
                await FluentActions.Awaiting(() => store.UpdateNotificationDeliveryAsync(lease.Token, new() { Id = delivery.Id, State = state, Attempts = 1, RetryAfter = delay }, Ct))
                    .Should().ThrowAsync<ArgumentException>("a retry delay of {0} is outside 0 to 1 day, also for a {1} write", delay, state);
            }
        }

        string[] errors = ["", "   ", "\t", "answered\0503", "answered " + (char)0xD800, new string('e', NotificationDeliveryUpdate.MaxErrorLength + 1)];
        foreach (var error in errors)
        {
            await FluentActions.Awaiting(() => store.UpdateNotificationDeliveryAsync(lease.Token, new() { Id = delivery.Id, State = NotificationDeliveryState.Pending, Attempts = 1, LastError = error }, Ct))
                .Should().ThrowAsync<ArgumentException>("an error of {0} characters that is blank, holds a NUL or a lone surrogate, or is too long is not kept", error.Length);
        }

        await FluentActions.Awaiting(() => store.GetDueNotificationDeliveriesAsync(0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.GetDueNotificationDeliveriesAsync(-1, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.GetLatestNotificationDeliveriesAsync(null, 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.GetLatestNotificationDeliveriesAsync(NotificationDeliveryState.Failed, 0, Ct)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => store.RequestNotificationTestAsync(null!, "dash-1", Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.RequestNotificationTestAsync("dead-letters", null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.RequestNotificationTestAsync("dead-letters", "bad\nnode", Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => store.RequestNotificationTestAsync("dead-letters", " ", Ct)).Should().ThrowAsync<ArgumentException>();

        (await SnapshotAsync(store)).Should().BeEquivalentTo(before, "a refused call changes nothing");
    }

    /// <summary>
    /// Only pending deliveries are due, each once the store's time reaches its due time; they are read earliest due first,
    /// then by id, at most as many as asked for.
    /// </summary>
    /// <param name="store">The store.</param>
    /// <param name="clockStepBack">The adapter's <see cref="ConformanceStore.ClockStepBack"/>.</param>
    /// <param name="passTime">
    /// Lets at least that much of the store's time pass, and no more than that plus a moment much shorter than a minute.
    /// </param>
    public static async Task DueDeliveries_ArePendingOnesDueByTheStoresClock_EarliestDueFirstThenById_UpToTheCountAsync(
        IJobStore store, TimeSpan clockStepBack, Func<TimeSpan, Task> passTime)
    {
        (await store.GetDueNotificationDeliveriesAsync(10, Ct)).Should().BeEmpty("the store has no deliveries");
        var lease = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        var inTwoHours = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("in-two-hours"), Ct))!.Id;
        var inAnHour = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("in-an-hour"), Ct))!.Id;
        var first = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("first"), Ct))!.Id;
        var second = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("second"), Ct))!.Id;
        (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("suppressed", NotificationDeliveryState.Suppressed), Ct)).Should().NotBeNull();
        var sent = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("sent"), Ct))!.Id;
        var failed = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("failed"), Ct))!.Id;
        await UpdateAsync(store, lease, sent, NotificationDeliveryState.Sent, 1, null);
        await UpdateAsync(store, lease, failed, NotificationDeliveryState.Failed, 1, "The channel answered 503.");
        await UpdateAsync(store, lease, inTwoHours, NotificationDeliveryState.Pending, 1, null, TimeSpan.FromHours(2));
        await UpdateAsync(store, lease, inAnHour, NotificationDeliveryState.Pending, 1, null, TimeSpan.FromHours(1));
        await StepBackPass.RunAsync(clockStepBack, passTime);
        var before = await SnapshotAsync(store);

        (await DueIdsAsync(store, 10)).Should().Equal([first, second], "only pending deliveries that are due are read; sent, failed and suppressed ones never");
        (await SnapshotAsync(store)).Should().BeEquivalentTo(before, "reading the due deliveries changes nothing");

        await passTime(TimeSpan.FromMinutes(59));
        (await DueIdsAsync(store, 10)).Should().Equal([first, second], "a delivery due in an hour is not due 59 minutes later");

        await passTime(TimeSpan.FromMinutes(1));
        (await DueIdsAsync(store, 10)).Should().Equal([first, second, inAnHour], "a delivery due in an hour is due once the hour has passed, after those due before it");
        (await DueIdsAsync(store, 2)).Should().Equal([first, second]);
        (await DueIdsAsync(store, 1)).Should().Equal([first]);

        // Due again at once, in the reverse of their id order: a store whose clock did not move between the two writes has
        // them due at the same moment and reads them by id; one whose clock moved reads the second written first.
        lease = await HeldOrTakenAsync(store);
        await UpdateAsync(store, lease, second, NotificationDeliveryState.Pending, 1, null);
        await UpdateAsync(store, lease, first, NotificationDeliveryState.Pending, 1, null);
        await StepBackPass.RunAsync(clockStepBack, passTime);
        var due = await store.GetDueNotificationDeliveriesAsync(10, Ct);
        due.Select(d => d.Id).Should().BeEquivalentTo([first, second, inAnHour]);
        due.Should().Equal(EarliestDueFirst(due), "deliveries are read earliest due first, then by id");

        await passTime(TimeSpan.FromHours(1));
        var all = await store.GetDueNotificationDeliveriesAsync(10, Ct);
        all.Select(d => d.Id).Should().BeEquivalentTo([first, second, inAnHour, inTwoHours]);
        all.Should().Equal(EarliestDueFirst(all));
        all.Should().OnlyContain(d => d.State == NotificationDeliveryState.Pending);
    }

    /// <summary>
    /// A test request needs no lease: it creates a pending test delivery for a published rule, or returns the one still
    /// pending, and creates a new one once that one is sent or failed. The lease holder writes it as any delivery.
    /// </summary>
    public static async Task ATestRequest_CreatesOnePendingTestDeliveryForAPublishedRule_WithoutTheLease_AndANewOneOnceItIsSentOrFailedAsync(
        IJobStore store, TimeSpan shortLease, TimeSpan clockStepBack, Func<TimeSpan, Task> letPass)
    {
        var a1 = (await store.TakeNotificationLeaseAsync("a1", shortLease, Ct))!;
        (await store.PublishNotificationRulesAsync(a1.Token, [Published(Rule("dead-letters")), Published(Rule("queue-depth", NotificationTrigger.QueueDepth))], Ct))
            .Should().BeTrue();
        var real = (await store.CreateNotificationDeliveryAsync(a1.Token, Delivery(), Ct))!;
        (await store.ReleaseNotificationLeaseAsync(a1.Token, Ct)).Should().BeTrue();

        var test = await store.RequestNotificationTestAsync("dead-letters", "dash-1", Ct);

        test.Should().NotBeNull("a published rule can be tested while no node holds the lease");
        test!.Should().BeEquivalentTo(new
        {
            Rule = "dead-letters",
            Subject = NotificationDelivery.TestSubject,
            State = NotificationDeliveryState.Pending,
            IsTest = true,
            IsDigest = false,
            Attempts = 0,
            Node = "dash-1",
            LastError = (string?)null,
        });
        test.Id.Should().BeGreaterThan(real.Id, "the rule's real pending delivery is not a test delivery");
        (test.UpdatedAt, test.NextAttemptAt).Should().Be((test.CreatedAt, test.CreatedAt), "a test delivery is due at once");
        if (clockStepBack > TimeSpan.Zero)
        {
            await StepBackPass.RunAsync(clockStepBack, letPass);
            test = await ReadAsync(store, test.Id);
        }

        (await DueIdsAsync(store, 10)).Should().Equal([real.Id, test.Id]);
        (await store.RequestNotificationTestAsync("dead-letters", "dash-2", Ct)).Should().Be(test, "a second request while one is pending returns that one");

        var a2 = (await store.TakeNotificationLeaseAsync("a2", shortLease, Ct))!;
        (await store.RequestNotificationTestAsync("dead-letters", "dash-3", Ct)).Should().Be(test, "another node's lease changes nothing for a request");
        var other = (await store.RequestNotificationTestAsync("queue-depth", "dash-1", Ct))!;
        other.Should().BeEquivalentTo(new { Rule = "queue-depth", IsTest = true, State = NotificationDeliveryState.Pending, Node = "dash-1" }, "each rule has a test delivery of its own");
        (await store.GetNotificationLeaseAsync(Ct))!.Token.Should().Be(a2.Token, "a request leaves the lease as it is");

        await letPass(shortLease);
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull();
        (await store.RequestNotificationTestAsync("dead-letters", "dash-1", Ct)).Should().Be(
            await ReadAsync(store, test.Id), "a request after the lease expired still finds the pending one");

        var a3 = (await store.TakeNotificationLeaseAsync("a3", LongLease, Ct))!;
        var sent = await store.UpdateNotificationDeliveryAsync(a3.Token, new() { Id = test.Id, State = NotificationDeliveryState.Sent, Attempts = 1 }, Ct);
        sent.Should().BeEquivalentTo(new { Id = test.Id, State = NotificationDeliveryState.Sent, Attempts = 1, Node = "a3", IsTest = true }, "the lease holder sends a test delivery as any other");
        var next = (await store.RequestNotificationTestAsync("dead-letters", "dash-2", Ct))!;
        next.Id.Should().BeGreaterThan(other.Id, "once the test delivery is sent, a request creates a new one");
        (next.State, next.Attempts, next.Node).Should().Be((NotificationDeliveryState.Pending, 0, "dash-2"));

        (await UpdateAsync(store, a3, next.Id, NotificationDeliveryState.Failed, 5, "The channel answered 503.")).State.Should().Be(NotificationDeliveryState.Failed);
        var afterFailed = (await store.RequestNotificationTestAsync("dead-letters", "dash-1", Ct))!;
        afterFailed.Id.Should().BeGreaterThan(next.Id, "once the test delivery failed, a request creates a new one");

        var tests = (await AllDeliveriesAsync(store)).Where(d => d.IsTest).ToList();
        tests.Select(d => (d.Id, d.State)).Should().Equal(
            (test.Id, NotificationDeliveryState.Sent), (other.Id, NotificationDeliveryState.Pending), (next.Id, NotificationDeliveryState.Failed), (afterFailed.Id, NotificationDeliveryState.Pending));
    }

    public static async Task ATestRequest_ForANameNoPublishedRuleHasExactly_ReturnsNull_AndWritesNothingAsync(IJobStore store)
    {
        (await store.RequestNotificationTestAsync("dead-letters", "dash-1", Ct)).Should().BeNull("no rules were published yet");
        (await AllDeliveriesAsync(store)).Should().BeEmpty();

        var lease = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        (await store.PublishNotificationRulesAsync(lease.Token, [Published(Rule("dead-letters")), Published(Rule("queue-depth", NotificationTrigger.QueueDepth))], Ct))
            .Should().BeTrue();
        var pendingTest = (await store.RequestNotificationTestAsync("queue-depth", "dash-1", Ct))!;
        var before = await AllDeliveriesAsync(store);

        string[] unknown = ["unknown", "Dead-Letters", "DEAD-LETTERS", "dead-letters ", " dead-letters", "dead", "", "dead-letters\0"];
        foreach (var name in unknown)
        {
            (await store.RequestNotificationTestAsync(name, "dash-1", Ct)).Should().BeNull("no published rule is named exactly \"{0}\"", name);
        }

        (await AllDeliveriesAsync(store)).Should().Equal(before, "a request for an unknown rule writes nothing");

        (await store.PublishNotificationRulesAsync(lease.Token, [Published(Rule("dead-letters"))], Ct)).Should().BeTrue();
        (await store.RequestNotificationTestAsync("queue-depth", "dash-1", Ct)).Should().BeNull(
            "a rule a later publication dropped is no longer tested, though its test delivery is still pending");
        (await ReadAsync(store, pendingTest.Id)).Should().Be(pendingTest, "the drop leaves the pending test delivery as it was");

        (await store.PublishNotificationRulesAsync(lease.Token, [], Ct)).Should().BeTrue();
        (await store.RequestNotificationTestAsync("dead-letters", "dash-1", Ct)).Should().BeNull("the node published that it has no rules");
        (await AllDeliveriesAsync(store)).Should().Equal(before);
    }

    /// <summary>
    /// Many requests at once, for two rules, from requesting nodes spread over the given stores, round after round: each
    /// round creates exactly one test delivery per rule, which every request of that rule returns.
    /// </summary>
    public static async Task ConcurrentTestRequestsForOneRule_CreateExactlyOneTestDeliveryAsync(IReadOnlyList<IJobStore> stores, int requests, int rounds)
    {
        var holder = stores[0];
        var lease = (await holder.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        string[] rules = ["dead-letters", "queue-depth"];
        (await holder.PublishNotificationRulesAsync(lease.Token, [.. rules.Select(r => Published(Rule(r)))], Ct)).Should().BeTrue();

        for (var round = 0; round < rounds; round++)
        {
            var answers = await RaceGate.RunAsync(
                requests,
                async n =>
                {
                    var rule = rules[n % rules.Length];
                    return (Rule: rule, Delivery: await stores[n % stores.Count].RequestNotificationTestAsync(rule, $"dash-{n}", Ct));
                });

            answers.Should().OnlyContain(a => a.Delivery != null, "round {0}: every rule is published", round);
            foreach (var rule in rules)
            {
                answers.Where(a => a.Rule == rule).Select(a => a.Delivery!.Id).Distinct()
                    .Should().ContainSingle("round {0}: every request for {1} returns the one test delivery", round, rule);
            }

            var pending = (await holder.GetLatestNotificationDeliveriesAsync(NotificationDeliveryState.Pending, 100, Ct)).ToList();
            pending.Select(d => d.Rule).Should().BeEquivalentTo(rules, "round {0}: one test delivery per rule was created", round);
            foreach (var delivery in pending)
            {
                (await UpdateAsync(holder, lease, delivery.Id, NotificationDeliveryState.Sent, 1, null)).State.Should().Be(NotificationDeliveryState.Sent);
            }
        }

        (await AllDeliveriesAsync(holder)).Should().HaveCount(rounds * rules.Length).And.OnlyContain(d => d.IsTest && d.State == NotificationDeliveryState.Sent);
    }

    public static async Task LatestDeliveries_AreReadNewestFirst_OfEveryStateOrOfOne_UpToTheCountAsync(IJobStore store)
    {
        (await store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Should().BeEmpty();
        (await store.GetLatestNotificationDeliveriesAsync(NotificationDeliveryState.Failed, 10, Ct)).Should().BeEmpty();
        var lease = (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;
        (await store.PublishNotificationRulesAsync(lease.Token, [Published(Rule("dead-letters"))], Ct)).Should().BeTrue();
        var pending = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("pending"), Ct))!.Id;
        var suppressed = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("suppressed", NotificationDeliveryState.Suppressed), Ct))!.Id;
        var failedFirst = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("failed-first"), Ct))!.Id;
        var sent = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("sent"), Ct))!.Id;
        var failedLast = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("failed-last"), Ct))!.Id;
        var test = (await store.RequestNotificationTestAsync("dead-letters", "dash-1", Ct))!.Id;

        // Written out of id order, so a read in the order of the writes would differ from one newest first by id.
        await UpdateAsync(store, lease, failedLast, NotificationDeliveryState.Failed, 5, "The channel answered 503.");
        await UpdateAsync(store, lease, sent, NotificationDeliveryState.Sent, 1, null);
        await UpdateAsync(store, lease, failedFirst, NotificationDeliveryState.Failed, 5, "The channel answered 500.");
        await UpdateAsync(store, lease, pending, NotificationDeliveryState.Pending, 1, "The channel answered 429.", TimeSpan.FromSeconds(10));
        var stored = await AllDeliveriesAsync(store);
        var before = await SnapshotAsync(store);

        (await store.GetLatestNotificationDeliveriesAsync(null, 100, Ct)).Should().Equal(stored.Reverse(), "every state, newest first, each as stored");
        (await IdsAsync(store, null, 2)).Should().Equal([test, failedLast]);
        (await IdsAsync(store, NotificationDeliveryState.Failed, 10)).Should().Equal([failedLast, failedFirst]);
        (await IdsAsync(store, NotificationDeliveryState.Failed, 1)).Should().Equal([failedLast]);
        (await IdsAsync(store, NotificationDeliveryState.Pending, 10)).Should().Equal([test, pending], "test deliveries are listed as any other");
        (await IdsAsync(store, NotificationDeliveryState.Sent, 10)).Should().Equal([sent]);
        (await IdsAsync(store, NotificationDeliveryState.Suppressed, 10)).Should().Equal([suppressed]);
        (await store.GetLatestNotificationDeliveriesAsync(NotificationDeliveryState.Failed, 10, Ct)).Should().OnlyContain(d => d.LastError != null);
        (await SnapshotAsync(store)).Should().BeEquivalentTo(before, "reading the latest deliveries changes nothing");
    }

    /// <summary>
    /// A holder whose lease expired and was taken by another node claims an attempt and writes its outcome, as a sender that
    /// paused mid-delivery would: both fail, and the delivery keeps its attempts, due time and error.
    /// </summary>
    public static async Task AStaleHoldersClaimAndOutcome_ChangeNothing_OnceAnotherNodeTookTheLeaseAsync(
        IJobStore store, TimeSpan shortLease, Func<TimeSpan, Task> letPass)
    {
        var a1 = (await store.TakeNotificationLeaseAsync("a1", shortLease, Ct))!;
        (await store.PublishNotificationRulesAsync(a1.Token, [Published(Rule("dead-letters"))], Ct)).Should().BeTrue();
        var delivery = (await store.CreateNotificationDeliveryAsync(a1.Token, Delivery(), Ct))!;
        await UpdateAsync(store, a1, delivery.Id, NotificationDeliveryState.Pending, 1, "The channel answered 503.", TimeSpan.FromSeconds(10));
        var test = (await store.RequestNotificationTestAsync("dead-letters", "dash-1", Ct))!;

        await letPass(shortLease);
        var (rejected, kept) = (await ReadAsync(store, delivery.Id), await ReadAsync(store, test.Id));
        (await store.UpdateNotificationDeliveryAsync(a1.Token, Claim(delivery.Id, 2), Ct)).Should().BeNull("a1's lease expired, though nobody took it yet");
        var a2 = (await store.TakeNotificationLeaseAsync("a2", LongLease, Ct))!;
        var before = await SnapshotAsync(store);

        (await store.UpdateNotificationDeliveryAsync(a1.Token, Claim(delivery.Id, 2), Ct)).Should().BeNull("a1 cannot claim another attempt");
        (await store.UpdateNotificationDeliveryAsync(a1.Token, Outcome(delivery.Id, NotificationDeliveryState.Failed, 2), Ct)).Should().BeNull("a1 cannot mark it failed");
        (await store.UpdateNotificationDeliveryAsync(a1.Token, Outcome(delivery.Id, NotificationDeliveryState.Pending, 2), Ct)).Should().BeNull("a1 cannot record a rejection");
        (await store.UpdateNotificationDeliveryAsync(a1.Token, Claim(test.Id, 1), Ct)).Should().BeNull("a1 cannot claim the test delivery");
        (await store.UpdateNotificationDeliveryAsync(a1.Token, Outcome(test.Id, NotificationDeliveryState.Sent, 1), Ct)).Should().BeNull("a1 cannot mark the test delivery sent");

        (await SnapshotAsync(store)).Should().BeEquivalentTo(before, "the stale holder's writes change nothing");
        (await ReadAsync(store, delivery.Id)).Should().Be(rejected, "the delivery keeps its attempts, due time and error");
        (await ReadAsync(store, test.Id)).Should().Be(kept);

        var claimed = (await store.UpdateNotificationDeliveryAsync(a2.Token, Claim(delivery.Id, 2), Ct))!;
        claimed.Should().BeEquivalentTo(new { Attempts = 2, Node = "a2", LastError = "The channel answered 503." }, "the new holder claims the next attempt");
        (claimed.NextAttemptAt - claimed.UpdatedAt).Should().Be(TimeSpan.FromMinutes(2));
        (await store.UpdateNotificationDeliveryAsync(a2.Token, Outcome(test.Id, NotificationDeliveryState.Sent, 1), Ct))!.Node.Should().Be("a2");

        static NotificationDeliveryUpdate Claim(long id, int attempts) =>
            new() { Id = id, State = NotificationDeliveryState.Pending, Attempts = attempts, RetryAfter = TimeSpan.FromMinutes(2) };

        static NotificationDeliveryUpdate Outcome(long id, NotificationDeliveryState state, int attempts) =>
            new() { Id = id, State = state, Attempts = attempts, RetryAfter = TimeSpan.FromMinutes(8), LastError = "The channel did not answer within 10 s." };
    }

    private static List<NotificationDelivery> EarliestDueFirst(IEnumerable<NotificationDelivery> deliveries) =>
        [.. deliveries.OrderBy(d => d.NextAttemptAt).ThenBy(d => d.Id)];

    private static TimeSpan Truncated(TimeSpan span, TimeSpan resolution) => TimeSpan.FromTicks(span.Ticks - (span.Ticks % resolution.Ticks));

    private static async Task<NotificationDelivery> UpdateAsync(
        IJobStore store, NotificationLease lease, long id, NotificationDeliveryState state, int attempts, string? error, TimeSpan retryAfter = default)
    {
        var written = await store.UpdateNotificationDeliveryAsync(
            lease.Token, new() { Id = id, State = state, Attempts = attempts, LastError = error, RetryAfter = retryAfter }, Ct);
        written.Should().NotBeNull("delivery {0} is pending and {1} holds the lease", id, lease.Node);
        return written!;
    }

    private static async Task<NotificationLease> HeldOrTakenAsync(IJobStore store) =>
        await store.GetNotificationLeaseAsync(Ct) ?? (await store.TakeNotificationLeaseAsync("a1", LongLease, Ct))!;

    private static async Task<NotificationDelivery> ReadAsync(IJobStore store, long id) =>
        (await AllDeliveriesAsync(store)).Single(d => d.Id == id);

    private static async Task<IReadOnlyList<long>> DueIdsAsync(IJobStore store, int maxCount) =>
        [.. (await store.GetDueNotificationDeliveriesAsync(maxCount, Ct)).Select(d => d.Id)];

    private static async Task<IReadOnlyList<long>> IdsAsync(IJobStore store, NotificationDeliveryState? state, int maxCount) =>
        [.. (await store.GetLatestNotificationDeliveriesAsync(state, maxCount, Ct)).Select(d => d.Id)];

    private static bool IsLater(string token, string than) =>
        long.Parse(token, CultureInfo.InvariantCulture) > long.Parse(than, CultureInfo.InvariantCulture);

    private static PublishedNotificationRule Published(NotificationRule rule) => new(rule, NotificationRuleOrigin.Code, false);

    private static async Task<IReadOnlyList<NotificationDelivery>> AllDeliveriesAsync(IJobStore store) =>
        await store.GetNotificationDeliveriesAsync(0, 100_000, Ct);

    private static async Task<object> SnapshotAsync(IJobStore store) => new
    {
        Lease = await store.GetNotificationLeaseAsync(Ct),
        Rules = await store.GetNotificationRulesAsync(Ct),
        Deliveries = await AllDeliveriesAsync(store),
    };

    // A delivery written under a lease of its own, then released, for what no node writes.
    private static async Task<NotificationDelivery> RulerAsync(IJobStore store)
    {
        var lease = (await store.TakeNotificationLeaseAsync("ruler", LongLease, Ct))!;
        var ruler = (await store.CreateNotificationDeliveryAsync(lease.Token, Delivery("ruler"), Ct))!;
        (await store.ReleaseNotificationLeaseAsync(lease.Token, Ct)).Should().BeTrue();
        return ruler;
    }

    /// <summary>A write a node tried, and the time it landed at, moved into the time of the first spell between passes.</summary>
    private sealed record Write(string Node, string Token, TimeSpan StartedAt, NotificationDelivery? Result, DateTimeOffset? UpdatedAt, bool IsCreate);
}
