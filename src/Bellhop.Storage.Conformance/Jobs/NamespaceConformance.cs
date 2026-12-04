using static Bellhop.Storage.Conformance.Checks.NamespaceStoreChecks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// Namespaces, for a store that reports <see cref="StoreCapabilities.Namespaces"/>: jobs and what belongs to them are kept
/// per namespace, and the rest is shared by name. Each check runs with two namespaces other than the default, and with
/// the default one on either side.
/// </summary>
public abstract class NamespaceConformance : StoreConformance
{
    /// <summary>The two namespaces a check runs with: A, then B.</summary>
    public static TheoryData<string, string> Pairs => new()
    {
        { "orders", "billing" },
        { StoreNamespace.Default, "billing" },
        { "orders", StoreNamespace.Default },
    };

    private Task NamespacesCheckAsync(string a, string b, Func<IJobStore, IJobStore, CancellationToken, Task> check) =>
        StoreCheckAsync(async s => await check(await s.ForNamespaceAsync(a, Ct), await s.ForNamespaceAsync(b, Ct), Ct), StoreCapabilities.Namespaces);

    // A check that reads a delivery as due right after creating it, both by the store's time, runs on frozen time, and is
    // given the store's ClockStepBack and a way to pass it for a clock that cannot be frozen.
    private Task FrozenNamespacesCheckAsync(
        string a, string b, Func<IJobStore, IJobStore, TimeSpan, Func<TimeSpan, Task>, CancellationToken, Task> check) =>
        StoreCheckAsync(
            async s =>
            {
                await s.FreezeTimeAsync(Ct);
                await check(await s.ForNamespaceAsync(a, Ct), await s.ForNamespaceAsync(b, Ct), s.ClockStepBack, time => s.PassTimeAsync(time, Ct), Ct);
            },
            StoreCapabilities.Namespaces);

    private Task NamespacesCheckAsync(string a, string b, Func<IJobStore, IJobStore, Func<TimeSpan, Task>, CancellationToken, Task> check) =>
        StoreCheckAsync(
            async s => await check(await s.ForNamespaceAsync(a, Ct), await s.ForNamespaceAsync(b, Ct), time => s.PassTimeAsync(time, Ct), Ct),
            StoreCapabilities.Namespaces);

    /// <summary>A worker of namespace A claims no job of B from the same queue and name, while B's worker claims them all.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "INV-103")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task AWorkerOfA_ClaimsNoJobOfB_FromTheSameQueueAndName_WhileBsWorkerClaimsThemAll(string a, string b) =>
        NamespacesCheckAsync(a, b, AWorkerOfA_ClaimsNoJobOfB_FromTheSameQueueAndName_WhileBsWorkerClaimsThemAllAsync);

    /// <summary>Reads by id of B's jobs answer in A as for an id never created.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task ReadsById_OfBsJobs_AnswerInAAsForAnIdNeverCreated(string a, string b) =>
        NamespacesCheckAsync(a, b, ReadsById_OfBsJobs_AnswerInAAsForAnIdNeverCreatedAsync);

    /// <summary>The lists and counts of A hold only A's own jobs, and B's only B's.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task ListsAndCounts_OfA_HoldOnlyAsOwnJobs_AndBsOnlyBs(string a, string b) =>
        NamespacesCheckAsync(a, b, ListsAndCounts_OfA_HoldOnlyAsOwnJobs_AndBsOnlyBsAsync);

    /// <summary>Writes by id of B's jobs from A answer as for an unknown id, and leave the jobs as they were.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task WritesById_OfBsJobs_FromA_AnswerAsForAnUnknownId_AndLeaveThemAsTheyWere(string a, string b) =>
        NamespacesCheckAsync(a, b, WritesById_OfBsJobs_FromA_AnswerAsForAnUnknownId_AndLeaveThemAsTheyWereAsync);

