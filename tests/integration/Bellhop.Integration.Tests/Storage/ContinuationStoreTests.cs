using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using static Bellhop.Storage.Conformance.Checks.ContinuationStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps continuations and chains, and resolves a continuation in the same write as its parent's
/// outcome: it runs the conformance suite's <see cref="ContinuationConformance"/>, and the cases after it use what only
/// the in-memory store offers.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class ContinuationStoreTests : ContinuationConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());

    [Fact]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-176")]
    public async Task ACancelledFirstStepOfALongChain_CancelsEveryStepBelowIt_InChainOrder()
    {
        const int length = 5_000;
        var memory = new InMemoryConformanceStore();
        var s = new ContinuationStore(memory);
        var steps = await s.Store.CreateChainAsync([.. Enumerable.Range(0, length).Select(_ => ContinuationStore.Child())], "client", Ct);

        var cancellation = await s.Store.CancelJobAsync(steps[0].JobId, "operator", Ct);

        cancellation!.Continuations.Jobs.Select(j => j.Id).Should().Equal(steps.Skip(1).Select(c => c.JobId), "no step is left awaiting, and each follows the one it continues");
        memory.Store.ListJobs().Should().AllSatisfy(j => j.State.Should().Be(JobState.Cancelled));
    }

    [Fact]
    [Trait("Req", "REQ-171")]
    public async Task AContinuationInsertedForATest_IsResolvedByItsParentsOutcome_AsOneTheStoreCreated()
    {
        var memory = new InMemoryConformanceStore();
        var s = new ContinuationStore(memory);
        var (parent, claim) = await s.ProcessingAsync();
        var inserted = memory.Store.InsertForTest(ContinuationStore.Child(parent), JobState.Awaiting, condition: ContinuationCondition.OnCompletion);

        var resolved = (await s.Store.EndRunAsync(parent, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))?.Continuations;

        resolved!.Jobs.Select(j => (j.Id, j.State)).Should().Equal((inserted, JobState.Enqueued));
        memory.Store.Job(inserted).ContinuationCondition.Should().Be(ContinuationCondition.OnCompletion);
        FluentActions.Invoking(() => memory.Store.InsertForTest(ContinuationStore.Child(), JobState.Awaiting, condition: ContinuationCondition.OnSuccess))
            .Should().Throw<ArgumentException>("a continuation needs its parent's id");
    }
}
