using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using static Bellhop.Storage.Conformance.Checks.BatchStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps batches: it runs the conformance suite's <see cref="BatchConformance"/>, and the cases
/// after it use what only the in-memory store offers.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class BatchStoreTests : BatchConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [InlineData(JobState.Scheduled)]
    [InlineData(JobState.Awaiting)]
    public async Task AMemberStillScheduledOrAwaiting_KeepsTheBatchOpen_WhenEveryOtherMemberHasSucceeded(JobState state)
    {
        // No store operation makes a member scheduled or awaiting, so it is written directly.
        var memory = new InMemoryConformanceStore();
        var s = new ConformanceContinuationStore(memory);
        var creation = await s.Store.CreateBatchAsync(
            new NewBatch(BatchName, [Member()], [new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchCompleted)]),
            ContinuationStore.Client,
            Ct);
        var held = memory.Store.InsertForTest(Member(), state, scheduledAt: state == JobState.Scheduled ? JobNode.Start.AddDays(1) : null, batchId: creation.BatchId);
        var claim = await s.ClaimAsync(creation.Members[0].JobId);

        var resolved = await s.Store.MarkJobSucceededAsync(creation.Members[0].JobId, claim.LeaseToken, "runner", null, Ct);

        (resolved!.Batches.Count, resolved.Jobs.Count).Should().Be((0, 0), "member {0} is still {1}", held, state);
        var batch = await s.Store.GetBatchAsync(creation.BatchId!, Ct);
        (batch!.State, batch.MemberCount).Should().Be((BatchState.Open, 2));
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    public async Task AnOpenBatch_IsNeverRemoved_EvenWithNoMemberLeftStored()
    {
        var memory = new InMemoryConformanceStore();
        var s = new ConformanceContinuationStore(memory);
        var creation = await s.Store.CreateBatchAsync(new NewBatch(BatchName, [Member()], []), ContinuationStore.Client, Ct);
        memory.Store.RemoveForTest(creation.Members[0].JobId).Should().BeTrue();
        memory.Clock.Advance(TimeSpan.FromDays(3650));
        var tick = TimeSpan.FromTicks(1);

        (await s.Store.RemoveExpiredBatchesAsync(tick, tick, tick, 100, Cleaner, Ct)).Should().BeEmpty(
            "only a completed or succeeded batch is removed, however few members it still has");
        (await s.Store.GetBatchAsync(creation.BatchId!, Ct))!.State.Should().Be(BatchState.Open);
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    public async Task ARemovedBatch_TakesItsMembersCapturedLogsWithIt_AndLeavesTheOthersLogs()
    {
        var memory = new InMemoryConformanceStore();
        var s = new ConformanceContinuationStore(memory);
        var creation = await s.Store.CreateBatchAsync(new NewBatch(BatchName, [Member(), Member()], []), ContinuationStore.Client, Ct);
        var (bystander, bystanderRun) = await s.ProcessingAsync();
        await CapturedLog.AppendAsync(s.Store, bystander, bystanderRun.LeaseToken, "the bystander runs");
        foreach (var member in creation.Members.Select(c => c.JobId))
        {
            var claim = await s.ClaimAsync(member);
            await CapturedLog.AppendAsync(s.Store, member, claim.LeaseToken, "attempt 1 started");
            await s.Store.MarkJobSucceededAsync(member, claim.LeaseToken, "runner", null, Ct);
        }

        memory.Clock.Advance(Week + TimeSpan.FromMinutes(1));

        (await s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct)).Should().ContainSingle();

        foreach (var member in creation.Members.Select(c => c.JobId))
        {
            (await s.Store.GetJobLogAsync(member, Ct)).Should().BeNull("the captured log goes with member {0}", member);
        }

        (await CapturedLog.MessagesAsync(s.Store, bystander)).Should().Equal("the bystander runs");
    }
}
