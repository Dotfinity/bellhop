using Bellhop.Storage;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The in-memory store's rule evaluations as the lease moves between alerts nodes, on a manual clock: the handover of
/// a handover after a pause, a paused holder's stale evaluation, two versions of one name alternating, evaluations made at once, and a
/// seeded random run of lease moves, pauses, crashes and rule edits. The checks are shared with the PostgreSQL store, see
/// <see cref="NotificationEvaluationRaceChecks"/> and <see cref="AlertEventsPropertyRun"/>.
/// </summary>
public sealed class NotificationEvaluationRaceTests
{
    [Fact]
    [Trait("Req", "SCN-406")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-12")]
    public Task ALeaseHandoverAfterAPause_NeitherRepeatsNorLosesADeadLetter_AndThePausedHoldersStaleEvaluationChangesNothing() =>
        NotificationEvaluationRaceChecks.ALeaseHandoverAfterAPause_NeitherRepeatsNorLosesADeadLetter_AndThePausedHoldersStaleEvaluationChangesNothingAsync(
            new MemoryEvaluationStore());

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "REQ-403")]
    public Task TwoVersionsOfOneName_AlternatingAsTheLeaseMoves_DeliverEachEventOnce() =>
        NotificationEvaluationRaceChecks.TwoVersionsOfOneName_AlternatingAsTheLeaseMoves_DeliverEachEventOnceAsync(new MemoryEvaluationStore(), rounds: 24);

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    public Task EvaluationsAtOnce_DeliverEachEventOnce_AndStartAVersionOnce()
    {
        var s = new MemoryEvaluationStore();
        return NotificationEvaluationRaceChecks.EvaluationsAtOnce_DeliverEachEventOnce_AndStartAVersionOnceAsync(
            s, [s.Store, s.Memory.ForNamespace("other")], rounds: 40);
    }

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-413")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-12")]
    public async Task ARandomRunOfHandoversPausesCrashesAndRuleEdits_DeliversEachEventOncePerName_AndEverythingAVersionOwesOnceItIsConfiguredForGood()
    {
        var seen = new Dictionary<string, int>();
        for (var seed = 0; seed < 40; seed++)
        {
            await AlertEventsPropertyRun.RunAsync(new MemoryEvaluationStore(), seed, 200, seen);
        }

        var summary = string.Join(", ", seen.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => $"{m.Key}: {m.Value}"));
        foreach (var move in new[] { "refused for its token", "version started", "page full", "dead-lettered again", "missed", "crashed", "removed", "paused past the lease" })
        {
            seen.GetValueOrDefault(move).Should().BeGreaterThan(50, "the run must exercise \"{0}\" ({1})", move, summary);
        }

        seen.GetValueOrDefault("version came back").Should().BeGreaterThan(10, "edits must be rolled back while the other version owes events ({0})", summary);

        seen.GetValueOrDefault("owed and delivered").Should().BeGreaterThan(200, summary);
    }
}