    /// <summary>A continuation in A of B's parent is refused as unknown, and A's parent resolves only A's continuations.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task AContinuationInA_OfBsParent_IsRefusedAsUnknown_AndAsParentResolvesOnlyAsContinuations(string a, string b) =>
        NamespacesCheckAsync(a, b, AContinuationInA_OfBsParent_IsRefusedAsUnknown_AndAsParentResolvesOnlyAsContinuationsAsync);

    /// <summary>A batch of B is unknown to A, and A's members move only A's batch.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task ABatchOfB_IsUnknownToA_AndAsMembersMoveOnlyAsBatch(string a, string b) =>
        NamespacesCheckAsync(a, b, ABatchOfB_IsUnknownToA_AndAsMembersMoveOnlyAsBatchAsync);

    /// <summary>A unique key is held once per namespace, so both hold it at once, and each sees only its own holder.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "INV-125")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task AUniqueKey_IsHeldOncePerNamespace_SoBothHoldItAtOnce_AndEachSeesOnlyItsOwnHolder(string a, string b) =>
        NamespacesCheckAsync(a, b, AUniqueKey_IsHeldOncePerNamespace_SoBothHoldItAtOnce_AndEachSeesOnlyItsOwnHolderAsync);

    /// <summary>The job index is per namespace, so an entry in A is neither found nor counted in B.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task TheIndex_IsPerNamespace_SoAnEntryInA_IsNeitherFoundNorCountedInB(string a, string b) =>
        NamespacesCheckAsync(a, b, TheIndex_IsPerNamespace_SoAnEntryInA_IsNeitherFoundNorCountedInBAsync);

    /// <summary>Promotion, recovery and the scheduling lag of A neither see nor move B's jobs.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task PromotionRecoveryAndTheSchedulingLag_OfA_NeitherSeeNorMoveBsJobs(string a, string b) =>
        NamespacesCheckAsync(a, b, PromotionRecoveryAndTheSchedulingLag_OfA_NeitherSeeNorMoveBsJobsAsync);

    /// <summary>The next due time a promotion in A reports is A's own, never that of B's jobs and retries due sooner.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task TheNextDueTime_OfA_NeverReportsBsJobs_ThoughTheyFallDueSooner(string a, string b) =>
        NamespacesCheckAsync(a, b, TheNextDueTime_OfA_NeverReportsBsJobs_ThoughTheyFallDueSoonerAsync);

    /// <summary>Nodes and unroutable jobs are judged by the namespace's own nodes, and neither the sweep nor the return touches the other namespace.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-124")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task NodesAndUnroutable_AreJudgedByTheNamespacesOwnNodes_AndNeitherSweepNorReturnTouchesTheOther(string a, string b) =>
        NamespacesCheckAsync(a, b, NodesAndUnroutable_AreJudgedByTheNamespacesOwnNodes_AndNeitherSweepNorReturnTouchesTheOtherAsync);

    /// <summary>Retention of A removes only A's finished jobs and batches, and leaves B's.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task RetentionOfA_RemovesOnlyAsFinishedJobsAndBatches_AndLeavesBs(string a, string b) =>
        NamespacesCheckAsync(a, b, RetentionOfA_RemovesOnlyAsFinishedJobsAndBatches_AndLeavesBsAsync);

    /// <summary>Job ids are unique across namespaces, and bulk and chain creates land in the creating namespace.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task JobIds_AreUniqueAcrossNamespaces_AndBulkAndChainCreatesLandInTheCreatingNamespace(string a, string b) =>
        NamespacesCheckAsync(a, b, JobIds_AreUniqueAcrossNamespaces_AndBulkAndChainCreatesLandInTheCreatingNamespaceAsync);

    /// <summary>Queue pauses and concurrency limits are shared, so A's stop or limit B's, counting both namespaces' jobs.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task QueuePausesAndConcurrencyLimits_AreShared_SoAsStopOrLimitBs_CountingBothNamespacesJobs(string a, string b) =>
        NamespacesCheckAsync(a, b, QueuePausesAndConcurrencyLimits_AreShared_SoAsStopOrLimitBs_CountingBothNamespacesJobsAsync);

