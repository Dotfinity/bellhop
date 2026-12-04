using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Storage.Conformance.Notifications;

/// <summary>
/// Alert rule evaluations as the notification lease moves between nodes: a handover after a pause, two versions of one
/// name alternating, evaluations made at once, and seeded random runs of lease moves, pauses, crashes and rule edits.
/// </summary>
public abstract class NotificationEvaluationRaceConformance : StoreConformance
{
    /// <summary>
    /// A handover at the store: a1 holds the lease and delivers e1; a1 pauses past LeaseDuration and e2 is dead-lettered while
    /// no node holds the lease; a2 takes it and delivers e2, not e1 again. a1's evaluation under its old token, landing
    /// after a2's, returns null and changes nothing; once a1 takes the lease back, its evaluation creates nothing for either.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "SCN-406")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-12")]
    public Task ALeaseHandoverAfterAPause_NeitherRepeatsNorLosesADeadLetter_AndThePausedHoldersStaleEvaluationChangesNothing() =>
        EvaluationCheckAsync(NotificationEvaluationRaceChecks.ALeaseHandoverAfterAPause_NeitherRepeatsNorLosesADeadLetter_AndThePausedHoldersStaleEvaluationChangesNothingAsync);

    /// <summary>
    /// A tolerance edit in a rolling deploy: a1 runs one version, a2 the other, both watching the misses, and the lease
    /// moves between them round after round while misses happen at every point between: each miss is delivered exactly
    /// once for the name, whichever version found it.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-403")]
    public Task TwoVersionsOfOneName_AlternatingAsTheLeaseMoves_DeliverEachEventOnce() =>
        EvaluationCheckAsync(s => NotificationEvaluationRaceChecks.TwoVersionsOfOneName_AlternatingAsTheLeaseMoves_DeliverEachEventOnceAsync(s, RaceRoundCount));

    /// <summary>Evaluations at once deliver each event once, and start a version once.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    public Task EvaluationsAtOnce_DeliverEachEventOnce_AndStartAVersionOnce() =>
        StoreCheckAsync(async store =>
        {
            // Another node's store of the default namespace and, where the store has them, one bound to another namespace,
            // since the lease and the rules belong to no namespace.
            var stores = (await NodesAsync(store, 2)).ToList();
            if ((await store.Store.GetCapabilitiesAsync(Ct)).HasFlag(StoreCapabilities.Namespaces))
            {
                stores.Add(await store.ForNamespaceAsync("other", Ct));
            }

            await NotificationEvaluationRaceChecks.EvaluationsAtOnce_DeliverEachEventOnce_AndStartAVersionOnceAsync(
                new ConformanceEvaluationStore(store), stores, RaceRoundCount);
        });

    /// <summary>Seeded random runs of lease handovers, pauses, crashes and rule edits deliver each event once per rule name, and everything a version owes once it is configured for good.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-12")]
    public async Task ARandomRunOfHandoversPausesCrashesAndRuleEdits_DeliversEachEventOncePerName_AndEverythingAVersionOwesOnceItIsConfiguredForGood()
    {
        const int steps = 200;
        var seen = new Dictionary<string, int>();
        for (var seed = 0; seed < RandomRunCount; seed++)
        {
            await EvaluationCheckAsync(s => AlertEventsPropertyRun.RunAsync(s, seed, steps, seen));
        }

        // Each move must come up often enough to be tested; the bounds grow with the steps run, at the rates per step that
        // 40 runs of 200 steps are held to.
        var total = RandomRunCount * steps;
        var summary = string.Join(", ", seen.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => $"{m.Key}: {m.Value}"));
        foreach (var move in new[] { "refused for its token", "version started", "page full", "dead-lettered again", "missed", "crashed", "removed", "paused past the lease" })
        {
            seen.GetValueOrDefault(move).Should().BeGreaterThan(total / 160, "the run must exercise \"{0}\" ({1})", move, summary);
        }

        seen.GetValueOrDefault("version came back").Should().BeGreaterThan(total / 800, "edits must be rolled back while the other version owes events ({0})", summary);
        seen.GetValueOrDefault("owed and delivered").Should().BeGreaterThan(total / 40, summary);
    }
}
