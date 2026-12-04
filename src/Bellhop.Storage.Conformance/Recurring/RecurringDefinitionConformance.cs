using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Storage.Conformance.Recurring;

/// <summary>
/// A recurring job's validity window and configuration origin, kept with its definition by every write.
/// </summary>
public abstract class RecurringDefinitionConformance : StoreConformance
{
    /// <summary>The window and the configuration origin are kept by add, and read back by every read.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "TECH-31")]
    public Task TheWindowAndTheConfigurationOrigin_AreKeptByAdd_AndReadBackByEveryRead() =>
        StoreCheckAsync(s => RecurringDefinitionStoreChecks.TheWindowAndTheConfigurationOrigin_AreKeptByAdd_AndReadBackByEveryReadAsync(s.Store));

    /// <summary>The window survives a trigger write, and a write changes or clears it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-202")]
    [Trait("Req", "TECH-31")]
    public Task TheWindow_SurvivesATriggerWrite_AndAWriteChangesOrClearsIt() =>
        StoreCheckAsync(s => RecurringDefinitionStoreChecks.TheWindow_SurvivesATriggerWrite_AndAWriteChangesOrClearsItAsync(s.Store));

    /// <summary>A record with a bad window is refused by add and by write, and nothing is stored.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "INV-202")]
    [Trait("Req", "TECH-31")]
    public Task ARecordWithABadWindow_IsRefusedByAddAndByWrite_AndNothingIsStored() =>
        StoreCheckAsync(s => RecurringDefinitionStoreChecks.ARecordWithABadWindow_IsRefusedByAddAndByWrite_AndNothingIsStoredAsync(s.Store));
}
