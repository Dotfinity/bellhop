using System.Globalization;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Logging;

/// <summary>
/// The measurement of the job-scoped log context: a test logger provider that reads scopes records every line written
/// during several handlers running at once, through their context's logger, an injected logger, a task they start and a
/// callback that does not flow their context, and every one of those lines carries the five scope properties of the job
/// whose handler wrote it, once each.
/// </summary>
public sealed class JobLogScopeTests
{
    private static readonly string[] _scopeKeys = ["JobId", "JobName", "Attempt", "Queue", "CorrelationId"];

    private static readonly HashSet<string> _handlerCategories = new(StringComparer.Ordinal)
    {
        typeof(LogJobHandler).FullName!,
        typeof(UncapturedLogJobHandler).FullName!,
        typeof(NamedLogJobHandler).FullName!,
        typeof(LogScript).FullName!,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-56")]
    [Trait("Req", "TECH-16")]
    public async Task EveryLineWrittenDuringAHandler_OfJobsRunningAtOnce_CarriesJobIdJobNameAttemptQueueAndCorrelationIdOfItsJob_OnceEach()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var scoped = new ScopeCapturingLoggerProvider();
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var jobs = new (string Label, IJob Job, string Name, string Queue, string? CorrelationId)[]
        {
            ("plain", new LogJob("plain"), "LogJob", "default", "order-1"),
            ("uncaptured", new UncapturedLogJob("uncaptured"), "UncapturedLogJob", "mail", "order-2"),
            ("named", new NamedLogJob("named"), "billing.export-log", "reports", null),
            ("retried", new LogJob("retried"), "LogJob", "exports", "order-4"),
        };
        var script = new LogScript();
        foreach (var (label, _, _, _, _) in jobs)
        {
            script.On(label, async (ctx, injected, ct) =>
            {
                await WriteAsync(ctx, injected, label, phase: 0);
                if (label == "retried" && ctx.Attempt == 1)
                {
                    throw new InvalidOperationException("the first attempt fails");
                }

                Interlocked.Increment(ref started);
                await go.Task.WaitAsync(ct);
                await WriteAsync(ctx, injected, label, phase: 1);
            });
        }

        // Stored before the node starts, so the test sets each job's name, queue and correlation id, none included.
        var ids = new Dictionary<string, JobId>(StringComparer.Ordinal);
        foreach (var (label, job, name, queue, correlationId) in jobs)
        {
            var created = await store.CreateJobAsync(
                new NewJob(
                    name,
                    JsonSerializer.Serialize<object>(job),
                    queue,
                    retryDelays: [TimeSpan.FromSeconds(1)],
                    timeout: TimeSpan.FromDays(30),
                    correlationId: correlationId),
                "client",
                Ct);
            ids[label] = created.JobId;
        }

        await using var node = await JobNode.StartAsync(store, worker: true, configure: b =>
        {
            b.Services.AddLogging(logging => logging.AddProvider(scoped));
            b.AddLogJobs(script).AddWorker(o =>
            {
                o.Concurrency = jobs.Length;
                o.Queues = ["default", "mail", "reports", "exports"];
            });
        });
        try
        {
            await node.RunUntilAsync(
                () => Volatile.Read(ref started) == jobs.Length,
                "every handler runs at once, the retried one on its second attempt",
                meanwhile: () =>
                {
                    // Only while the retry waits, so the store's clock never runs past the held runs' leases.
                    if (store.Job(ids["retried"]).State is JobState.Failed or JobState.Scheduled)
                    {
                        storeClock.Now += TimeSpan.FromSeconds(1);
                    }
                });
            go.SetResult();
            await node.RunUntilAsync(() => ids.Values.All(id => store.Job(id).State == JobState.Succeeded), "every job succeeded");

            var lines = scoped.Entries.Where(e => _handlerCategories.Contains(e.Category)).ToList();
            lines.Select(e => Written(e).Label).Should().OnlyContain(label => ids.ContainsKey(label), "only the handlers write in these categories");
            lines.GroupBy(e => (Written(e).Label, Written(e).Attempt)).ToDictionary(g => g.Key, g => g.Count()).Should().BeEquivalentTo(
                new Dictionary<(string, int), int>
                {
                    [("plain", 1)] = 8,
                    [("uncaptured", 1)] = 8,
                    [("named", 1)] = 8,
                    [("retried", 1)] = 4,
                    [("retried", 2)] = 8,
                },
                "every line the handlers wrote was recorded, four ways in each phase");
            lines.Should().AllSatisfy(line =>
            {
                var (label, attempt) = Written(line);
                var job = jobs.Single(j => j.Label == label);
                var expected = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["JobId"] = ids[label].Value,
                    ["JobName"] = job.Name,
                    ["Attempt"] = attempt,
                    ["Queue"] = job.Queue,
                    ["CorrelationId"] = job.CorrelationId,
                };
                foreach (var key in _scopeKeys)
                {
                    line.Scope.Where(p => p.Key == key).Select(p => p.Value)
                        .Should().ContainSingle("the line '{0}' carries {1} once", line.Message, key)
                        .Which.Should().Be(expected[key], "the line '{0}' carries its own job's {1}", line.Message, key);
                }
            });
        }
        finally
        {
            go.TrySetResult();
        }
    }

    /// <summary>Writes one line each way a handler can: its context's logger, the injected one, a task it starts, and a callback that does not flow its context.</summary>
    private static async Task WriteAsync(JobContext ctx, ILogger injected, string label, int phase)
    {
        var number = (100 * ctx.Attempt) + (10 * phase);
        LogLines.Line(ctx.Logger, LogLevel.Information, label, number, "context");
        LogLines.Line(injected, LogLevel.Information, label, number + 1, "injected");
        await Task.Run(() => LogLines.Line(injected, LogLevel.Information, label, number + 2, "task"));
        Task flowless;
        using (ExecutionContext.SuppressFlow())
        {
            flowless = Task.Run(() => LogLines.Line(ctx.Logger, LogLevel.Information, label, number + 3, "callback"));
        }

        await flowless;
    }

    /// <summary>The label and attempt a line was written with, from its message "{label} line {number} via {via}".</summary>
    private static (string Label, int Attempt) Written(ScopeCapturingLoggerProvider.ScopedEntry line)
    {
        var words = line.Message.Split(' ');
        return (words[0], int.Parse(words[2], CultureInfo.InvariantCulture) / 100);
    }
}
