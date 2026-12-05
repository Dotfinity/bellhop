using System.Collections.Concurrent;
using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Execution;

/// <summary>A node's concurrency limit: its default, its setting, and that the store never shows more claims.</summary>
public sealed class ConcurrencyLimitTests
{
    /// <summary>Set by <see cref="DefaultLimit_InAProcessThatSeesOneProcessor_IsTwo"/> for the child process it starts.</summary>
    private const string _expectedProcessorsVariable = "BELLHOP_TEST_EXPECTED_PROCESSORS";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-106")]
    [Trait("Req", "INV-106")]
    [Trait("Req", "REQ-19")]
    public async Task DefaultLimit_IsTwiceTheProcessorsThisProcessSees_AndTheSummaryShowsIt()
    {
        if (Environment.GetEnvironmentVariable(_expectedProcessorsVariable) is { } expected)
        {
            Environment.ProcessorCount.Should().Be(int.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
        }

        var limit = 2 * Environment.ProcessorCount;
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));
        try
        {
            var ids = new List<JobId>();
            for (var i = 0; i < limit + 3; i++)
            {
                ids.Add((await node.Client.EnqueueAsync(new WaitJob(i), ct: Ct)).JobId);
            }

            await node.RunUntilAsync(() => gate.Running == limit, $"{limit} handlers run");
            for (var i = 0; i < 10; i++)
            {
                node.Clock.Advance(node.PollInterval);
                await Task.Delay(2, Ct);
            }

            store.ClaimsHeldBy(node.Id, ids).Should().Be(limit);
            ids.Count(id => store.Job(id).State == JobState.Enqueued).Should().Be(3);
            gate.MaxRunning.Should().Be(limit);
            node.Logged("NodeRunning").Single().Message.Should().Contain(
                $"concurrency {limit} (2 × {Environment.ProcessorCount} processors)");
            node.Logged("WorkerStarted").Single().Message.Should().Contain($"concurrency {limit} (2 ×");
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "REQ-106")]
    public async Task DefaultLimit_InAProcessThatSeesOneProcessor_IsTwo()
    {
        var test = $"{typeof(ConcurrencyLimitTests).FullName}.{nameof(DefaultLimit_IsTwiceTheProcessorsThisProcessSees_AndTheSummaryShowsIt)}";
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { typeof(ConcurrencyLimitTests).Assembly.Location, "-method", test, "-noColor", "-noLogo" })
        {
            start.ArgumentList.Add(argument);
        }

        // The runtime reads DOTNET_PROCESSOR_COUNT in place of the processors it sees, as a CPU-limited container does.
        start.Environment["DOTNET_PROCESSOR_COUNT"] = "1";
        start.Environment[_expectedProcessorsVariable] = "1";

        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync(Ct);
        var errors = child.StandardError.ReadToEndAsync(Ct);
        await child.WaitForExitAsync(Ct);
        var text = await output + await errors;

        child.ExitCode.Should().Be(0, text);
        text.Should().Contain("Total: 1, Errors: 0, Failed: 0, Skipped: 0", "the default-limit test ran once in the child and passed");
    }

    [Fact]
    [Trait("Req", "REQ-106")]
    [Trait("Req", "INV-106")]
    public async Task ConfiguredLimit_OfThree_RunsAtMostThreeJobsAtOnce_AndClaimsMoreAsTheyFinish()
    {
        var gate = new WaitGate();
        var observed = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
        var ids = new ConcurrentQueue<JobId>();
        var node = JobNode.Create(observed, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = 3));
        var mostHeld = 0;
        observed.OnClaim = _ => mostHeld = Math.Max(mostHeld, observed.ClaimsHeldBy(node.Id, ids));
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            try
            {
                for (var i = 0; i < 9; i++)
                {
                    ids.Enqueue((await node.Client.EnqueueAsync(new WaitJob(i), ct: Ct)).JobId);
                }

                for (var i = 0; i < 9; i++)
                {
                    await node.RunUntilAsync(() => gate.Started.Contains(i), $"job {i} started");
                    observed.ClaimsHeldBy(node.Id, ids).Should().BeLessThanOrEqualTo(3);
                    gate.Release(i);
                }

                await node.RunUntilAsync(() => ids.All(id => observed.Job(id).State == JobState.Succeeded), "every job succeeded");
                mostHeld.Should().Be(3, "the store never showed the node holding more than its limit, and it reached it");
                gate.MaxRunning.Should().Be(3);
            }
            finally
            {
                gate.ReleaseAll();
            }
        }
    }

    [Fact]
    [Trait("Req", "INV-106")]
    public async Task ClaimsHeldByANode_NeverExceedItsLimit_ForRandomLimitsJobCountsAndHandlerDurations()
    {
        await RandomCases.ForAllAsync(8, async random =>
        {
            var limit = random.Next(1, 7);
            var count = random.Next(1, (4 * limit) + 1);
            var gate = new WaitGate();
            var observed = new ObservedStore(new InMemoryJobStore(new ManualClock(JobNode.Start)));
            var ids = new ConcurrentQueue<JobId>();
            var node = JobNode.Create(observed, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = limit));
            var violations = new ConcurrentQueue<int>();
            observed.OnClaim = _ =>
            {
                var held = observed.ClaimsHeldBy(node.Id, ids);
                if (held > limit)
                {
                    violations.Enqueue(held);
                }
            };
            await using (node)
            {
                await node.Host.StartAsync(Ct);
                try
                {
                    for (var i = 0; i < count; i++)
                    {
                        ids.Enqueue((await node.Client.EnqueueAsync(new WaitJob(i), ct: Ct)).JobId);
                    }

                    // Handlers end in a random order after random numbers of polls.
                    var pending = Enumerable.Range(0, count).OrderBy(_ => random.Next()).ToList();
                    await node.RunUntilAsync(
                        () => ids.All(id => observed.Job(id).State == JobState.Succeeded),
                        "every job succeeded",
                        meanwhile: () =>
                        {
                            var running = pending.Where(n => gate.Started.Contains(n)).ToList();
                            if (running.Count > 0 && random.Next(3) == 0)
                            {
                                var next = random.Pick(running);
                                pending.Remove(next);
                                gate.Release(next);
                            }

                            gate.Running.Should().BeLessThanOrEqualTo(limit);
                        });

                    violations.Should().BeEmpty($"the limit is {limit}");
                    gate.MaxRunning.Should().BeLessThanOrEqualTo(limit);
                }
                finally
                {
                    gate.ReleaseAll();
                }
            }
        });
    }

    [Fact]
    [Trait("Req", "TECH-35")]
    [Trait("Req", "INV-106")]
    public async Task HundredsOfAwaitingHandlers_RunAtOnce_OnFarFewerThreads()
    {
        const int limit = 400;
        var gate = new WaitGate();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = limit));
        try
        {
            var ids = new List<JobId>();
            for (var i = 0; i < limit + 20; i++)
            {
                ids.Add((await node.Client.EnqueueAsync(new WaitJob(i), ct: Ct)).JobId);
            }

            await node.RunUntilAsync(() => gate.Running == limit, $"{limit} handlers run at once");

            store.ClaimsHeldBy(node.Id, ids).Should().Be(limit);
            var threads = Process.GetCurrentProcess().Threads.Count;
            threads.Should().BeLessThan(limit / 2, "each job is an async task, not a thread of its own");
        }
        finally
        {
            gate.ReleaseAll();
        }
    }

    [Fact]
    [Trait("Req", "TECH-35")]
    public void ClaimLoop_StartsNoThread_AndBlocksOnNoTask()
    {
        // Inspection backed by the core's references: no thread is created and no task is waited on synchronously.
        var referenced = CoreAssembly.ReferencedMembers();
        referenced.Should().NotContain("System.Threading.Thread..ctor");
        referenced.Should().NotContain("System.Threading.Tasks.Task.Wait");
        referenced.Should().NotContain("System.Threading.Tasks.Task.WaitAll");
        referenced.Should().NotContain("System.Threading.Tasks.Task.get_Result");
        referenced.Should().NotContain("(generic).get_Result", "no Task<T>.Result");
        referenced.Should().NotContain("System.Threading.SemaphoreSlim.Wait");
        referenced.Should().Contain("Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateAsyncScope");
    }

    [Fact]
    [Trait("Req", "REQ-106")]
    public void ConcurrencyOption_IsAWorkerOption_OnAddWorker()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddBellhop(b => b.AddWorker(o => o.Concurrency = 7));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<BellhopWorker>().ConcurrencyLimit.Should().Be(7);
    }
}
