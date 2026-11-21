namespace Bellhop.Tests.Jobs;

/// <summary>
/// Random runs of batches mixed with every way a job's state changes on the in-memory store, each checked after every
/// step against the rules of <c>specs/model/jobs/Jobs_Flow.tla</c>, as <see cref="BatchPropertyRun"/> lists them. The
/// PostgreSQL store's tests run fewer and shorter runs of the same.
/// </summary>
public sealed class BatchPropertyTests
{
    [Fact]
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
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        await RandomCases.ForAllAsync(40, random => new BatchPropertyRun(new MemoryContinuationStore(), random, seen).RunAsync(150));

        foreach (var what in BatchPropertyRun.Moves)
        {
            seen.GetValueOrDefault(what).Should().BeGreaterThan(
                5, "the runs exercise \"{0}\" often enough to test it; they saw {1}", what, string.Join(", ", seen.OrderBy(p => p.Key, StringComparer.Ordinal)));
        }
    }
}
