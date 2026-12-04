using static Bellhop.Storage.Conformance.Checks.RecurringTriggerChecks;

namespace Bellhop.Storage.Conformance.Recurring;

/// <summary>
/// Recurring triggers under concurrency, judged by the store's time: triggers of one due instant from several nodes land
/// once through the compare-and-set, a stale read or the maintenance pause makes a write lose, and the sweeps beside
/// them, starting waiting occurrences and removing expired miss records, do each piece of work once however many nodes
/// run them.
/// </summary>
/// <remarks>The checks need a store that keeps occurrences; one that keeps no miss records skips the check of their removal.</remarks>
public abstract class RecurringTriggerConformance : StoreConformance
{
    /// <summary>
    /// Triggers prepared from several nodes' reads of one due instant land once, round after round: the instant gets one
    /// occurrence with one job, and the next run moves on.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "SCN-200")]
    [Trait("Req", "INV-203")]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-216")]
    public Task TriggersFromManyNodesForOneDueInstant_LandOnce_WithOneOccurrenceAndOneJob() =>
        StoreCheckAsync(async s => await TriggersFromManyNodesForOneDueInstant_LandOnce_WithOneOccurrenceAndOneJobAsync(s, await NodesAsync(s, 4), callers: 8, RaceRoundCount));

    /// <summary>A trigger, a pause and a removal from a stale read lose and change nothing, even once the next instant is due.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "SCN-200")]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    public Task WritesFromAStaleRead_LoseTheCompareAndSet_AndChangeNothing() =>
        StoreCheckAsync(WritesFromAStaleRead_LoseTheCompareAndSet_AndChangeNothingAsync);

    /// <summary>
    /// A trigger lands nothing while the maintenance pause is on and lands once it is off; a write that is no trigger lands
    /// while it is on.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-210")]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    public Task ATrigger_WhileTheMaintenancePauseIsOn_ChangesNothing_AndLandsOnceItIsOff() =>
        StoreCheckAsync(ATrigger_WhileTheMaintenancePauseIsOn_ChangesNothing_AndLandsOnceItIsOffAsync);

    /// <summary>
    /// Waiting occurrences started from several nodes at once start once each, one at a time, in the order they were
    /// created, each with one job.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "TECH-31")]
    public Task ManyNodesStartingWaitingOccurrencesAtOnce_StartEachOnce_InTheOrderTheyWereCreated() =>
        StoreCheckAsync(async s =>
            await ManyNodesStartingWaitingOccurrencesAtOnce_StartEachOnce_InTheOrderTheyWereCreatedAsync(s, await NodesAsync(s, 4), callers: 8, RaceRoundCount));

    /// <summary>
    /// Expired miss records removed from several nodes at once are removed once each, and a record not yet expired stays.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "TECH-31")]
    public Task ManyNodesRemovingExpiredMissesAtOnce_RemoveEachOnce_AndKeepTheOnesNotExpired() =>
        StoreCheckAsync(async s =>
            await ManyNodesRemovingExpiredMissesAtOnce_RemoveEachOnce_AndKeepTheOnesNotExpiredAsync(s, await NodesAsync(s, 4), callers: 8, missesPerRound: 6, RaceRoundCount));
}
