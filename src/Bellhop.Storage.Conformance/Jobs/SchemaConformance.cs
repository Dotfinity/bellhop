using static Bellhop.Storage.Conformance.Checks.SchemaChecks;

namespace Bellhop.Storage.Conformance.Jobs;

/// <summary>
/// The schema and the capabilities the store reports: its schema is at the version it expects, migrating it again applies
/// nothing however many nodes migrate at once, and its capabilities read the same every time.
/// </summary>
public abstract class SchemaConformance : StoreConformance
{
    /// <summary>The stored schema is the expected version, within the versions the store runs on, as every node reads it.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-23")]
    public Task TheStoredSchema_IsTheExpectedVersion_WhichTheStoreRunsOn_OnEveryNode() =>
        StoreCheckAsync(async s => await TheStoredSchema_IsTheExpectedVersion_WhichTheStoreRunsOn_OnEveryNodeAsync(await NodesAsync(s, 3)));

    /// <summary>
    /// Migrating a current schema applies nothing, also from many nodes at once, and leaves the schema and the stored jobs
    /// as they were.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "REQ-24")]
    public Task MigratingACurrentSchema_AppliesNothing_AlsoFromManyNodesAtOnce_AndKeepsWhatTheStoreHolds() =>
        StoreCheckAsync(async s =>
            await MigratingACurrentSchema_AppliesNothing_AlsoFromManyNodesAtOnce_AndKeepsWhatTheStoreHoldsAsync(await NodesAsync(s, 4), callers: 8, rounds: 3));

    /// <summary>The capabilities read the same at every read, on every node.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-33")]
    public Task TheCapabilities_AreTheSameAtEveryRead_OnEveryNode() =>
        StoreCheckAsync(async s => await TheCapabilities_AreTheSameAtEveryRead_OnEveryNodeAsync(await NodesAsync(s, 3)));
}
