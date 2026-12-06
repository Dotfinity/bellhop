using System.Globalization;
using System.Net;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Redis.Tests.Reset;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// Two worker nodes that reach their primary through a Sentinel, in a container of this class's own, while a client
/// enqueues a stream of jobs and one job runs: a Sentinel failover leaves both nodes running, each checks the new primary
/// before it goes on, and every job enqueued after the failover runs. The hosts' clocks are fakes the test moves a step
/// at a time while real time passes, so their loops run as they would.
/// </summary>
/// <remarks>One failover per container, so this test never depends on the order it runs in beside another.</remarks>
public sealed class SentinelFailoverWorkTests(ReplicatedRedisServer servers) : IClassFixture<ReplicatedRedisServer>
{
    // Short, so a reset the failover makes a worker detect pauses its claims only briefly; long enough for the paced loops.
    private static readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-511")]
    [Trait("Req", "REQ-529")]
    [Trait("Req", "TECH-64")]
    [Trait("Req", "TECH-69")]
    [Trait("Req", "REQ-504")]
    public async Task SentinelFailoverWhileJobsRun_BothNodesKeepRunning_CheckTheNewPrimary_AndRunEveryJobEnqueuedAfterIt()
    {
        if (!servers.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}); it starts no Sentinel then.");
        }

        await servers.StartSentinelAsync();
        var prefix = $"bt-{Guid.NewGuid():N}:";
        var hold = new JobHold();
        await using var n1 = WorkerHost(prefix, "n1", hold);
        await using var n2 = WorkerHost(prefix, "n2", hold);
        await using var client = RedisHost.Create(b => Jobs(b.UseRedis(Connection(prefix, "client"), o => o.KeyPrefix = prefix).AddClient(), hold));
        RedisHost[] workers = [n1, n2];
        var notRunning = new List<string>();
        await n1.StartAsync();
        await n2.StartAsync();
        await client.StartAsync();
        var before = await EnqueueAsync(client, 3);
        await PaceAsync(workers, notRunning, async () => await AllSucceededAsync(client, before), "the jobs enqueued before the failover ran");
        await client.Client.EnqueueAsync(new HeldJob(), new EnqueueOptions { Timeout = TimeSpan.FromDays(30) }, Ct);
        await PaceAsync(workers, notRunning, () => Task.FromResult(hold.Started.Task.IsCompleted), "a node runs the held job");
        var detectedBefore = workers.Select(w => w.Logged("ServerDetected").Count).ToArray();
        var noticesBefore = workers.Select(w => w.Logged("ReplicationAsynchronous").Count).ToArray();
        var from = servers.Primary;

        using var stopStream = new CancellationTokenSource();
        var failoverStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = EnqueueStreamAsync(client, failoverStarted.Task, stopStream.Token);
        try
        {
            failoverStarted.SetResult();
            var failover = servers.SentinelFailoverAsync();
            await PaceAsync(workers, notRunning, () => Task.FromResult(failover.IsCompleted), "the Sentinel failed over", TimeSpan.FromSeconds(90));
            await failover;
        }
        finally
        {
            hold.Release.TrySetResult();
            await stopStream.CancelAsync();
        }

        var (accepted, acceptedDuringFailover, failed) = await stream;

        await Reconnections.UntilAnsweredAsync((RedisJobStore)client.Store);
        await PaceAsync(workers, notRunning, async () => await AllCheckedAsync(workers), "both workers are ready on the new primary", TimeSpan.FromSeconds(60));
        var after = await EnqueueAsync(client, 5);
        await PaceAsync(workers, notRunning, async () => await AllSucceededAsync(client, after), "every job enqueued after the failover ran", TimeSpan.FromSeconds(60));

        TestContext.Current.TestOutputHelper!.WriteLine(
            $"Across the failover the client enqueued {accepted.Count} jobs, {acceptedDuringFailover.Count} of them sent after it started, and failed {failed.Count} times ({string.Join(", ", failed.Select(e => e.GetType().Name).Distinct())}); " +
            $"checks per node: {string.Join(", ", workers.Select(w => w.Logged("ServerDetected").Count))}; " +
            $"the new primary's replicas at the last check: {string.Join(", ", workers.Select(w => ((RedisJobStore)w.Store).Readiness.Server!.Replicas))}.");
        servers.Primary.Should().NotBe(from);
        notRunning.Should().BeEmpty("a failover never stops a node nor fails it");
        acceptedDuringFailover.Should().NotBeEmpty("the client went on enqueuing once the Sentinel was asked to fail over");
        failed.Should().NotContain(e => Chain(e).Any(x => x is StoreServerRefusedException), "a failover is an outage, never a refusal");
        for (var i = 0; i < workers.Length; i++)
        {
            var worker = workers[i];
            var store = (RedisJobStore)worker.Store;
            worker.Host.Node().State.Should().Be(NodeState.Running);
            worker.Host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested.Should().BeFalse();
            store.Readiness.State.Should().Be(RedisStoreState.Ready);
            Port((await store.Readiness.GetServerAsync(Ct)).EndPoint).Should().Be(servers.Primary, "the store checked the new primary");
            worker.Logged("ServerDetected").Count.Should().BeGreaterThan(detectedBefore[i], "the node checked the new primary");
            noticesBefore[i].Should().BeGreaterThan(0, "the first primary had a replica, which the store disclosed, and ran on");

            // The new primary has its replica only once the Sentinel has turned the old primary into one, which may come
            // after the node's check: the notice follows what the check found.
            if (store.Readiness.Server!.Replicas > 0)
            {
                worker.Logged("ReplicationAsynchronous").Count.Should().BeGreaterThan(noticesBefore[i], "the check of the new primary found its replica");
            }

            worker.Logs.Entries.Should().NotContain(e => e.Exception != null && Chain(e.Exception).Any(x => x is StoreServerRefusedException));
        }

        // The jobs enqueued during the failover, and the held run, may be lost to asynchronous replication or run again:
        // nothing is asserted of them beyond that they stopped no node.
    }

    private RedisHost WorkerHost(string prefix, string name, JobHold hold) =>
        RedisHost.Create(
            b =>
            {
                b.UseRedis(Connection(prefix, name), o => o.KeyPrefix = prefix).AddWorker();
                Jobs(b, hold);
            },
            new Dictionary<string, string?>
            {
                ["Bellhop:LeaseDuration"] = _leaseDuration.ToString("c", CultureInfo.InvariantCulture),
                ["Bellhop:DefaultJobTimeout"] = "01:00:00",
            });

    private static void Jobs(BellhopBuilder bellhop, JobHold hold) =>
        bellhop.AddJob<FailoverJob, FailoverJobHandler>().AddJob<HeldJob, HeldJobHandler>().Services.AddSingleton(hold);

    private string Connection(string prefix, string name) => $"{servers.SentinelConnectionString},name={prefix}{name}";

    private static async Task<List<JobId>> EnqueueAsync(RedisHost client, int count)
    {
        var ids = new List<JobId>();
        for (var i = 0; i < count; i++)
        {
            ids.Add((await client.Client.EnqueueAsync(new FailoverJob(i), ct: Ct)).JobId);
        }

        return ids;
    }

    /// <summary>
    /// Enqueues a job every 50 ms until stopped; returns the jobs accepted, those of them whose enqueue was sent once
    /// <paramref name="failoverStarted"/> had completed, and the failures.
    /// </summary>
    private static async Task<(List<JobId> Accepted, List<JobId> AcceptedDuringFailover, List<Exception> Failed)> EnqueueStreamAsync(
        RedisHost client, Task failoverStarted, CancellationToken stop)
    {
        var (accepted, during, failed) = (new List<JobId>(), new List<JobId>(), new List<Exception>());
        for (var i = 0; !stop.IsCancellationRequested; i++)
        {
            try
            {
                var afterStart = failoverStarted.IsCompleted;
                var id = (await client.Client.EnqueueAsync(new FailoverJob(i), ct: Ct)).JobId;
                accepted.Add(id);
                if (afterStart)
                {
                    during.Add(id);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                failed.Add(exception);
            }

            try
            {
                await Task.Delay(50, stop);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return (accepted, during, failed);
    }

    private static async Task<bool> AllSucceededAsync(RedisHost client, IReadOnlyList<JobId> ids)
    {
        foreach (var id in ids)
        {
            if ((await client.Store.GetJobAsync(id, Ct))?.State != JobState.Succeeded)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<bool> AllCheckedAsync(IReadOnlyList<RedisHost> workers)
    {
        foreach (var worker in workers)
        {
            var store = (RedisJobStore)worker.Store;
            if (store.Readiness.State != RedisStoreState.Ready || Port((await store.Readiness.GetServerAsync(Ct)).EndPoint) != servers.Primary)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Moves the workers' clocks on a step at a time, letting real time pass between steps, until <paramref name="done"/>
    /// holds; notes each step at which a node was not Running.
    /// </summary>
    private static async Task PaceAsync(IReadOnlyList<RedisHost> workers, List<string> notRunning, Func<Task<bool>> done, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        Exception? last = null;
        while (true)
        {
            notRunning.AddRange(workers.Select((w, i) => (State: w.Host.Node().State, Node: i + 1)).Where(s => s.State != NodeState.Running).Select(s => $"n{s.Node} {s.State} while waiting until {what}"));
            try
            {
                if (await done())
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A read during the failover meets the outage too.
                last = exception;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.", last);
            }

            foreach (var worker in workers)
            {
                worker.Clock.Advance(Pacing.Step);
            }

            await Task.Delay(20, Ct);
        }
    }

    private static int Port(EndPoint endPoint) => endPoint switch
    {
        IPEndPoint ip => ip.Port,
        DnsEndPoint dns => dns.Port,
        var other => throw new InvalidOperationException($"The store's server is at {other}."),
    };

    private static IEnumerable<Exception> Chain(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }
}

/// <summary>A job the workers run at once.</summary>
public sealed record FailoverJob(int Number) : IJob;

public sealed class FailoverJobHandler : IJobHandler<FailoverJob>
{
    public Task HandleAsync(FailoverJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
