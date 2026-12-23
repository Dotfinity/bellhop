using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// The Redis store's wake-ups: an enqueue publishes on its queue's channel and on no other queue's, an idle worker that
/// subscribed claims the job at once rather than at its next poll, a worker whose wake-up is lost still claims it at its
/// next poll, and the lifecycle needs no blocking pop.
/// </summary>
public sealed class WakeupTests(RedisServer server) : RedisTest(server)
{
    private static readonly string _payload = """{"To":"ada@example.com","Count":1}""";

    // Only bounds a wait on what is due at once, so a broken build fails instead of hanging.
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(15);

    [Fact]
    [Trait("Req", "TECH-63")]
    public async Task AnIdleWorkerWithAPollIntervalOfADay_ClaimsAJobAnotherNodeEnqueues_WithoutWaitingForItsPoll()
    {
        var connection = Scope.ConnectionString();
        await using var host = RedisHost.Create(
            b => b.UseRedis(connection, o => o.KeyPrefix = Scope.Prefix).AddWorker(),
            new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "1.00:00:00" });
        var enqueuer = Scope.CreateStore();
        var first = (await enqueuer.CreateJobAsync(new NewJob("PlainJob", _payload, "default"), "node-a", Ct)).JobId;
        await host.StartAsync();
        await UntilSucceededAsync(enqueuer, first, "the job enqueued before the node started");
        await UntilIdleAsync(ClientName(connection));

        var lines = await CallRecording.RecordAsync(Scope, async () =>
        {
            var second = (await enqueuer.CreateJobAsync(new NewJob("PlainJob", _payload, "default"), "node-a", Ct)).JobId;
            await UntilSucceededAsync(enqueuer, second, "the job enqueued while the node was idle");
        });

