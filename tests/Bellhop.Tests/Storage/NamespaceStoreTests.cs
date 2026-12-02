using Bellhop.Jobs;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.NamespaceStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps jobs and what belongs to them per namespace, and shares the rest by name: the checks are
/// shared with the PostgreSQL store's tests, see <see cref="NamespaceStoreChecks"/>, and each runs with two namespaces
/// other than the default and with the default one on either side. The cases after them are about ForNamespace itself.
/// </summary>
public sealed class NamespaceStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> Pairs => new()
    {
        { "orders", "billing" },
        { StoreNamespace.Default, "billing" },
        { "orders", StoreNamespace.Default },
    };

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "INV-103")]
    [MemberData(nameof(Pairs))]
    public Task AWorkerOfA_ClaimsNoJobOfB_FromTheSameQueueAndName_WhileBsWorkerClaimsThemAll(string a, string b) =>
        RunAsync(a, b, AWorkerOfA_ClaimsNoJobOfB_FromTheSameQueueAndName_WhileBsWorkerClaimsThemAllAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task ReadsById_OfBsJobs_AnswerInAAsForAnIdNeverCreated(string a, string b) =>
        RunAsync(a, b, ReadsById_OfBsJobs_AnswerInAAsForAnIdNeverCreatedAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task ListsAndCounts_OfA_HoldOnlyAsOwnJobs_AndBsOnlyBs(string a, string b) =>
        RunAsync(a, b, ListsAndCounts_OfA_HoldOnlyAsOwnJobs_AndBsOnlyBsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task WritesById_OfBsJobs_FromA_AnswerAsForAnUnknownId_AndLeaveThemAsTheyWere(string a, string b) =>
        RunAsync(a, b, WritesById_OfBsJobs_FromA_AnswerAsForAnUnknownId_AndLeaveThemAsTheyWereAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task AContinuationInA_OfBsParent_IsRefusedAsUnknown_AndAsParentResolvesOnlyAsContinuations(string a, string b) =>
        RunAsync(a, b, AContinuationInA_OfBsParent_IsRefusedAsUnknown_AndAsParentResolvesOnlyAsContinuationsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task ABatchOfB_IsUnknownToA_AndAsMembersMoveOnlyAsBatch(string a, string b) =>
        RunAsync(a, b, ABatchOfB_IsUnknownToA_AndAsMembersMoveOnlyAsBatchAsync);

    [Theory]
    [Trait("Req", "INV-100")]
    [Trait("Req", "INV-125")]
    [MemberData(nameof(Pairs))]
    public Task AUniqueKey_IsHeldOncePerNamespace_SoBothHoldItAtOnce_AndEachSeesOnlyItsOwnHolder(string a, string b) =>
        RunAsync(a, b, AUniqueKey_IsHeldOncePerNamespace_SoBothHoldItAtOnce_AndEachSeesOnlyItsOwnHolderAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task TheIndex_IsPerNamespace_SoAnEntryInA_IsNeitherFoundNorCountedInB(string a, string b) =>
        RunAsync(a, b, TheIndex_IsPerNamespace_SoAnEntryInA_IsNeitherFoundNorCountedInBAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task PromotionRecoveryAndTheSchedulingLag_OfA_NeitherSeeNorMoveBsJobs(string a, string b) =>
        RunAsync(a, b, PromotionRecoveryAndTheSchedulingLag_OfA_NeitherSeeNorMoveBsJobsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task NodesAndUnroutable_AreJudgedByTheNamespacesOwnNodes_AndNeitherSweepNorReturnTouchesTheOther(string a, string b) =>
        RunAsync(a, b, NodesAndUnroutable_AreJudgedByTheNamespacesOwnNodes_AndNeitherSweepNorReturnTouchesTheOtherAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task RetentionOfA_RemovesOnlyAsFinishedJobsAndBatches_AndLeavesBs(string a, string b) =>
        RunAsync(a, b, RetentionOfA_RemovesOnlyAsFinishedJobsAndBatches_AndLeavesBsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task JobIds_AreUniqueAcrossNamespaces_AndBulkAndChainCreatesLandInTheCreatingNamespace(string a, string b) =>
        RunAsync(a, b, JobIds_AreUniqueAcrossNamespaces_AndBulkAndChainCreatesLandInTheCreatingNamespaceAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task QueuePausesAndConcurrencyLimits_AreShared_SoAsStopOrLimitBs_CountingBothNamespacesJobs(string a, string b) =>
        RunAsync(a, b, QueuePausesAndConcurrencyLimits_AreShared_SoAsStopOrLimitBs_CountingBothNamespacesJobsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task TheMaintenancePause_IsShared_SoASetsItForB(string a, string b) =>
        RunAsync(a, b, TheMaintenancePause_IsShared_SoASetsItForBAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task Throttles_AreShared_AKeysMaxCountsBothNamespacesJobs_AndARateLimitBothNamespacesStarts(string a, string b) =>
        RunAsync(a, b, Throttles_AreShared_AKeysMaxCountsBothNamespacesJobs_AndARateLimitBothNamespacesStartsAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task TheNotificationLease_RulesAndDeliveries_AreShared_SoALeaseHeldInOneBlocksTheOther(string a, string b) =>
        RunAsync(a, b, TheNotificationLease_RulesAndDeliveries_AreShared_SoALeaseHeldInOneBlocksTheOtherAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task RecurringJobs_ArePerNamespace_InReadsDueOccurrencesOutcomesAndWrites_AndTheirOccurrencesAreJobsOfTheirNamespace(string a, string b) =>
        RunAsync(a, b, RecurringJobs_ArePerNamespace_InReadsDueOccurrencesOutcomesAndWrites_AndTheirOccurrencesAreJobsOfTheirNamespaceAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task RecurringJobNames_AreUniqueAcrossTheStore_SoAAddingANameBHolds_ThrowsWithoutNamingBsNamespace_UntilBRemovesIt(string a, string b) =>
        RunAsync(a, b, (x, y, ct) => RecurringJobNames_AreUniqueAcrossTheStore_SoAAddingANameBHolds_ThrowsWithoutNamingBsNamespace_UntilBRemovesItAsync(x, y, b, ct));

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task ALateJobOfAnOccurrenceFromBeforeTheNameMovedToB_LeavesBsLastOutcome_AndAReadsNone(string a, string b) =>
        RunAsync(a, b, ALateJobOfAnOccurrenceFromBeforeTheNameMovedToB_LeavesBsLastOutcome_AndAReadsNoneAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(Pairs))]
    public Task TagsAndCorrelationIds_StayWithinTheNamespace_InEveryCreateFilterAndIndex(string a, string b) =>
        RunAsync(a, b, TagsAndCorrelationIds_StayWithinTheNamespace_InEveryCreateFilterAndIndexAsync);

    [Theory]
    [Trait("Req", "INV-125")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [MemberData(nameof(Pairs))]
    public Task CapturedLogsAndProgress_OfBsJob_AreUnknownToA_AndEachRunWritesOnlyItsOwnNamespacesJob(string a, string b) =>
        RunAsync(a, b, CapturedLogsAndProgress_OfBsJob_AreUnknownToA_AndEachRunWritesOnlyItsOwnNamespacesJobAsync);

    [Fact]
    [Trait("Req", "TECH-31")]
    public void ForNamespace_GivesOneViewPerName_TheConstructedStoreForTheDefault_AndTheSameFamilyFromAnyView()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));

        var orders = root.ForNamespace("orders");
        var billing = root.ForNamespace("billing");

        orders.Should().NotBeSameAs(root);
        billing.Should().NotBeSameAs(orders);
        root.ForNamespace("orders").Should().BeSameAs(orders, "a namespace has one view");
        root.ForNamespace(StoreNamespace.Default).Should().BeSameAs(root, "the constructed store is the default namespace's");
        orders.ForNamespace("orders").Should().BeSameAs(orders, "a view is its own namespace's store");
        orders.ForNamespace(StoreNamespace.Default).Should().BeSameAs(root, "every view is over the same contents");
        orders.ForNamespace("billing").Should().BeSameAs(billing);
        var late = billing.ForNamespace("audit");
        root.ForNamespace("audit").Should().BeSameAs(late, "a namespace first used from any view is the family's");
        new InMemoryJobStore(new ManualClock(JobNode.Start)).ForNamespace("orders").Should().NotBeSameAs(orders, "another store is other contents");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "INV-125")]
    public async Task Views_ShareTheClockTheIdCounterAndTheCapabilities_ButEachReadsOnlyItsOwnJobs()
    {
        var clock = new ManualClock(JobNode.Start);
        var root = new InMemoryJobStore(clock);
        var orders = root.ForNamespace("orders");

        var inDefault = (await root.CreateJobAsync(new NewJob("PlainJob", Payload("default", 1), "q"), "client", Ct)).JobId;
        var inOrders = (await orders.CreateJobAsync(new NewJob("Other", Payload("orders", 1), "r"), "client", Ct)).JobId;

        (inDefault, inOrders).Should().Be((Payloads.NthId(1), Payloads.NthId(2)), "the views count ids together, so an id never repeats");
        (await root.GetJobAsync(inOrders, Ct)).Should().BeNull();
        (await orders.GetJobAsync(inDefault, Ct)).Should().BeNull();
        root.ListJobs().Should().ContainSingle().Which.Name.Should().Be("PlainJob");
        orders.ListJobs().Should().ContainSingle().Which.Name.Should().Be("Other");
        (await orders.GetUtcNowAsync(Ct)).Should().Be(clock.Now, "a view keeps the store's clock");
        clock.Now += TimeSpan.FromHours(1);
        (await orders.GetUtcNowAsync(Ct)).Should().Be(clock.Now);
        (await orders.GetCapabilitiesAsync(Ct)).Should().HaveFlag(StoreCapabilities.Namespaces);
        (await root.GetCapabilitiesAsync(Ct)).Should().HaveFlag(StoreCapabilities.Namespaces);
    }

    [Theory]
    [Trait("Req", "TECH-31")]
    [InlineData("")]
    [InlineData("Orders")]
    [InlineData("1orders")]
    [InlineData("_orders")]
    [InlineData("orders-eu")]
    [InlineData("orders eu")]
    [InlineData("orders\n")]
    [InlineData("ordérs")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")]
    public void ForNamespace_OfAnInvalidName_ThrowsArgumentException_AndBindsNothing(string name)
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));

        var thrown = FluentActions.Invoking(() => root.ForNamespace(name)).Should().Throw<ArgumentException>();

        thrown.Which.ParamName.Should().Be("namespaceName");
        thrown.Which.Message.Should().Contain("1 to 32 lowercase letters a-z, digits 0-9 or underscores, starting with a letter");
        StoreNamespace.IsValid(name).Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "TECH-31")]
    [InlineData("a")]
    [InlineData("orders_2")]
    [InlineData("abcdefghijklmnopqrstuvwxyz012345")]
    public void ForNamespace_OfAValidName_UpToTheLongest_BindsIt(string name)
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));

        root.ForNamespace(name).Should().NotBeSameAs(root);
        name.Length.Should().BeLessThanOrEqualTo(StoreNamespace.MaxLength);
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public void ForNamespace_OfNull_ThrowsArgumentNullException()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));

        FluentActions.Invoking(() => root.ForNamespace(null!)).Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("namespaceName");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public async Task NamespacesBoundFromSeveralThreadsAtOnce_AreOneViewPerName()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
        string[] names = ["n0", "n1", "n2", "n3"];
        using var start = new Barrier(16);

        var bound = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(
            () =>
            {
                start.SignalAndWait(Ct);
                var source = i % 2 == 0 ? root : root.ForNamespace("n0");
                return (Name: names[i % names.Length], Store: source.ForNamespace(names[i % names.Length]));
            },
            Ct)));

        foreach (var group in bound.GroupBy(o => o.Name))
        {
            group.Select(o => o.Store).Distinct().Should().ContainSingle("namespace {0} has one view", group.Key);
        }

        bound.Select(o => o.Store).Distinct().Should().HaveCount(names.Length);
    }

    private static Task RunAsync(string a, string b, Func<IJobStore, IJobStore, CancellationToken, Task> check)
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
        return check(root.ForNamespace(a), root.ForNamespace(b), Ct);
    }

    private static Task RunAsync(string a, string b, Func<IJobStore, IJobStore, Func<TimeSpan, Task>, CancellationToken, Task> check)
    {
        var clock = new ManualClock(JobNode.Start);
        var root = new InMemoryJobStore(clock);
        return check(
            root.ForNamespace(a),
            root.ForNamespace(b),
            time =>
            {
                clock.Now += time;
                return Task.CompletedTask;
            },
            Ct);
    }
}
