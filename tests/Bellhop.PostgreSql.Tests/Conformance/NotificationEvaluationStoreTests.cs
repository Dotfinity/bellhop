using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store's evaluation of notification rules, in the tables, columns and indexes migration 15 adds: it runs
/// the conformance suite's <see cref="NotificationEvaluationConformance"/>, each test on a database of its own, where
/// before each evaluation the checks wait until the server's transaction horizon has passed every write so far. Also
/// what only this store shows: a failure rate counts from the store's first evaluation of one.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class NotificationEvaluationStoreTests(PostgresServer server) : NotificationEvaluationConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);

    [Fact]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public async Task AFailureRate_CountsOnlyTheAttemptsThatEndedAfterTheStoresFirstEvaluationOfOne()
    {
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var s = new ConformanceEvaluationStore(postgres);
        var lease = await s.LeaseAsync();
        await NotificationConditionStoreChecks.EndAttemptsAsync(s.Store, "earlier", failed: 2, succeeded: 1);

        var rule = NotificationConditionStoreChecks.Rate(0.5, TimeSpan.FromMinutes(30));
        (await s.EvaluateAsync(lease, rule)).Deliveries.Should().BeEmpty("the counting starts at the first evaluation of a failure rate");
        await NotificationConditionStoreChecks.EndAttemptsAsync(s.Store, "later", failed: 2, succeeded: 1);

        EvaluationStore.Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal(["later"]);
    }
}