        host.Clock.GetUtcNow().Should().BeBefore(DateTimeOffset.UtcNow.AddMinutes(1), "the node's clock never reached its next poll");
        lines.Where(l => l.Line.Command == "PUBLISH").Select(l => l.Line.Arguments[1])
            .Should().Contain(enqueuer.Keys.QueueChannelName("default"), "the enqueue published on the queue's channel");
    }

    [Fact]
    [Trait("Req", "TECH-63")]
    [Trait("Req", "REQ-103")]
    public async Task AWorkerWhoseWakeupIsLost_StillClaimsTheJob_AtItsNextPoll()
    {
        var application = await Scope.ConnectAsync();
        var deaf = HookedMultiplexer.Wrap(application, deaf: true);
        await using var host = RedisHost.Create(
            b => b.UseRedis(deaf, o => o.KeyPrefix = Scope.Prefix).AddWorker(),
            new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "00:00:01" });
        await host.StartAsync();
        await UntilIdleAsync(application.ClientName);
        var enqueuer = Scope.CreateStore();

        var id = (await enqueuer.CreateJobAsync(new NewJob("PlainJob", _payload, "default"), "node-a", Ct)).JobId;
        await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
        (await enqueuer.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, "the wake-up was lost, and the poll is not due");

        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await UntilSucceededAsync(enqueuer, id, "the job the poll found");
    }

    [Fact]
    [Trait("Req", "TECH-63")]
    public async Task AnEnqueue_PublishesOnItsQueuesChannel_AndOnNoOtherQueues()
    {
        var store = Scope.CreateStore();
        await store.CreateJobsAsync([new NewJob("PlainJob", "{}", "reports"), new NewJob("PlainJob", "{}", "billing")], "node-a", Ct);

        var lines = await CallRecording.RecordAsync(Scope, () => store.CreateJobAsync(new NewJob("PlainJob", "{}", "mail"), "node-a", Ct));

        lines.Where(l => l.Line.Command == "PUBLISH").Select(l => l.Line.Arguments[1]).Should().BeEquivalentTo(
            [store.Keys.QueueChannelName("mail"), store.Keys.NamespaceChannelName],
            "the queue's channel, and the namespace's for a node that has claimed nothing yet");
    }

    [Fact]
    [Trait("Req", "TECH-63")]
    [Trait("Req", "TECH-70")]
    public async Task AServerUserThatMayNotRunBlmove_RunsTheLifecycle()
    {
        var user = $"bt-{Guid.NewGuid():N}";
        var password = Guid.NewGuid().ToString("N");
        await Server.SetUserAsync(user, password, "~*", "&*", "+@all", "-blmove");
        try
        {
            ((string?)await Server.AdminServer.ExecuteAsync("ACL", "DRYRUN", user, "BLMOVE", "a", "b", "LEFT", "RIGHT", "0"))
                .Should().Contain("no permissions", "the user may not run BLMOVE");
            var store = Scope.CreateStore(settings: $"user={user},password={password}");
            await store.MigrateAsync(Ct);
            var waiting = store.WaitForWorkAsync(Ct);
            var claim = new JobClaim("node-a", ["default"], ["PlainJob"], TimeSpan.FromSeconds(30));
            var failure = new JobFailure("System.InvalidOperationException", "it failed", "at Somewhere()");

            var ids = (await store.CreateJobsAsync([new NewJob("PlainJob", "{}", "default"), new NewJob("PlainJob", "{}", "default")], "node-a", Ct)).Select(c => c.JobId).ToList();
            var first = (await store.ClaimJobAsync(claim, Ct))!;
            (await store.EndRunAsync(first.Job.Id, first.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
            var second = (await store.ClaimJobAsync(claim, Ct))!;
            (await store.EndRunAsync(second.Job.Id, second.LeaseToken, "node-a", RunOutcome.Failed(failure, TimeSpan.FromSeconds(10), JobTransitionReason.Failed), Ct)).Should().NotBeNull();
            Scope.PassTime(TimeSpan.FromSeconds(20));
            (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), "node-a", Ct)).Promoted.Should().Equal(second.Job.Id);
            (await store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(second.Job.Id);
            Scope.PassTime(TimeSpan.FromMinutes(1));
            (await store.RecoverExpiredLeasesAsync(10, "node-a", Ct)).Select(j => j.Id).Should().Equal(second.Job.Id);

            (await store.GetJobAsync(ids[0], Ct))!.State.Should().Be(JobState.Succeeded);
            (await store.GetJobAsync(ids[1], Ct))!.State.Should().Be(JobState.Enqueued);
            await waiting.WaitAsync(_within, Ct);
            await store.DisposeAsync();
        }
        finally
        {
            await Server.DeleteUserAsync(user);
        }
    }

    private static string ClientName(string connectionString) =>
        connectionString.Split(',').Single(p => p.StartsWith("name=", StringComparison.Ordinal))["name=".Length..];

    // A claim reads its queues' priorities first, and runs its script only when one has a ready list.
    private static bool IsClaim(MonitorLine line) =>
        (line.Command == "ZRANGE" && line.Arguments[1].EndsWith(":priorities", StringComparison.Ordinal))
        || (line.Command is "EVALSHA" or "EVAL" && !RecordingChecks.IsDetection(line) && CallRecording.ScriptName(line) == "claim-job");

    /// <summary>
    /// Waits until the client has subscribed to a wake channel and then claimed, and a little longer, so its worker waits
    /// for work.
    /// </summary>
    private async Task UntilIdleAsync(string client)
    {
        await Polling.UntilAsync(
            async () =>
            {
                var lines = await Scope.AllRecordedAsync();
                var subscribed = lines.ToList().FindIndex(l => l.Name == client && l.Line.Command == "SUBSCRIBE" && l.Line.Arguments.Skip(1).Any(c => c.EndsWith(":wake", StringComparison.Ordinal)));
                return subscribed >= 0 && lines.Skip(subscribed).Any(l => l.Name == client && !l.Line.IsLua && IsClaim(l.Line));
            },
            "the worker subscribed and claimed",
            _within);
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
    }

    private static Task UntilSucceededAsync(IJobStore store, JobId id, string what) =>
        Polling.UntilAsync(async () => (await store.GetJobAsync(id, Ct))?.State == JobState.Succeeded, $"{what} succeeded", _within);

}
