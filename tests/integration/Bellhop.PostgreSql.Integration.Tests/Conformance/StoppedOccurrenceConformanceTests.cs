using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store skips a recurring job's waiting occurrences in the write that pauses, orphans or removes it,
/// and in no other: it runs the conformance suite's <see cref="StoppedOccurrenceConformance"/>, each test on a database
/// of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class StoppedOccurrenceConformanceTests(PostgresServer server) : StoppedOccurrenceConformance
{
    // Which write lands first is up to the server, so more rounds than the default meet both orders more surely.
    protected override int RaceRounds => 20;

    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
