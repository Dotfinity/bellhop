using Bellhop.Storage.Conformance;

namespace AcceptanceConformance.InMemory;

// A test class for each suite of the package, as a store's own test project has; the acceptance test checks that
// none is missing. One file, as each class is one line.

public sealed class ApiKeyTests : ApiKeyConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class BatchTests : BatchConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class BatchPropertyTests : BatchPropertyConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class BulkCreateTests : BulkCreateConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class CapabilityTests : CapabilityConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class ClaimByIdTests : ClaimByIdConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class ClaimTests : ClaimConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class ContinuationTests : ContinuationConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class JobCountsTests : JobCountsConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class JobIndexTests : JobIndexConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class JobLogTests : JobLogConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class LastOutcomeTests : LastOutcomeConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class LaunchTests : LaunchConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class NamespaceTests : NamespaceConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class NodeSampleTests : NodeSampleConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class NotificationTests : NotificationConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class NotificationCooldownTests : NotificationCooldownConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class NotificationEvaluationTests : NotificationEvaluationConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class NotificationEvaluationRaceTests : NotificationEvaluationRaceConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class OccurrenceTests : OccurrenceConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class PagedReadTests : PagedReadConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class ParameterTests : ParameterConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class PromotionTests : PromotionConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class QueryJobsTests : QueryJobsConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class RecurringDefinitionTests : RecurringDefinitionConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class RecurringHistoryTests : RecurringHistoryConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class RecurringTriggerTests : RecurringTriggerConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class ResultTests : ResultConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class SchemaTests : SchemaConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class StoppedOccurrenceTests : StoppedOccurrenceConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class TagTests : TagConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class TagSummaryTests : TagSummaryConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class ThrottleKeyTests : ThrottleKeyConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
public sealed class UniqueKeyTests : UniqueKeyConformance { protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore()); }
