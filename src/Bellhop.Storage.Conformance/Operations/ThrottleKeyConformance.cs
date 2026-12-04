using Bellhop.Storage.Conformance.Jobs;
using static Bellhop.Storage.Conformance.Checks.ThrottleKeyStoreChecks;

namespace Bellhop.Storage.Conformance.Operations;

/// <summary>
/// The throttle keys as the dashboard's throttles page reads them: every key with a setting or a processing holder,
/// ascending ordinally and paged by key, with its settings, its holders of every namespace counted, the namespace's own
/// listed by id up to the most listed, and the namespace's enqueued jobs waiting for it and since when.
/// </summary>
public abstract class ThrottleKeyConformance : StoreConformance
{
    /// <summary>
    /// Every key with a concurrency Max, a rate limit or a processing holder is listed, ordinally by key with keys
    /// differing in case apart, with its settings as set; a removed setting and a key only waited for are not, and a job
    /// started under a rate-limit key holds nothing.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "TECH-31")]
    public Task EveryKeyWithASettingOrAHolder_IsListedInOrdinalOrder_WithItsSettings_AndNoOther() =>
        StoreCheckAsync(s => EveryKeyWithASettingOrAHolder_IsListedInOrdinalOrder_WithItsSettings_AndNoOtherAsync(s.Store));

    /// <summary>
    /// A key's Running counts its holders in every namespace, as its Max is judged across them, while its holders and its
    /// waiting jobs are the reading namespace's own; a key only another namespace's job holds is listed in each.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(NamespaceConformance.Pairs), MemberType = typeof(NamespaceConformance))]
    public Task Running_CountsTheHoldersOfEveryNamespace_AndHoldersAndWaitingOnlyTheStoresOwn(string a, string b) =>
        StoreCheckAsync(
            async s => await Running_CountsTheHoldersOfEveryNamespace_AndHoldersAndWaitingOnlyTheStoresOwnAsync(
                await s.ForNamespaceAsync(a, Ct), await s.ForNamespaceAsync(b, Ct), s.TimeResolution),
            StoreCapabilities.Namespaces);

    /// <summary>
    /// The holders listed are the first <see cref="Throttling.ThrottleKeyState.MaxListedHolders"/> by id, ascending
    /// ordinally, and Running counts them all.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "TECH-31")]
    public Task Holders_AreTheNamespacesHoldersAscendingById_AtMostTheListedMost_AndRunningCountsThemAll() =>
        StoreCheckAsync(s => Holders_AreTheNamespacesHoldersAscendingById_AtMostTheListedMost_AndRunningCountsThemAllAsync(s.Store));

    /// <summary>
    /// Waiting counts the enqueued jobs of the key and no scheduled, failed, dead-lettered or cancelled one, and
    /// WaitingSince is when the longest-waiting of them last entered Enqueued: a requeued job from its requeue, not its
    /// creation; null when none waits.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "TECH-31")]
    public Task Waiting_CountsTheEnqueuedJobsOfTheKey_AndWaitingSinceIsWhenTheLongestWaitingOneEnteredEnqueued() =>
        StoreCheckAsync(Waiting_CountsTheEnqueuedJobsOfTheKey_AndWaitingSinceIsWhenTheLongestWaitingOneEnteredEnqueuedAsync);

    /// <summary>A key with neither a setting nor a holder is not listed, however many jobs wait for it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "TECH-31")]
    public Task AKeyWithNeitherASettingNorAHolder_IsNotListed_HoweverManyWait() =>
        StoreCheckAsync(s => AKeyWithNeitherASettingNorAHolder_IsNotListed_HoweverManyWaitAsync(s.Store));

    /// <summary>
    /// Reading on after the last key of each read gives every key once, ordinally, whatever the count; a cursor need not be
    /// a listed key.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "TECH-31")]
    public Task PagingByTheLastKey_ReturnsEveryKeyOnce_InOrdinalOrder_WhateverTheCount() =>
        StoreCheckAsync(s => PagingByTheLastKey_ReturnsEveryKeyOnce_InOrdinalOrder_WhateverTheCountAsync(s.Store));

    /// <summary>
    /// Counts outside 1 to 1000, cursors no store can keep as a key, and cancelled calls are refused with the documented
    /// exception, and change nothing.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "TECH-31")]
    public Task InvalidArguments_AndCancelledCalls_AreRefusedWithTheDocumentedException_AndChangeNothing() =>
        StoreCheckAsync(s => InvalidArguments_AndCancelledCalls_AreRefusedWithTheDocumentedException_AndChangeNothingAsync(s.Store));
}
