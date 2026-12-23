using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.Queues;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Scheduling.RecurringTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Worker nodes running a Skip or Queue recurring job's occurrences while operators trigger it from several threads, and
/// pause, resume, remove and add it back while triggers race them. Every claim is checked under the cluster's lock
/// against the store as that claim left it (<see cref="Cluster"/>), so a claim that put a second occurrence job into
/// Processing is caught. The job runs every minute, so the worker nodes' triggers create scheduled occurrences between
/// the trigger nows, under a misfire policy held for the run. After every step the last outcome must be one the
/// occurrence it names really reached, no instant has two scheduled occurrences, and once a removal and a waiting start
/// have both run nothing of the removed job waits.
/// </summary>
public sealed class OverlapClusterTests
{
    private const string _name = "nightly-sync";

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
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-203")]
    [MemberData(nameof(Policies))]
    public async Task NoTwoOccurrenceJobsProcessAtOnce_ForRandomTriggersReleasesFailuresAndCancels_OnThreeWorkerNodes(OverlapPolicy policy, int max)
    {
        var claimed = 0;
        var scheduled = 0;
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
                    violations.Enqueue($"The claim of job {job.Job.Id} put a second occurrence job of {_name} into Processing.");
                }
            };
            var manager = cluster.Operator.Host.Services.GetRequiredService<IRecurringJobManager>();
            var misfire = random.Pick([MisfirePolicy.RunOnce, MisfirePolicy.Skip, MisfirePolicy.RunAll]);
            var options = new RecurringJobOptions
            {
                OverlapPolicy = policy, MaxQueuedOccurrences = max, MisfirePolicy = misfire, MaxRunAllOccurrences = misfire == MisfirePolicy.RunAll ? 2 : 1,
            };
            await manager.AddAsync(_name, "* * * * *", new WaitJob(0), options, Ct);
            var number = 1;
            var triggeredNow = new ConcurrentDictionary<long, bool>();
            Task<RecurringOccurrence?>[] Burst() =>
            [
                .. Enumerable.Range(0, random.Next(1, 4))
                    .Select(_ => new WaitJob(number++, Throw: random.Next(4) == 0))
                    .Select(job => Task.Run(
                        async () =>
                        {
                            var occurrence = await UnlessRemovedAsync(() => manager.TriggerAsync(_name, job, Ct));
                            if (occurrence is not null)
                            {
                                triggeredNow[occurrence.Id] = true;
                            }

                            return occurrence;
                        },
                        Ct)),
            ];
            for (var step = 0; step < 120; step++)
            {
                switch (random.Next(10))
                {
                    case 0 or 1:
                        var decided = await Task.WhenAll(Burst());
                        decided.Should().OnlyContain(o => o == null || Enum.IsDefined(o.State));
                        break;
                    case 6:
                        // A pause or resume racing triggers: whichever lands first, the other is decided against it.
                        var pausing = random.Chance();
                        var change = Task.Run(() => UnlessRemovedAsync(() => pausing ? manager.PauseAsync(_name, Ct) : manager.ResumeAsync(_name, Ct)), Ct);
                        await Task.WhenAll(Burst().Append<Task>(change));
                        break;
                    case 7:
                        if (await cluster.Memory.RecurringAsync(_name) is null)
                        {
                            await manager.AddAsync(_name, "* * * * *", new WaitJob(0), options, Ct);
                            break;
                        }

                        // A removal racing triggers: a trigger that lands after it may still leave an occurrence waiting,
                        // which the next waiting start skips.
                        var removal = Task.Run(() => manager.RemoveAsync(_name, Ct), Ct);
                        await Task.WhenAll(Burst().Append<Task>(removal));
                        await cluster.Memory.StartWaitingOccurrencesAsync(RecurringOccurrences.BatchSize, "checker", Ct);
                        (await cluster.Memory.AllOccurrencesAsync(_name, Ct)).Should().NotContain(
                            o => o.State == RecurringOccurrenceState.Waiting, "nothing of a removed job waits once a waiting start has run");
                        break;
                    case 2 or 3:
                        if (cluster.Waiting is { Count: > 0 } waiting)
                        {
                            cluster.Release(random.Pick(waiting));
                        }

                        break;
                    case 4:
                        var jobs = (await cluster.Memory.AllOccurrencesAsync(_name, Ct)).Where(o => o.JobId is not null).ToList();
                        if (jobs.Count > 0)
                        {
                            await cluster.Operator.Client.CancelAsync(random.Pick(jobs).JobId!, Ct);
                        }

                        break;
                    case 5:
                        // Mostly on time, now and then after missing a few instants.
                        cluster.StoreClock.Now += random.Chance() ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(random.Next(2, 5));
                        await JobNode.RunTriggersAsync([.. cluster.Workers.Select(w => w.Node)]);
                        break;
                    default:
                        await cluster.PollAsync(1);
                        break;
                }

                await CheckLastOutcomeAsync(cluster.Memory, $"{policy}({max}), {misfire}, step {step}");
                var onSchedule = (await cluster.Memory.AllOccurrencesAsync(_name, Ct)).Where(o => !triggeredNow.ContainsKey(o.Id)).ToList();
                onSchedule.Select(o => o.ScheduledFor).Should().OnlyHaveUniqueItems($"{policy}({max}), {misfire}, step {step}: no instant gets two occurrences");
            }

            violations.Should().BeEmpty();
            cluster.Violations.Should().BeEmpty();
            claimed += cluster.Claims.Count;
            scheduled += (await cluster.Memory.AllOccurrencesAsync(_name, Ct)).Count(o => !triggeredNow.ContainsKey(o.Id));
        });

        claimed.Should().BeGreaterThan(50, "the runs must claim occurrence jobs often for the property to say anything");
        scheduled.Should().BeGreaterThan(10, "the workers must trigger the job on schedule for the property to say anything about it");
    }

    private static async Task<T?> UnlessRemovedAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (RecurringJobRejectedException rejected) when (rejected.Reason == RecurringJobRejection.NotFound)
        {
            return default;
        }
    }

    /// <summary>
    /// The last outcome names an occurrence that reached it: a skip with that reason, or a job in that final state. Each
    /// is final here, as nothing requeues, so the check holds while the workers go on.
    /// </summary>
    private static async Task CheckLastOutcomeAsync(InMemoryJobStore memory, string what)
    {
        if (await memory.LastOutcomeAsync(_name, Ct) is not { } last)
        {
            return;
        }

        var occurrence = (await memory.AllOccurrencesAsync(_name, Ct)).Single(o => o.Id == last.OccurrenceId);
        if (last.Kind == RecurringJobOutcomeKind.Skipped)
        {
            (occurrence.State, occurrence.SkipReason, last.JobId).Should().Be((RecurringOccurrenceState.Skipped, last.SkipReason, (JobId?)null), what);
            return;
        }

        last.JobId.Should().Be(occurrence.JobId, what);
        memory.Job(occurrence.JobId!).State.Should().Be(
            last.Kind switch
            {
                RecurringJobOutcomeKind.Succeeded => JobState.Succeeded,
                RecurringJobOutcomeKind.DeadLettered => JobState.DeadLettered,
                _ => JobState.Cancelled,
            },
            what);
    }

    // Runs under the cluster's lock, inside a claim, so no other claim can put a job into Processing meanwhile.
    private static int Processing(InMemoryJobStore memory) =>
        memory.AllOccurrencesAsync(_name, CancellationToken.None).GetAwaiter().GetResult()
            .Count(o => o.JobId is { } id && memory.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult() is { State: JobState.Processing });
}
