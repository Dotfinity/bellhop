using static Bellhop.Storage.Conformance.Checks.UniqueKeyRaceChecks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// Unique keys under concurrency: creates, reschedules and requeues with one key from several nodes at once leave exactly
/// one active job holding it, every other answer names that job, and the key is free again once the holder finishes.
/// </summary>
public abstract class UniqueKeyConformance : StoreConformance
{
    /// <summary>
    /// Many creates with one key on several nodes at once, under every policy and no time, store one job, and every other
    /// answer is a duplicate naming it; once it is cancelled, succeeds, is dead-lettered or deleted, the key is free again.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-31")]
    public Task ManyCreatesWithOneKey_StoreOneJob_EveryOtherAnswerNamesIt_AndTheKeyIsFreeOnceItFinishes() =>
        StoreCheckAsync(async s =>
            await ManyCreatesWithOneKey_StoreOneJob_EveryOtherAnswerNamesIt_AndTheKeyIsFreeOnceItFinishesAsync(s, await NodesAsync(s, 4), callers: 12, RaceRoundCount));

    /// <summary>
    /// Many schedules with one key under ReplaceSchedule on several nodes at once store one scheduled job, and every other
    /// answer reschedules it.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-151")]
    public Task ManySchedulesWithOneKeyUnderReplaceSchedule_StoreOneScheduledJob_AndEveryOtherAnswerReschedulesIt() =>
        StoreCheckAsync(async s =>
            await ManySchedulesWithOneKeyUnderReplaceSchedule_StoreOneScheduledJob_AndEveryOtherAnswerReschedulesItAsync(s, await NodesAsync(s, 4), callers: 12, RaceRoundCount));

    /// <summary>
    /// Requeues of a finished job holding a key and creates with its key, on several nodes at once, make exactly one job
    /// active, and every other answer names it.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "INV-129")]
    [Trait("Req", "REQ-150")]
    public Task RequeuesAndCreatesWithOneKeyAtOnce_MakeExactlyOneJobActive() =>
        StoreCheckAsync(async s => await RequeuesAndCreatesWithOneKeyAtOnce_MakeExactlyOneJobActiveAsync(s, await NodesAsync(s, 4), callers: 12, RaceRoundCount));
}
