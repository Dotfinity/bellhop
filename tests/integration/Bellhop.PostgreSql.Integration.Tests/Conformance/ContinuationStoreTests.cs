using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store keeps continuations and chains, and resolves a continuation in the same write as its parent's
/// outcome: it runs the conformance suite's <see cref="ContinuationConformance"/>, each test on a database of its own.
/// The cases after it follow a cancellation down a long chain, and retention through finished parents and continuations
/// in batches.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class ContinuationStoreTests(PostgresServer server) : ContinuationConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);

    [Fact]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-176")]
    public async Task ACancelledFirstStepOfALongChain_CancelsEveryStepBelowIt_InChainOrder()
    {
        const int length = 300;
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var s = new ConformanceContinuationStore(postgres);
        var steps = await s.Store.CreateChainAsync([.. Enumerable.Range(0, length).Select(_ => ContinuationStore.Child())], ContinuationStore.Client, Ct);

        var cancellation = await s.Store.CancelJobAsync(steps[0].JobId, "operator", Ct);

        cancellation!.Continuations.Jobs.Select(j => j.Id).Should().Equal(
            steps.Skip(1).Select(c => c.JobId), "no step is left awaiting, and each follows the one it continues");
        (await postgres.ReadAllJobsAsync(Ct)).Should().AllSatisfy(j => j.State.Should().Be(JobState.Cancelled));
    }

    [Fact]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "REQ-188")]
    public async Task Retention_RemovesTheFinishedParentsAndContinuations_InBatches_KeepsTheEnqueuedOnes_AndCancelsTheAwaitingOnes()
    {
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var s = new ConformanceContinuationStore(postgres);
        var succeeded = await s.CreateAsync(JobState.Succeeded);
        var released = (await s.AddAsync(succeeded, ContinuationCondition.OnSuccess))!.JobId;
        var notMet = (await s.AddAsync(succeeded, ContinuationCondition.OnFailure))!.JobId;
        var deadLettered = await s.CreateAsync(JobState.DeadLettered);
        var waiting = await s.AddAwaitingAsync(deadLettered, ContinuationCondition.OnSuccess);
        var cancelled = await s.CreateAsync(JobState.Cancelled);
        var withCancelled = (await s.AddAsync(cancelled, ContinuationCondition.OnCompletion))!.JobId;
        var all = new[] { succeeded, released, notMet, deadLettered, waiting, cancelled, withCancelled };
        foreach (var id in all)
        {
            await s.AgeAsync(id, TimeSpan.FromDays(2));
        }

        var day = TimeSpan.FromDays(1);
        var removed = new List<JobId>();
        while (await s.Store.RemoveExpiredJobsAsync(day, day, day, 2, "cleaner", Ct) is { Jobs: { Count: > 0 } batch })
        {
            batch.Count.Should().BeLessThanOrEqualTo(2);
            removed.AddRange(batch.Select(j => j.Id));
        }

        removed.Should().BeEquivalentTo([succeeded, notMet, deadLettered, cancelled, withCancelled], "a finished job goes, whether it is a parent or a continuation");
        var numbers = string.Join(", ", removed.Select(PostgresJobs.Number));
        (await postgres.Db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.job_transitions WHERE job_id IN ({numbers})")).Should().Be(0, "their history goes with them");
        var left = await postgres.ReadAllJobsAsync(Ct);
        left.Select(j => (j.Id, j.State, j.ParentId)).Should().BeEquivalentTo(
            [(released, JobState.Enqueued, (JobId?)succeeded), (waiting, JobState.Cancelled, (JobId?)deadLettered)],
            "an active continuation is kept, with the id of the parent that is gone, and one awaiting that parent is cancelled with it");
        (await s.HistoryAsync(waiting))[^1].Reason.Should().Be(JobTransitionReason.ParentRemoved);
    }
}
