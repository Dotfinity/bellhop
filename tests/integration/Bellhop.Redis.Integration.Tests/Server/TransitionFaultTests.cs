using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The connection drops at seeded random points around the store's script calls: before a script is sent, so it never
/// runs, or after it ran and before its reply arrives, the store's connections killed by the server. Whatever the store
/// call made of it, every job is afterwards listed in exactly the structures its state calls for: one ready, working,
/// scheduled or retry structure, the lease set only while processing, the indexes of its state, queue and name, never a
/// mix of before and after.
/// </summary>
public sealed class TransitionFaultTests(RedisServer server) : RedisTest(server)
{
    private const int _steps = 60;
    private const double _dropChance = 0.25;

    private static readonly string[] _nodes = ["node-a", "node-b"];
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    [Theory]
    [Trait("Req", "TECH-57")]
    [InlineData(11)]
    [InlineData(57)]
    [InlineData(570)]
    public async Task ConnectionDroppedAroundScriptCalls_LeavesEveryJobInExactlyTheStructuresOfItsState(int seed)
    {
        var random = new Random(seed);
        var application = await Scope.ConnectAsync();
        // The drops come from a generator of their own and wait for the next script call, so how many script calls a step
        // makes (a store call reads again when its read went stale) changes neither the steps taken nor the drops made.
        var drops = new Random(seed + 1);
        var (droppedBefore, droppedAfter) = (0, 0);
        var (pending, next) = (Drop.None, Drop.BeforeScript);
        var armed = false;
        var hooked = HookedMultiplexer.Wrap(
            application,
            beforeScript: _ =>
            {
                if (armed && pending == Drop.BeforeScript)
                {
                    pending = Drop.None;
                    droppedBefore++;
                    throw new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "The test dropped the connection before the script was sent.", null, CommandStatus.WaitingToBeSent);
                }

                return Task.CompletedTask;
            },
            afterScript: async _ =>
            {
                if (armed && pending == Drop.AfterScript)
                {
                    pending = Drop.None;
                    droppedAfter++;
                    await KillAsync(application);
                    throw new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "The test dropped the connection before the script's reply arrived.", null, CommandStatus.Sent);
                }
            });
        var store = Scope.CreateStore(hooked);
        var probe = new JobProbe(Server, store.Keys, ["default"], [0, 5], _nodes, ["PlainJob"]);
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
        var failed = 0;

        for (var i = 0; i < _steps; i++)
        {
            var ids = await probe.JobIdsAsync();
            if (pending == Drop.None && drops.NextDouble() < _dropChance)
            {
                (pending, next) = (next, next == Drop.BeforeScript ? Drop.AfterScript : Drop.BeforeScript);
            }

            armed = true;
            try
            {
                await TakeAsync(store, probe, ids, random);
            }
            catch (Exception exception) when (IsDrop(exception))
            {
                failed++;
            }
            finally
            {
                armed = false;
            }

            var violations = new List<string>();
            foreach (var id in await probe.JobIdsAsync())
            {
                violations.AddRange(await probe.ViolationsAsync(id));
            }

            violations.Should().BeEmpty($"after step {i} of seed {seed}");
        }

        (droppedBefore, droppedAfter).Should().Match<(int Before, int After)>(d => d.Before > 0 && d.After > 0, "the run dropped the connection on both sides of a script");
        failed.Should().BeGreaterThanOrEqualTo(droppedBefore + droppedAfter, "each drop failed its store call, which the caller saw");
    }

    private async Task TakeAsync(RedisJobStore store, JobProbe probe, IReadOnlyList<string> ids, Random random)
    {
        var jobs = new List<JobInfo>();
        foreach (var id in ids)
        {
            if (await probe.JobAsync(id) is { } job)
            {
                jobs.Add(job);
            }
        }

        JobInfo? Pick(params JobState[] states)
        {
            var candidates = jobs.Where(j => states.Contains(j.State)).ToList();
            return candidates.Count == 0 ? null : candidates[random.Next(candidates.Count)];
        }

        // The token is read from the job's hash: a claim whose reply was lost still holds the job.
        async Task<string> TokenAsync(JobInfo job) => (string)(await Server.AdminDatabase.HashGetAsync(store.Keys.Job(job.Id), RedisJobFields.LeaseToken))!;

        var node = _nodes[random.Next(_nodes.Length)];
        switch (random.Next(12))
        {
            case 0:
                await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: random.Next(2) * 5), "client", Ct);
                break;
            case 1:
                await store.CreateJobsAsync([new NewJob("PlainJob", "{}", "default"), new NewJob("PlainJob", "{}", "default", priority: 5)], "client", Ct);
                break;
            case 2 or 3:
                await store.ClaimJobAsync(new JobClaim(node, ["default"], ["PlainJob"], _lease), Ct);
                break;
            case 4 when Pick(JobState.Processing) is { } job:
                await store.EndRunAsync(job.Id, await TokenAsync(job), job.LeaseOwner!, RunOutcome.Succeeded(), Ct);
                break;
            case 5 when Pick(JobState.Processing) is { } job:
                await store.EndRunAsync(job.Id, await TokenAsync(job), job.LeaseOwner!, RunOutcome.Failed(_failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed), Ct);
                break;
            case 6 when Pick(JobState.Processing) is { } job:
                await store.EndRunAsync(job.Id, await TokenAsync(job), job.LeaseOwner!, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct);
                break;
            case 7 when Pick(JobState.Enqueued, JobState.Failed, JobState.Processing) is { } job:
                await store.CancelJobAsync(job.Id, "operator", Ct);
                break;
            case 8:
                Scope.PassTime(TimeSpan.FromMinutes(2));
                await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), node, Ct);
                await store.RecoverExpiredLeasesAsync(10, node, Ct);
                break;
            case 9 when Pick(JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled) is { } job:
                await store.RequeueJobAsync(job.Id, "operator", null, Ct);
                break;
            case 10 when Pick(JobState.Enqueued, JobState.Failed, JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled) is { } job:
                await store.DeleteJobAsync(job.Id, "operator", Ct);
                break;
            case 11 when Pick(JobState.Processing) is { } job:
                if (job.CancellationRequested)
                {
                    await store.EndRunAsync(job.Id, await TokenAsync(job), job.LeaseOwner!, RunOutcome.Cancelled(), Ct);
                }
                else
                {
                    await store.EndRunAsync(job.Id, await TokenAsync(job), job.LeaseOwner!, RunOutcome.HandedBack, Ct);
                }

                break;
        }
    }

    // How a dropped connection reaches the caller: as the client's connection failure or timeout, or, while the client
    // reconfigures after it reconnected, as its finding no server for the key.
    private static bool IsDrop(Exception exception) =>
        exception is RedisConnectionException or RedisTimeoutException
        || (exception is InvalidOperationException && exception.Source == typeof(IConnectionMultiplexer).Assembly.GetName().Name);

    private static bool Serves(ConnectionMultiplexer application)
    {
        try
        {
            return application.GetServer((RedisKey)"{default}").IsConnected;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Kills, from the admin connection, every connection of the multiplexer, and waits until it has reconnected, so the
    /// next step starts on a connection again: the fault under test is the drop around the script.
    /// </summary>
    private async Task KillAsync(ConnectionMultiplexer application)
    {
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRestored(object? sender, ConnectionFailedEventArgs e)
        {
            if (e.ConnectionType == ConnectionType.Interactive)
            {
                restored.TrySetResult();
            }
        }

        application.ConnectionRestored += OnRestored;
        try
        {
            foreach (var client in (await Server.AdminServer.ClientListAsync()).Where(c => c.Name == application.ClientName))
            {
                await Server.AdminServer.ExecuteAsync("CLIENT", "KILL", "ID", client.Id);
            }

            await restored.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            // The restored connection serves keys only once its handshake is done: until then GetServer throws.
            await Polling.UntilAsync(() => Task.FromResult(Serves(application)), "the multiplexer serves keys again", TimeSpan.FromSeconds(10));
        }
        finally
        {
            application.ConnectionRestored -= OnRestored;
        }
    }

    private enum Drop
    {
        None,
        BeforeScript,
        AfterScript,
    }
}
