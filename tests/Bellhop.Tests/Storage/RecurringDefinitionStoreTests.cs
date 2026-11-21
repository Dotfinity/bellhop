using Bellhop.Storage;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps a recurring job's validity window and its configuration origin with its definition. The
/// checks are shared with the PostgreSQL store's tests, see <see cref="RecurringDefinitionStoreChecks"/>.
/// </summary>
public sealed class RecurringDefinitionStoreTests
{
    private static InMemoryJobStore Store() => new(new ManualClock(At(2026, 12, 1, 9, 30, 15)));

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "TECH-31")]
    public Task TheWindowAndTheConfigurationOrigin_AreKeptByAdd_AndReadBackByEveryRead() =>
        RecurringDefinitionStoreChecks.TheWindowAndTheConfigurationOrigin_AreKeptByAdd_AndReadBackByEveryReadAsync(Store());

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "TECH-31")]
    public Task TheWindow_SurvivesATriggerWrite_AndAWriteChangesOrClearsIt() =>
        RecurringDefinitionStoreChecks.TheWindow_SurvivesATriggerWrite_AndAWriteChangesOrClearsItAsync(Store());

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "TECH-31")]
    public Task ARecordWithABadWindow_IsRefusedByAddAndByWrite_AndNothingIsStored() =>
        RecurringDefinitionStoreChecks.ARecordWithABadWindow_IsRefusedByAddAndByWrite_AndNothingIsStoredAsync(Store());
}
