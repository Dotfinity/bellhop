using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Bellhop.Notifications;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// The notification lease, the rules published under it and the lease-checked delivery writes, checked the same way on
/// every store: each store's tests call these with an empty store of its own, a lease short enough to wait out, and how
/// to let that much of the store's time pass.
/// </summary>
/// <remarks>
/// The store's time is the authority: the checks never compare it with a node's clock. A store whose clock is a
/// database's may step back a little between statements, so no check compares store times read by two statements
/// except where one statement decided between them.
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

    public static async Task AFreeLease_IsTakenByOneNode_UntilItExpires_ThenAnotherTakesItWithANewTokenAsync(
        IJobStore store, TimeSpan shortLease, Func<TimeSpan, Task> letPass)
    {
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull("no node has taken the lease yet");

        var a1 = await store.TakeNotificationLeaseAsync("a1", shortLease, Ct);
        a1.Should().NotBeNull();
        a1!.Node.Should().Be("a1");
        (await store.TakeNotificationLeaseAsync("a2", shortLease, Ct)).Should().BeNull("a1's lease is unexpired");
        (await store.TakeNotificationLeaseAsync("a1", shortLease, Ct)).Should().BeNull("a holder renews; it does not take again");
        (await store.GetNotificationLeaseAsync(Ct)).Should().Be(a1);

        await letPass(shortLease);

        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull("the lease expired");
        var a2 = await store.TakeNotificationLeaseAsync("a2", LongLease, Ct);
        a2.Should().NotBeNull("an expired lease is free");
        a2!.Token.Should().NotBe(a1.Token, "every take has a token of its own");
        (a2.ExpiresAt - LongLease).Should().BeAfter(a1.ExpiresAt, "the take found a1's lease expired, by the store's clock, in the same step");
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
        retried!.Should().BeEquivalentTo(pending with { Attempts = 1 }, o => o.Excluding(d => d.UpdatedAt));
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
            using var go = new ManualResetEventSlim();
            var takes = Enumerable.Range(0, nodes)
                .Select(n => Task.Run(
                    async () =>
                    {
                        go.Wait(Ct);
                        return await store.TakeNotificationLeaseAsync($"a{n}", LongLease, Ct);
                    },
                    Ct))
                .ToList();
            go.Set();
            var taken = (await Task.WhenAll(takes)).OfType<NotificationLease>().ToList();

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
    /// The checks are made from what the calls returned, so they hold however the store serialises its calls; they cannot
    /// tell a store that checks the lease without locking it from one that locks it, when no call happens to land in the
    /// gap. The lock is the store's own to prove.
    /// </remarks>
    /// <param name="store">The store.</param>
    /// <param name="nodes">How many nodes contend.</param>
    /// <param name="steps">How many operations each node makes.</param>
    /// <param name="lease">How long each take and renewal lasts.</param>
    /// <param name="pause">Waits a node for up to this long, in real time, between its operations; also moves the store's time.</param>
    /// <param name="seed">Seeds the random moments and choices.</param>
    public static async Task NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLeaseAsync(
        IJobStore store, int nodes, int steps, TimeSpan lease, Func<Random, Task> pause, int seed)
    {
        var clock = Stopwatch.StartNew();
        var takes = new ConcurrentBag<(string Node, NotificationLease Lease, TimeSpan ReturnedAt)>();
        var expiries = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var writes = new ConcurrentBag<Write>();
        var released = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        async Task RunAsync(int index)
        {
            var random = new Random(seed * 31 + index);
            var node = $"a{index}";
            NotificationLease? held = null;
            var mine = new List<long>();
            for (var step = 0; step < steps; step++)
            {
                await pause(random);
                switch (random.Next(10))
                {
                    case 0 or 1 or 2:
                        if (await store.TakeNotificationLeaseAsync(node, lease, Ct) is { } taken)
                        {
                            held = taken;
                            takes.Add((node, taken, clock.Elapsed));
                            expiries[taken.Token] = taken.ExpiresAt;
                        }

                        break;
                    case 3 or 4 when held is not null:
                        if (await store.RenewNotificationLeaseAsync(held.Token, lease, Ct) is { } renewed)
                        {
                            expiries.AddOrUpdate(held.Token, renewed, (_, was) => renewed > was ? renewed : was);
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
                            writes.Add(new(node, token, startedAt, updated, IsCreate: false));
                            break;
                        }

                    default:
                        {
                            var token = held?.Token ?? "0000000000000999999";
                            var startedAt = clock.Elapsed;
                            var created = await store.CreateNotificationDeliveryAsync(token, Delivery($"{node}-{step}"), Ct);
                            writes.Add(new(node, token, startedAt, created, IsCreate: true));
                            if (created is not null)
                            {
                                mine.Add(created.Id);
                            }

                            break;
                        }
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

            (ordered[i].Lease.ExpiresAt - lease).Should().BeAfter(
                expiries[ordered[i - 1].Lease.Token], "seed {0}: take {1} began only after take {2} expired", seed, ordered[i].Lease.Token, ordered[i - 1].Lease.Token);
        }

        foreach (var write in accepted)
        {
            byToken.Should().ContainKey(write.Token, "seed {0}: only a token a take issued writes", seed);
            var take = byToken[write.Token];
            write.Result!.Node.Should().Be(take.Node, "seed {0}: the store records the holder as the writer", seed);
            write.Result.UpdatedAt.Should().BeOnOrBefore(expiries[write.Token], "seed {0}: a write lands only while its take's lease is unexpired", seed);

            // A later take that had returned before this write began had ended the writer's hold.
            takes.Where(t => IsLater(t.Lease.Token, write.Token) && t.ReturnedAt < write.StartedAt)
                .Should().BeEmpty("seed {0}: a write under {1} began after a later take returned, and must have failed", seed, write.Token);
        }

        var stored = await AllDeliveriesAsync(store);
        stored.Select(d => d.Id).Should().BeEquivalentTo(
            accepted.Where(w => w.IsCreate).Select(w => w.Result!.Id),
            "seed {0}: every stored delivery is one an accepted create made, and a refused create stored nothing", seed);
        foreach (var delivery in stored)
        {
            var last = accepted.Where(w => w.Result!.Id == delivery.Id).MaxBy(w => w.Result!.Attempts)!;
            delivery.Attempts.Should().Be(last.Result!.Attempts, "seed {0}: a refused update changed nothing", seed);
        }
    }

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

    private sealed record Write(string Node, string Token, TimeSpan StartedAt, NotificationDelivery? Result, bool IsCreate);
}
