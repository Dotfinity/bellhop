using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store broken on purpose in one area fails the conformance suite: each test runs an area's suites on the in-memory
/// store through a plain forwarding decorator, where they pass, then through the decorator that breaks the area, where at
/// least one of their tests fails.
/// </summary>
public sealed class ConformanceMutationTests
{
    private static readonly TimeSpan _stepBack = TimeSpan.FromMilliseconds(50);

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-103")]
    public Task AClaimWithoutItsAtomicGuard_FailsTheClaimSuite() =>
        BrokenStoreFailsAsync(inner => new UnguardedClaimStore(inner), typeof(ClaimConformance), typeof(ClaimByIdConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-128")]
    public Task AStaleCancelAnsweredAsWritten_FailsTheClaimSuite() =>
        BrokenStoreFailsAsync(inner => new StaleCancelAcceptingStore(inner), typeof(ClaimConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-100")]
    public Task AUniqueKeyCheckedByReadingFirst_FailsTheUniqueKeySuite() =>
        BrokenStoreFailsAsync(inner => new ReadFirstUniqueKeyStore(inner), typeof(UniqueKeyConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "SCN-200")]
    public Task ATriggerWithoutTheCompareAndSet_FailsTheRecurringTriggerSuite() =>
        BrokenStoreFailsAsync(inner => new UncheckedTriggerStore(inner), typeof(RecurringTriggerConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-32")]
    public Task AnIndexThatLosesEntries_FailsTheIndexSuite() =>
        BrokenStoreFailsAsync(inner => new LossyIndexStore(inner), typeof(JobIndexConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-30")]
    public Task ParametersThatAreNotPersisted_FailTheParameterSuite() =>
        BrokenStoreFailsAsync(inner => new ParameterDroppingStore(inner), typeof(ParameterConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "INV-308")]
    public Task ARevokeThatIgnoresTheState_FailsTheApiKeySuite() =>
        BrokenStoreFailsAsync(inner => new StatelessRevokeStore(inner), typeof(ApiKeyConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-343")]
    public Task ASampleRemovalThatIgnoresItsTime_FailsTheNodeSampleSuite() =>
        BrokenStoreFailsAsync(inner => new AgelessSampleRemovalStore(inner), typeof(NodeSampleConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-323")]
    public Task ARecordThatRemovesBeforeItInserts_FailsTheLaunchSuite() =>
        BrokenStoreFailsAsync(inner => new LateInsertKeepStore(inner), typeof(LaunchConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    public Task APromotionThatNeverReportsTheNextDueTime_FailsThePromotionSuite() =>
        BrokenStoreFailsAsync(inner => new SilentNextDueStore(inner), typeof(PromotionConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    public Task APromotionThatIgnoresItsLookAhead_FailsThePromotionSuite() =>
        BrokenStoreFailsAsync(inner => new UnboundedLookAheadStore(inner), typeof(PromotionConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-125")]
    public Task ANextDueTimeThatCountsOtherNamespacesJobs_FailsTheNamespaceSuite() =>
        BrokenStoreFailsAsync(inner => new OtherNamespacesNextDueStore(inner), typeof(NamespaceConformance));

    // A store that declares its clock can step back widens the clock checks by that much and no more: the suites the
    // allowance touches still pass on a sound store, and a next due time off by more than it still fails.
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    public Task ANextDueTimeMeasuredFromAClockBehindTheStores_FailsThePromotionSuite_OfAStoreWhoseClockStepsBack() =>
        BrokenStoreFailsAsync(
            inner => new LaggingNextDueStore(inner),
            _stepBack,
            typeof(PromotionConformance),
            typeof(NotificationConformance),
            typeof(NotificationCooldownConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "INV-125")]
    public Task ANextDueTimeThatCountsOtherNamespacesJobs_FailsTheNamespaceSuite_OfAStoreWhoseClockStepsBack() =>
        BrokenStoreFailsAsync(inner => new OtherNamespacesNextDueStore(inner), _stepBack, typeof(NamespaceConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-329")]
    public Task ALatestOccurrencesReadThatGivesTheOldestFirst_FailsTheRecurringHistorySuite() =>
        BrokenStoreFailsAsync(inner => new OldestFirstOccurrenceReadStore(inner), typeof(RecurringHistoryConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-329")]
    public Task ALatestOccurrencesReadThatGivesTheFirstAttempt_FailsTheRecurringHistorySuite() =>
        BrokenStoreFailsAsync(inner => new FirstAttemptOccurrenceReadStore(inner), typeof(RecurringHistoryConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-329")]
    public Task ALatestOccurrencesReadThatGivesOtherNamespacesOccurrences_FailsTheRecurringHistorySuite() =>
        BrokenStoreFailsAsync(inner => new OtherNamespacesOccurrenceReadStore(inner), typeof(RecurringHistoryConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-325")]
    public Task TagCountsWithTheOutcomesSwapped_FailTheTagSummarySuite() =>
        BrokenStoreFailsAsync(inner => new SwappedOutcomeTagStore(inner), typeof(TagSummaryConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-327")]
    public Task RunningCountedInOneNamespaceOnly_FailsTheThrottleKeySuite() =>
        BrokenStoreFailsAsync(inner => new NamespaceRunningStore(inner), typeof(ThrottleKeyConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "NFR-16")]
    public Task PagesThatPassOverTheFirstRecordAfterTheCursor_FailThePagedReadSuite() =>
        BrokenStoreFailsAsync(inner => new CursorSkippingStore(inner), typeof(PagedReadConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-235")]
    public Task AQueueThatHoldsOneOccurrenceTooMany_FailsTheOccurrenceSuite() =>
        BrokenStoreFailsAsync(inner => new OverfullQueueStore(inner), typeof(OccurrenceConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-237")]
    public Task AStopWriteThatRecordsOneReasonForEveryStop_FailsTheStoppedOccurrenceSuite() =>
        BrokenStoreFailsAsync(inner => new OneStopReasonStore(inner), typeof(StoppedOccurrenceConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-231")]
    public Task ALastOutcomeThatLeavesOutSkips_FailsTheLastOutcomeSuite() =>
        BrokenStoreFailsAsync(inner => new SkiplessLastOutcomeStore(inner), typeof(LastOutcomeConformance));

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-307")]
    public Task JobCountsThatIncludeTheWindowsStart_FailTheJobCountsSuite() =>
        BrokenStoreFailsAsync(inner => new InclusiveWindowCountsStore(inner), typeof(JobCountsConformance));

    private static Task BrokenStoreFailsAsync(Func<IJobStore, IJobStore> broken, params Type[] suites) =>
        BrokenStoreFailsAsync(broken, null, suites);

    private static async Task BrokenStoreFailsAsync(Func<IJobStore, IJobStore> broken, TimeSpan? clockStepBack, params Type[] suites)
    {
        var sound = await ConformanceRun.RunAsync(suites, inner => new ForwardingJobStore(inner), clockStepBack);
        var outcomes = await ConformanceRun.RunAsync(suites, broken, clockStepBack);

        var failed = outcomes.Where(o => o.Verdict == ConformanceVerdict.Failed).ToList();
        foreach (var failure in failed)
        {
            TestContext.Current.SendDiagnosticMessage(failure.ToString());
        }

        sound.Where(o => o.Verdict == ConformanceVerdict.Failed).Select(o => o.ToString()).Should()
            .BeEmpty("the suites pass on the in-memory store behind a decorator that changes nothing, so a failure below is the breakage");
        sound.Select(o => o.Verdict).Should().Contain(ConformanceVerdict.Passed);
        failed.Should().NotBeEmpty("a store broken in the area of {0} fails at least one of their tests", string.Join(", ", suites.Select(s => s.Name)));
    }
}
