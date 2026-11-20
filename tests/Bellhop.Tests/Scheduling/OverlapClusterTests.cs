using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Tests.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Worker nodes running a Skip or Queue recurring job's occurrences while operators trigger it from several threads.
/// Every claim is checked under the cluster's lock against the store as that claim left it (<see cref="Cluster"/>), so
/// a claim that put a second occurrence job into Processing is caught.
/// </summary>
public sealed class OverlapClusterTests
{
    private const string Name = "nightly-sync";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<OverlapPolicy, int> Policies => new()
    {
        { OverlapPolicy.Skip, 1 },
        { OverlapPolicy.Queue, 1 },
        { OverlapPolicy.Queue, 2 },
    };

    [Theory]
    [Trait("Req", "INV-204")]
    [Trait("Req", "INV-205")]
    [Trait("Req", "REQ-224")]
    [MemberData(nameof(Policies))]
    public async Task NoTwoOccurrenceJobsProcessAtOnce_ForRandomTriggersReleasesFailuresAndCancels_OnThreeWorkerNodes(OverlapPolicy policy, int max)
    {
        var claimed = 0;
        await RandomCases.ForAllAsync(8, async random =>
        {
            await using var cluster = await Cluster.StartAsync([2, 2, 2], ["default"], released: false);
            var violations = new ConcurrentQueue<string>();
            var check = cluster.Store.OnClaim;
            cluster.Store.OnClaim = job =>
            {
                check?.Invoke(job);
                if (job is not null && Processing(cluster.Memory) > 1)
                {
                    violations.Enqueue($"The claim of job {job.Job.Id} put a second occurrence job of {Name} into Processing.");
                }
            };
            var manager = cluster.Operator.Host.Services.GetRequiredService<IRecurringJobManager>();
            await manager.AddAsync(Name, "0 * * * *", new WaitJob(0), new RecurringJobOptions { OverlapPolicy = policy, MaxQueuedOccurrences = max }, Ct);
            var number = 1;
            for (var step = 0; step < 120; step++)
            {
                switch (random.Next(8))
                {
                    case 0 or 1:
                        var burst = Enumerable.Range(0, random.Next(1, 4)).Select(_ => new WaitJob(number++, Throw: random.Next(4) == 0)).ToList();
                        var decided = await Task.WhenAll(burst.Select(job => Task.Run(() => manager.TriggerAsync(Name, job, Ct), Ct)));
                        decided.Should().OnlyContain(o => Enum.IsDefined(o.State));
                        break;
                    case 2 or 3:
                        if (cluster.Waiting is { Count: > 0 } waiting)
                        {
                            cluster.Release(random.Pick(waiting));
                        }

                        break;
                    case 4:
                        var jobs = (await cluster.Memory.GetOccurrencesAsync(Name, Ct)).Where(o => o.JobId is not null).ToList();
                        if (jobs.Count > 0)
                        {
                            await cluster.Operator.Client.CancelAsync(random.Pick(jobs).JobId!, Ct);
                        }

                        break;
                    case 5:
                        cluster.StoreClock.Now += TimeSpan.FromMinutes(random.Next(1, 4));
                        break;
                    default:
                        await cluster.PollAsync(1);
                        break;
                }
            }

            violations.Should().BeEmpty();
            cluster.Violations.Should().BeEmpty();
            claimed += cluster.Claims.Count;
        });

        claimed.Should().BeGreaterThan(50, "the runs must claim occurrence jobs often for the property to say anything");
    }

    // Runs under the cluster's lock, inside a claim, so no other claim can put a job into Processing meanwhile.
    private static int Processing(InMemoryJobStore memory) =>
        memory.GetOccurrencesAsync(Name, CancellationToken.None).GetAwaiter().GetResult()
            .Count(o => o.JobId is { } id && memory.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult() is { State: JobState.Processing });
}
