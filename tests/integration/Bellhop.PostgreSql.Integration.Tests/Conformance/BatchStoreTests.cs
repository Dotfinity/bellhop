using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using static Bellhop.Storage.Conformance.Checks.BatchStoreChecks;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store keeps batches: it runs the conformance suite's <see cref="BatchConformance"/>, each test on a
/// database of its own. The cases after it write a member's state or remove it by SQL, where no store operation leads,
/// and store a batch larger than any check does.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class BatchStoreTests(PostgresServer server) : BatchConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [InlineData(JobState.Scheduled)]
    [InlineData(JobState.Awaiting)]
    public async Task AMemberStillScheduledOrAwaiting_KeepsTheBatchOpen_WhenEveryOtherMemberHasSucceeded(JobState state)
    {
        // No store operation makes a member scheduled or awaiting, so it is written directly.
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var s = new ContinuationStore(postgres);
        var creation = await s.Store.CreateBatchAsync(
            new NewBatch(BatchName, [Member(), Member()], [new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchCompleted)]),
            ContinuationStore.Client,
            Ct);
        var (done, held) = (creation.Members[0].JobId, creation.Members[1].JobId);
        await postgres.Db.ExecuteAsync(FormattableString.Invariant(
            $"UPDATE bellhop.jobs SET state = {(int)state}, scheduled_at = CASE WHEN {(int)state} = 0 THEN now() + interval '1 day' END WHERE id = {PostgresJobs.Number(held)}"));
        var claim = await s.ClaimAsync(done);

        var resolved = (await s.Store.EndRunAsync(done, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))?.Continuations;

        (resolved!.Batches.Count, resolved.Jobs.Count).Should().Be((0, 0), "member {0} is still {1}", held, state);
        var batch = await s.Store.GetBatchAsync(creation.BatchId!, Ct);
        (batch!.State, batch.MemberCount).Should().Be((BatchState.Open, 2));
        (await s.JobAsync(creation.Continuations[0].JobId)).State.Should().Be(JobState.Awaiting);
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    public async Task AnOpenBatch_IsNeverRemoved_EvenWithNoMemberLeftStored()
    {
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var s = new ContinuationStore(postgres);
        var creation = await s.Store.CreateBatchAsync(new NewBatch(BatchName, [Member()], []), ContinuationStore.Client, Ct);
        await postgres.Db.ExecuteAsync($"DELETE FROM bellhop.jobs WHERE id = {PostgresJobs.Number(creation.Members[0].JobId)}");
        var second = TimeSpan.FromSeconds(1);

        (await s.Store.RemoveExpiredBatchesAsync(second, second, second, 100, Cleaner, Ct)).Should().BeEmpty(
            "only a completed or succeeded batch is removed, however few members it still has");
        (await s.Store.GetBatchAsync(creation.BatchId!, Ct))!.State.Should().Be(BatchState.Open);
    }

    [Fact]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-192")]
    public async Task ALargeBatch_IsStoredWhole_MovedOnlyByItsLastMember_AndRemovedInOneCallHoweverManyMembersItHas()
    {
        const int size = 2_000;
        await using var postgres = await PostgresConformanceStore.CreateAsync(server);
        var s = new ContinuationStore(postgres);
        var creation = await s.Store.CreateBatchAsync(
            new NewBatch(BatchName, [.. Enumerable.Range(0, size).Select(_ => Member())], [new NewBatchContinuation(ContinuationStore.Child(), ContinuationCondition.OnBatchSucceeded)]),
            ContinuationStore.Client,
            Ct);
        var id = PostgresJobs.Number(new JobId(creation.BatchId!));

        creation.Members.Should().HaveCount(size).And.OnlyContain(c => c.Outcome == JobCreationOutcome.Created);
        (await postgres.Db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE batch_id = {id} AND continuation_condition IS NULL")).Should().Be(size);
        (await s.Store.GetBatchAsync(creation.BatchId!, Ct))!.MemberCount.Should().Be(size);

        // Every member but the last succeeds by SQL, then the last through the store: only its write moves the batch.
        var last = creation.Members[^1].JobId;
        await postgres.Db.ExecuteAsync(FormattableString.Invariant(
            $"UPDATE bellhop.jobs SET state = {(int)JobState.Succeeded}, enqueued_at = NULL WHERE batch_id = {id} AND continuation_condition IS NULL AND id <> {PostgresJobs.Number(last)}"));
        var claim = await s.ClaimAsync(last);
        var resolved = (await s.Store.EndRunAsync(last, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct))?.Continuations;

        resolved!.Batches.Should().ContainSingle().Which.State.Should().Be(BatchState.Succeeded);
        resolved.Jobs.Select(j => j.Id).Should().Equal(creation.Continuations[0].JobId);
        await postgres.Db.ExecuteAsync($"UPDATE bellhop.job_transitions SET at = at - interval '8 days' WHERE job_id IN (SELECT id FROM bellhop.jobs WHERE batch_id = {id})");
        await postgres.Db.ExecuteAsync($"UPDATE bellhop.jobs SET created_at = created_at - interval '8 days' WHERE batch_id = {id}");

        var removal = (await s.Store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct)).Should().ContainSingle(
            "a call takes at least one whole batch, however many members it has").Which;

        removal.Members.Should().HaveCount(size);
        (await postgres.Db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE batch_id = {id} AND continuation_condition IS NULL")).Should().Be(0);
        (await postgres.Db.ScalarAsync<long>("SELECT count(*) FROM bellhop.batches")).Should().Be(0);
    }
}
