using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.EvaluationStore;
using static Bellhop.Storage.Conformance.Checks.NotificationEvaluationStoreChecks;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Rule evaluations as the lease moves between alerts nodes, checked the same way on every store through
/// <see cref="EvaluationStore"/>: a handover after a pause past LeaseDuration neither repeats nor loses an event, a paused
/// holder's stale evaluation changes nothing, two versions of one name alternating in a rolling deploy deliver each event
/// once, and evaluations made at once deliver each event once and start a version once.
/// </summary>
internal static class NotificationEvaluationRaceChecks
{
    /// <summary>How long the alerts leases of these checks last, so passing a little more than it ends one.</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A handover at the store: a1 holds the lease and delivers e1; a1 pauses past LeaseDuration and e2 is dead-lettered while
    /// no node holds the lease; a2 takes it and delivers e2, not e1 again. a1's evaluation under its old token, landing
    /// after a2's, returns null and changes nothing; once a1 takes the lease back, its evaluation creates nothing for either.
    /// </summary>
    public static async Task ALeaseHandoverAfterAPause_NeitherRepeatsNorLosesADeadLetter_AndThePausedHoldersStaleEvaluationChangesNothingAsync(EvaluationStore s)
    {
        var rule = DeadLetters();
        var a1 = await s.LeaseAsync("a1", LeaseDuration);
        await s.StartAsync(a1, rule);
        var e1 = await DeadLetterAsync(s.Store);
        Subjects(await s.EvaluateAsync(a1, rule)).Should().Equal([e1.Value], "a1 holds the lease and delivers e1");

        await s.PassTimeAsync(LeaseDuration + TimeSpan.FromSeconds(1));
        (await s.Store.GetNotificationLeaseAsync(Ct)).Should().BeNull("a1's lease ended while it was paused");
        var e2 = await DeadLetterAsync(s.Store);
        var a2 = await s.LeaseAsync("a2", LeaseDuration);
        var taken = await s.EvaluateAsync(a2, rule);
        Subjects(taken).Should().Equal([e2.Value], "a2 delivers the dead-letter that happened while no node held the lease, and not e1 again");

        var before = await s.DeliveriesAsync();
        await s.SettleAsync();
        (await s.Store.EvaluateNotificationRuleAsync(a1.Token, Evaluation(rule), Ct)).Should().BeNull("a1's write lands after a2 took the lease");
        (await s.DeliveriesAsync()).Should().Equal(before, "the stale evaluation changed nothing");

        await s.PassTimeAsync(LeaseDuration + TimeSpan.FromSeconds(1));
        var back = await s.LeaseAsync("a1", LeaseDuration);
        (await s.EvaluateAsync(back, rule)).Deliveries.Should().BeEmpty("both events are marked delivered for the name");
        (await s.DeliveriesAsync()).Select(d => (d.Subject, d.Node)).Should().Equal((e1.Value, "a1"), (e2.Value, "a2"));
    }

    /// <summary>
    /// A tolerance edit in a rolling deploy: a1 runs one version, a2 the other, both watching the misses, and the lease
    /// moves between them round after round while misses happen at every point between: each miss is delivered exactly
    /// once for the name, whichever version found it.
    /// </summary>
    public static async Task TwoVersionsOfOneName_AlternatingAsTheLeaseMoves_DeliverEachEventOnceAsync(EvaluationStore s, int rounds)
    {
        var versions = new Dictionary<string, NotificationRule>
        {
            ["a1"] = Late(TimeSpan.FromMinutes(1)),
            ["a2"] = Late(TimeSpan.FromMinutes(2)),
        };
        foreach (var (node, version) in versions)
        {
            await s.StartAsync(await s.LeaseAsync(node, LeaseDuration), version);
            await s.PassTimeAsync(LeaseDuration + TimeSpan.FromSeconds(1));
        }

        var misses = 0;
        for (var round = 0; round < rounds; round++)
        {
            var holder = round % 3 == 2 ? "a1" : versions.Keys.ElementAt(round % 2);
            var lease = await s.LeaseAsync(holder, LeaseDuration);
            for (var n = 0; n <= round % 3; n++)
            {
                await RecordMissAsync(s.Store, $"r-{round}-{n}", RecurringMissDropReason.Paused);
                misses++;
            }

            await s.EvaluateAsync(lease, versions[holder], maxFirings: 1 + (round % 2));
            if (round % 4 == 3)
            {
                await RecordMissAsync(s.Store, $"r-{round}-late", RecurringMissDropReason.Paused);
                misses++;
            }

            await s.PassTimeAsync(LeaseDuration + TimeSpan.FromSeconds(1));
        }

        foreach (var (node, version) in versions)
        {
            var lease = await s.LeaseAsync(node, LeaseDuration);
            while ((await s.EvaluateAsync(lease, version)).More)
            {
            }

            await s.PassTimeAsync(LeaseDuration + TimeSpan.FromSeconds(1));
        }

        var deliveries = await s.DeliveriesAsync();
        deliveries.GroupBy(d => d.Subject).Should().OnlyContain(g => g.Count() == 1, "no miss is delivered twice for the name");
        deliveries.Should().HaveCount(misses, "every miss after both versions' starts is delivered");
    }

    /// <summary>
    /// Evaluations of one rule made at once, through the stores given, deliver each event once, round after round; the
    /// first evaluations of a new version made at once start it once, and none of them fires.
    /// </summary>
    public static async Task EvaluationsAtOnce_DeliverEachEventOnce_AndStartAVersionOnceAsync(EvaluationStore s, IReadOnlyList<IJobStore> stores, int rounds)
    {
        var lease = await s.LeaseAsync();
        for (var round = 0; round < rounds; round++)
        {
            var rule = DeadLetters($"round-{round}");
            var before = await DeadLetterAsync(s.Store);
            await s.SettleAsync();
            var starts = await AtOnceAsync(4, n => stores[n % stores.Count].EvaluateNotificationRuleAsync(lease.Token, Evaluation(rule), Ct));
            starts.Count(r => r!.Started).Should().Be(1, "round {0}: one of the first evaluations made at once recorded the version", round);
            starts.Should().OnlyContain(r => r!.Deliveries.Count == 0, "round {0}: job {1} is before the start", round, before);

            var ids = new List<JobId>();
            for (var n = 0; n < 1 + (round % 3); n++)
            {
                ids.Add(await DeadLetterAsync(s.Store));
            }

            await s.SettleAsync();
            var results = await AtOnceAsync(4, n => stores[n % stores.Count].EvaluateNotificationRuleAsync(lease.Token, Evaluation(rule, maxFirings: 1 + (n % 2)), Ct));
            results.SelectMany(r => Subjects(r!)).Should().BeEquivalentTo(
                ids.Select(id => id.Value).Take(results.Sum(r => r!.Deliveries.Count)), "round {0}: no event was delivered twice", round);
            while ((await s.EvaluateAsync(lease, rule)).More)
            {
            }

            (await s.DeliveriesAsync()).Where(d => d.Rule == rule.Name).Select(d => d.Subject).Should().BeEquivalentTo(
                ids.Select(id => id.Value), "round {0}: every event after the start is delivered once", round);
        }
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
