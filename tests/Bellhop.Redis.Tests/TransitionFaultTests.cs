using Bellhop.Jobs;
using Bellhop.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests;

/// <summary>
/// The connection drops at seeded random points around the store's script calls: before a script is sent, so it never
/// runs, or after it ran and before its reply arrives, the store's connections killed by the server. Whatever the store
/// call made of it, every job is afterwards listed in exactly the structures its state calls for: one ready, working,
/// scheduled or retry structure, the lease set only while processing, the indexes of its state, queue and name, never a
/// mix of before and after.
/// </summary>
public sealed class TransitionFaultTests(RedisServer server) : RedisTest(server)
{
    private const int Steps = 60;
    private const double DropChance = 0.25;

    private static readonly string[] Nodes = ["node-a", "node-b"];
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    [Theory]
    [Trait("Req", "TECH-57")]
    [InlineData(11)]
    [InlineData(57)]
    [InlineData(570)]
    public async Task ConnectionDroppedAroundScriptCalls_LeavesEveryJobInExactlyTheStructuresOfItsState(int seed)
    {
        var random = new Random(seed);
        var application = await Scope.ConnectAsync();
        var (droppedBefore, droppedAfter) = (0, 0);
        var armed = false;
        var hooked = HookedMultiplexer.Wrap(
            application,
            beforeScript: _ =>
            {
                if (armed && random.NextDouble() < DropChance)
                {
                    droppedBefore++;
                    throw new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "The test dropped the connection before the script was sent.", null, CommandStatus.WaitingToBeSent);
                }

                return Task.CompletedTask;
            },
            afterScript: async _ =>
            {
                if (armed && random.NextDouble() < DropChance)
                {
                    droppedAfter++;
                    await KillAsync(application.ClientName);
                    throw new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "The test dropped the connection before the script's reply arrived.", null, CommandStatus.Sent);
                }
            });
        var store = Scope.CreateStore(hooked);
        var probe = new JobProbe(Server, store.Keys, ["default"], [0, 5], Nodes, ["PlainJob"]);
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
        var failed = 0;

        for (var i = 0; i < Steps; i++)
        {
            var ids = await probe.JobIdsAsync();
            armed = true;
            try
            {
                await TakeAsync(store, probe, ids, random);
            }
            catch (Exception exception) when (exception is RedisConnectionException or RedisTimeoutException)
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

        var node = Nodes[random.Next(Nodes.Length)];
        switch (random.Next(12))
        {
            case 0:
                await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: random.Next(2) * 5), "client", Ct);
                break;
            case 1:
                await store.CreateJobsAsync([new NewJob("PlainJob", "{}", "default"), new NewJob("PlainJob", "{}", "default", priority: 5)], "client", Ct);
                break;
            case 2 or 3:
                await store.ClaimJobAsync(new JobClaim(node, ["default"], ["PlainJob"], Lease), Ct);
                break;
            case 4 when Pick(JobState.Processing) is { } job:
                await store.MarkJobSucceededAsync(job.Id, await TokenAsync(job), job.LeaseOwner!, null, Ct);
                break;
            case 5 when Pick(JobState.Processing) is { } job:
                await store.MarkJobFailedAsync(job.Id, await TokenAsync(job), job.LeaseOwner!, Failure, TimeSpan.FromMinutes(1), JobTransitionReason.Failed, null, Ct);
                break;
            case 6 when Pick(JobState.Processing) is { } job:
                await store.MarkJobFailedAsync(job.Id, await TokenAsync(job), job.LeaseOwner!, Failure, null, JobTransitionReason.AttemptsExhausted, null, Ct);
                break;
            case 7 when Pick(JobState.Enqueued, JobState.Failed, JobState.Processing) is { } job:
                await store.CancelJobAsync(job.Id, "operator", Ct);
                break;
            case 8:
                Scope.PassTime(TimeSpan.FromMinutes(2));
                await store.PromoteDueJobsAsync(10, node, Ct);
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
                    await store.MarkJobCancelledAsync(job.Id, await TokenAsync(job), job.LeaseOwner!, null, null, Ct);
                }
                else
                {
                    await store.ReleaseJobAsync(job.Id, await TokenAsync(job), job.LeaseOwner!, Ct);
                }

                break;
        }
    }

    /// <summary>Kills, from the admin connection, every connection of the client name: the store's multiplexer reconnects on its next command.</summary>
    private async Task KillAsync(string clientName)
    {
        foreach (var client in (await Server.AdminServer.ClientListAsync()).Where(c => c.Name == clientName))
        {
            await Server.AdminServer.ExecuteAsync("CLIENT", "KILL", "ID", client.Id);
        }
    }
}
