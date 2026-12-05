using Bellhop.Storage.Conformance;
using Xunit.Sdk;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store's tests may raise or lower the suite's race rounds and random runs, but never to none: a race check of no
/// rounds or a property check of no runs would pass a broken store, so the test fails instead and names the setting.
/// </summary>
public sealed class SuiteSizeTests
{
    [Fact]
    [Trait("Req", "TECH-105")]
    public async Task NoRaceRounds_FailsTheRaceCheck_NamingTheSetting()
    {
        var failure = await FluentActions.Awaiting(() => new ClaimsWithoutRounds().ManyClaimersDrainingOneQueue_ClaimEveryJobExactlyOnce_UnderATokenOfItsOwn())
            .Should().ThrowAsync<XunitException>();

        failure.Which.Message.Should().Contain(nameof(ClaimsWithoutRounds)).And.Contain("RaceRounds to 0");
    }

    [Fact]
    [Trait("Req", "TECH-105")]
    public async Task NoRandomRuns_FailsThePropertyCheck_NamingTheSetting()
    {
        var failure = await FluentActions.Awaiting(() => new BatchesWithoutRuns().AfterEveryStepOfARandomRun_EachBatchMovesOnlyByItsMembers_EachContinuationIsReleasedOnce_AndNothingAwaitsWhatIsGone())
            .Should().ThrowAsync<XunitException>();

        failure.Which.Message.Should().Contain(nameof(BatchesWithoutRuns)).And.Contain("RandomRuns to 0");
    }

    // Not public, so the runner does not take them for test classes; the tests call their methods directly.
    private sealed class ClaimsWithoutRounds : ClaimConformance
    {
        protected override int RaceRounds => 0;

        protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
    }

    private sealed class BatchesWithoutRuns : BatchPropertyConformance
    {
        protected override int RandomRuns => 0;

        protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
    }
}