    /// <summary>The maintenance pause is shared, so A sets it for B.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task TheMaintenancePause_IsShared_SoASetsItForB(string a, string b) =>
        NamespacesCheckAsync(a, b, TheMaintenancePause_IsShared_SoASetsItForBAsync);

    /// <summary>Throttles are shared: a key's maximum counts both namespaces' jobs, and a rate limit both namespaces' starts.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task Throttles_AreShared_AKeysMaxCountsBothNamespacesJobs_AndARateLimitBothNamespacesStarts(string a, string b) =>
        NamespacesCheckAsync(a, b, Throttles_AreShared_AKeysMaxCountsBothNamespacesJobs_AndARateLimitBothNamespacesStartsAsync);

    /// <summary>The notification lease, rules and deliveries are shared, so a lease held in one namespace blocks the other.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task TheNotificationLease_RulesAndDeliveries_AreShared_SoALeaseHeldInOneBlocksTheOther(string a, string b) =>
        FrozenNamespacesCheckAsync(a, b, TheNotificationLease_RulesAndDeliveries_AreShared_SoALeaseHeldInOneBlocksTheOtherAsync);

    /// <summary>Recurring jobs are per namespace in reads, due times, occurrences, outcomes and writes, and their occurrences are jobs of their namespace.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task RecurringJobs_ArePerNamespace_InReadsDueOccurrencesOutcomesAndWrites_AndTheirOccurrencesAreJobsOfTheirNamespace(string a, string b) =>
        NamespacesCheckAsync(a, b, RecurringJobs_ArePerNamespace_InReadsDueOccurrencesOutcomesAndWrites_AndTheirOccurrencesAreJobsOfTheirNamespaceAsync);

    /// <summary>Recurring job names are unique across the store, so A adding a name B holds throws without naming B's namespace, until B removes it.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task RecurringJobNames_AreUniqueAcrossTheStore_SoAAddingANameBHolds_ThrowsWithoutNamingBsNamespace_UntilBRemovesIt(string a, string b) =>
        NamespacesCheckAsync(a, b, (x, y, ct) => RecurringJobNames_AreUniqueAcrossTheStore_SoAAddingANameBHolds_ThrowsWithoutNamingBsNamespace_UntilBRemovesItAsync(x, y, b, ct));

    /// <summary>A late job of an occurrence from before the name moved to B leaves B's last outcome, and A reads none.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task ALateJobOfAnOccurrenceFromBeforeTheNameMovedToB_LeavesBsLastOutcome_AndAReadsNone(string a, string b) =>
        NamespacesCheckAsync(a, b, ALateJobOfAnOccurrenceFromBeforeTheNameMovedToB_LeavesBsLastOutcome_AndAReadsNoneAsync);

    /// <summary>Tags and correlation ids stay within the namespace in every create, filter and index.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task TagsAndCorrelationIds_StayWithinTheNamespace_InEveryCreateFilterAndIndex(string a, string b) =>
        NamespacesCheckAsync(a, b, TagsAndCorrelationIds_StayWithinTheNamespace_InEveryCreateFilterAndIndexAsync);

    /// <summary>The captured log and progress of B's job are unknown to A, and each run writes only its own namespace's job.</summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [MemberData(nameof(Pairs), MemberType = typeof(NamespaceConformance))]
    public Task CapturedLogsAndProgress_OfBsJob_AreUnknownToA_AndEachRunWritesOnlyItsOwnNamespacesJob(string a, string b) =>
        NamespacesCheckAsync(a, b, CapturedLogsAndProgress_OfBsJob_AreUnknownToA_AndEachRunWritesOnlyItsOwnNamespacesJobAsync);
}
