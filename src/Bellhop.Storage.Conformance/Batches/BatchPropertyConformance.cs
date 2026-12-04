using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Storage.Conformance.Batches;

/// <summary>
/// Seeded random runs of batches mixed with every way a job's state changes, each checked after every step against the
/// rules of the jobs flow model: each batch moves only by its members, each continuation is released once, and nothing
/// awaits what is gone.
/// </summary>
public abstract class BatchPropertyConformance : StoreConformance
{
    /// <summary>After every step of a seeded random run, each batch moves only by its members, each continuation is released once, and nothing awaits what is gone.</summary>
    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "SCN-114")]
    [Trait("Req", "SCN-119")]
    [Trait("Req", "LIV-102")]
    public async Task AfterEveryStepOfARandomRun_EachBatchMovesOnlyByItsMembers_EachContinuationIsReleasedOnce_AndNothingAwaitsWhatIsGone()
    {
        const int steps = 150;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        await RandomCases.ForAllAsync(RandomRunCount, random => ContinuationCheckAsync(s => new BatchPropertyRun(s, random, seen).RunAsync(steps)));

        // Each move must come up often enough to be tested; the bound grows with the steps run, at the rate per step that
        // 40 runs of 150 steps are held to.
        var least = RandomRunCount * steps / 1_200;
        foreach (var what in BatchPropertyRun.Moves)
        {
            seen.GetValueOrDefault(what).Should().BeGreaterThan(
                least, "the runs exercise \"{0}\" often enough to test it; they saw {1}", what, string.Join(", ", seen.OrderBy(p => p.Key, StringComparer.Ordinal)));
        }
    }
}
