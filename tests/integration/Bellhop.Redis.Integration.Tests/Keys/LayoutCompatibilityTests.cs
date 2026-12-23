using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Keys;

/// <summary>
/// This release on key layout version 1 beside a later one: within a layout version a later release may add fields to
/// the hashes it writes, so a job hash with a field this release does not know is read, claimed, finished, requeued
/// (which writes its keys anew) and finished again by this release, and the field is kept through every step, with the
/// layout version as it was. No earlier release had a Redis store, so no run of two releases is possible yet.
/// </summary>
public sealed class LayoutCompatibilityTests(RedisServer server) : RedisTest(server)
{
    private const string _node = "node-a";
    private const string _addedLater = "added-later";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    [Fact]
    [Trait("Req", "NFR-18")]
    [Trait("Req", "TECH-56")]
    public async Task AJobHashWithAFieldALaterReleaseAdded_RunsThroughItsLifecycleOnThisRelease_KeepingTheField()
    {
        var store = Scope.CreateStore();
        (await store.MigrateAsync(Ct)).Should().ContainSingle();
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        await Server.AdminDatabase.HashSetAsync(store.Keys.Job(id), _addedLater, "kept");
        var kept = new List<string?>();

        var first = (await store.ClaimJobAsync(new JobClaim(_node, ["default"], ["PlainJob"], _lease), Ct))!;
        first.Job.Id.Should().Be(id);
        kept.Add(await FieldAsync(store, id));
        (await store.EndRunAsync(id, first.LeaseToken, _node, RunOutcome.Succeeded(result: StoredResult.Of("{\"n\":1}")), Ct)).Should().NotBeNull();
        kept.Add(await FieldAsync(store, id));
        (await store.RequeueJobAsync(id, "operator", JobState.Succeeded, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        kept.Add(await FieldAsync(store, id));
        var second = (await store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed!;
        (await store.EndRunAsync(id, second.LeaseToken, _node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
        kept.Add(await FieldAsync(store, id));

        kept.Should().Equal(["kept", "kept", "kept", "kept"], "claim, success, requeue and dead-lettering keep a field they do not know");
        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.DeadLettered);
        (await store.GetJobHistoryAsync(id, Ct))!.Select(t => t.To).Should().Equal(
            JobState.Enqueued, JobState.Processing, JobState.Succeeded, JobState.Enqueued, JobState.Processing, JobState.DeadLettered);
        (await store.GetSchemaAsync(Ct)).Should().Match<StoreSchema>(s => s.StoredVersion == 1 && s.ExpectedVersion == 1);
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
    }

    private async Task<string?> FieldAsync(RedisJobStore store, JobId id) => await Server.AdminDatabase.HashGetAsync(store.Keys.Job(id), _addedLater);
}
