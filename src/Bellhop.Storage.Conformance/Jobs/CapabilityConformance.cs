using static Bellhop.Storage.Conformance.Checks.CapabilityChecks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// The optional capabilities <see cref="StoreCapabilities.TransactionalEnqueue"/> and
/// <see cref="StoreCapabilities.PushNotifications"/>: each check of what a store with one does is skipped for a store
/// without it, and each check of what a store without one does is skipped for a store with it.
/// </summary>
/// <remarks>
/// The transaction checks begin their transactions through <see cref="ConformanceStore.BeginTransactionAsync"/>, which a
/// store with transactional enqueue overrides.
/// </remarks>
public abstract class CapabilityConformance : StoreConformance
{
    /// <summary>A job created in a transaction is neither read nor claimed until the transaction commits, and exists once it does.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "TECH-33")]
    public Task AJobCreatedInATransaction_ExistsOnlyOnceTheTransactionCommits() =>
        StoreCheckAsync(AJobCreatedInATransaction_ExistsOnlyOnceTheTransactionCommitsAsync, StoreCapabilities.TransactionalEnqueue);

    /// <summary>A job created in a transaction that rolls back leaves nothing, and its unique key is free.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-33")]
    public Task AJobCreatedInATransactionThatRollsBack_LeavesNothing_AndItsKeyIsFree() =>
        StoreCheckAsync(AJobCreatedInATransactionThatRollsBack_LeavesNothing_AndItsKeyIsFreeAsync, StoreCapabilities.TransactionalEnqueue);

    /// <summary>A create refused in a transaction for a held key leaves the transaction usable, and nothing of the job.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-33")]
    public Task ADuplicateRefusedInATransaction_LeavesTheTransactionUsable() =>
        StoreCheckAsync(ADuplicateRefusedInATransaction_LeavesTheTransactionUsableAsync, StoreCapabilities.TransactionalEnqueue);

    /// <summary>A store without transactional enqueue refuses a create in a transaction as not supported, and stores nothing.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-33")]
    public Task CreatingInATransaction_WithoutTheCapability_IsNotSupported_AndStoresNothing() =>
        StoreCheckAsync(async s =>
        {
            await RequireWithoutAsync(s, StoreCapabilities.TransactionalEnqueue, Ct);
            await CreatingInATransaction_WithoutTheCapability_IsNotSupported_AndStoresNothingAsync(s);
        });

    /// <summary>
    /// A wait for work on one node ends once another node creates a job, round after round; a minute bounds a wait that
    /// never ends.
    /// </summary>
    [Fact(Timeout = 60_000)]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-33")]
    [Trait("Req", "TECH-31")]
    public Task AWaitForWork_EndsWhenAnotherNodeCreatesAJob() =>
        StoreCheckAsync(async s => await AWaitForWork_EndsWhenAnotherNodeCreatesAJobAsync(await NodesAsync(s, 2), rounds: 3), StoreCapabilities.PushNotifications);

    /// <summary>A wait for work on a store without push notifications does not end when another node creates a job, only when cancelled.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-33")]
    [Trait("Req", "REQ-103")]
    public Task AWaitForWork_WithoutPushNotifications_EndsOnlyWhenItIsCancelled() =>
        StoreCheckAsync(async s =>
        {
            await RequireWithoutAsync(s, StoreCapabilities.PushNotifications, Ct);
            await AWaitForWork_WithoutPushNotifications_EndsOnlyWhenItIsCancelledAsync(await NodesAsync(s, 2));
        });

    /// <summary>A wait for work with a cancelled token throws, with or without push notifications.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    public Task AWaitForWork_WithACancelledToken_Throws() =>
        StoreCheckAsync(s => AWaitForWork_WithACancelledToken_ThrowsAsync(s.Store));
}
