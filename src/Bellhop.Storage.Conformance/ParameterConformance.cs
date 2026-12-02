using Bellhop.Storage.Conformance.Checks;
using static Bellhop.Storage.Conformance.Checks.ParameterChecks;

namespace Bellhop.Storage.Conformance;

/// <summary>
/// Typed per-job parameters: stored exactly as given with the job, carried by its claims, replaced by a run's outcome only
/// when it gives them, kept by a requeue, and refused when no store can keep them.
/// </summary>
public abstract class ParameterConformance : StoreConformance
{
    /// <summary>Each outcome a run can end its attempt with, by name.</summary>
    public static TheoryData<string> EveryOutcome => new(ParameterChecks.Outcomes);

    /// <summary>Parameters given at creation are read back with the job exactly as given, and carried by every claim.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-30")]
    [Trait("Req", "TECH-31")]
    public Task ParametersGivenAtCreation_AreReadBackWithTheJob_AndCarriedByEveryClaim() =>
        StoreCheckAsync(s => ParametersGivenAtCreation_AreReadBackWithTheJob_AndCarriedByEveryClaimAsync(s.Store));

    /// <summary>
    /// A run ending as <paramref name="outcome"/> replaces the stored parameters with the ones it gives, none included, and
    /// leaves them when it gives none.
    /// </summary>
    [Theory]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-30")]
    [Trait("Req", "TECH-31")]
    [MemberData(nameof(EveryOutcome), MemberType = typeof(ParameterConformance))]
    public Task ARunsOutcome_ReplacesTheParametersWhenItGivesThem_AndLeavesThemWhenItGivesNone(string outcome) =>
        StoreCheckAsync(s => ARunsOutcome_ReplacesTheParametersWhenItGivesThem_AndLeavesThemWhenItGivesNoneAsync(s.Store, outcome));

    /// <summary>A requeue keeps the parameters the last run left, and the next claim carries them.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-30")]
    [Trait("Req", "TECH-31")]
    public Task ARequeue_KeepsTheParametersTheLastRunLeft_AndTheNextClaimCarriesThem() =>
        StoreCheckAsync(s => ARequeue_KeepsTheParametersTheLastRunLeft_AndTheNextClaimCarriesThemAsync(s.Store));

    /// <summary>Every outcome refuses parameters whose key or value no store can keep.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "TECH-30")]
    public Task ParametersNoStoreCanKeep_AreRefusedByEveryOutcome() =>
        StoreCheckAsync(s => ParametersNoStoreCanKeep_AreRefusedByEveryOutcomeAsync(s.Store));
}
