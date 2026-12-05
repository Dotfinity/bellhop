using Bellhop.Hosting;
using Bellhop.Jobs;

namespace Bellhop.Redis.Tests;

/// <summary>
/// Applications whose worker node runs on the Redis store, as Program.cs builds them: a job enqueued through the client
/// runs to Succeeded, and a node of a namespace other than the default starts, which reads the node registry first.
/// </summary>
public sealed class WorkerHostTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "TECH-70")]
    [Trait("Req", "TECH-57")]
    [Trait("Req", "TECH-62")]
    public async Task HostWithUseRedisAndAWorker_RunsAnEnqueuedJobToSucceeded()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddWorker());
        await host.StartAsync();

        var id = (await host.Client.EnqueueAsync(new PlainJob("ada@example.com", 1), ct: Ct)).JobId;

        await Polling.UntilAsync(
            async () =>
            {
                host.Clock.Advance(TimeSpan.FromSeconds(1));
                return (await host.Store.GetJobAsync(id, Ct))?.State == JobState.Succeeded;
            },
            "the job has succeeded");
        host.Host.Node().State.Should().Be(NodeState.Running);
        (await host.Store.GetJobHistoryAsync(id, Ct))!.Select(t => t.To).Should().Equal(JobState.Enqueued, JobState.Processing, JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "TECH-70")]
    [Trait("Req", "TECH-68")]
    public async Task HostInAnotherNamespace_Starts_AndRunsItsJob_WhichTheDefaultNamespaceDoesNotSee()
    {
        await Scope.SeedGenerationAsync("billing");
        await using var host = RedisHost.Create(
            b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddWorker(),
            new Dictionary<string, string?> { ["Bellhop:Namespace"] = "billing" });
        await host.StartAsync();

        var id = (await host.Client.EnqueueAsync(new PlainJob("ada@example.com", 1), ct: Ct)).JobId;

        id.Value.Should().EndWith("-billing", "an id names its namespace outside the default one");
        await Polling.UntilAsync(
            async () =>
            {
                host.Clock.Advance(TimeSpan.FromSeconds(1));
                return (await host.Store.GetJobAsync(id, Ct))?.State == JobState.Succeeded;
            },
            "the job has succeeded");
        host.Host.Node().State.Should().Be(NodeState.Running);
        (await Scope.CreateStore().GetJobAsync(id, Ct)).Should().BeNull("another namespace's job is not the default namespace's");
    }
}
