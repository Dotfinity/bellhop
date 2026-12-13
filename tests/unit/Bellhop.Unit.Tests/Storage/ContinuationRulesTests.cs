using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>What a store write reports it resolved: the shared empty result when it moved no continuation and no batch.</summary>
public sealed class ContinuationRulesTests
{
    [Fact]
    [Trait("Req", "TECH-31")]
    public void ToResolved_IsNone_WhenTheWriteMovedNoContinuationAndNoBatch()
    {
        ContinuationRules.ToResolved([]).Should().BeSameAs(ResolvedContinuations.None);
        ContinuationRules.ToResolved([], []).Should().BeSameAs(ResolvedContinuations.None);
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public void ToResolved_ListsTheContinuationsAndBatchesTheWriteMoved()
    {
        var job = new JobInfo
        {
            Id = new JobId("0000000000000000007"),
            Name = "send-receipt",
            State = JobState.Enqueued,
            Queue = "default",
            Payload = "{}",
            CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var batch = new BatchInfo
        {
            Id = "0000000000000000003",
            Name = "receipts",
            State = BatchState.Succeeded,
            MemberCount = 1,
            CreatedAt = DateTimeOffset.UnixEpoch,
        };

        var jobsOnly = ContinuationRules.ToResolved([job]);
        jobsOnly.Jobs.Should().Equal(job);
        jobsOnly.Batches.Should().BeEmpty();

        var batchesOnly = ContinuationRules.ToResolved([], [batch]);
        batchesOnly.Jobs.Should().BeEmpty();
        batchesOnly.Batches.Should().Equal(batch);
    }
}
