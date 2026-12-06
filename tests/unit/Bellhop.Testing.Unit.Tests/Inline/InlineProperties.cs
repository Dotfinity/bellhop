using Bellhop.Execution;
using Bellhop.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Testing.Tests.Inline;

/// <summary>
/// Inline execution's rules over seeded random cases, so a failure names the seed that reproduces it: a job runs once
/// per enqueue and before the call returns, and a scheduled job never runs before its time on the fake clock.
/// </summary>
public sealed class InlineProperties
{
    private const int _cases = 40;

    private static readonly DateTimeOffset _start = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-146")]
    [Trait("Req", "INV-131")]
    public async Task EveryHandler_RunsExactlyOncePerEnqueue_BeforeItsCallReturns_AndOnlyThrowingHandlersMakeTheCallThrow()
    {
        for (var seed = 1; seed <= _cases; seed++)
        {
            var random = new Random(seed);
            var script = new Script();
            await using var harness = await StartAsync(script, random);
            var enqueues = random.Next(1, 9);
            for (var key = 0; key < enqueues; key++)
            {
                var thrown = Failure(random);
                if (thrown is not null)
                {
                    script.Throw(key, thrown);
                }

                var options = new EnqueueOptions
                {
                    MaxAttempts = random.Next(1, 6),
                    RetryDelays = random.Next(2) == 0 ? null : [.. Enumerable.Range(0, random.Next(1, 4)).Select(_ => TimeSpan.FromSeconds(random.Next(0, 61)))],
                };

                Exception? caught = null;
                try
                {
                    await harness.Client.EnqueueAsync(new ScriptedJob(key), options, Ct);
                }
                catch (Exception exception)
                {
                    caught = exception;
                }

                script.RunsOf(key).Should().Be(1, $"seed {seed}: job {key} ran by the time its enqueue returned");
                caught.Should().BeSameAs(thrown, $"seed {seed}: job {key}'s call threw exactly what its handler threw, if anything");
            }

            await harness.RunPendingAsync(Ct);
            await harness.AdvanceTimeAsync(TimeSpan.FromDays(31), Ct);

            script.Runs.Should().HaveCount(enqueues, $"seed {seed}: no job ran again, past every backoff");
            harness.Jobs<ScriptedJob>().Should().AllSatisfy(
                job => job.State.Should().BeOneOf([JobState.Succeeded, JobState.DeadLettered], $"seed {seed}: no job waits for a retry"));
        }
    }

    [Fact]
    [Trait("Req", "INV-133")]
    [Trait("Req", "INV-131")]
    public async Task NoScheduledJob_RunsBeforeItsScheduledAtHasPassedOnTheFakeClock_AndEachRunsOnceAfterward()
    {
        for (var seed = 1; seed <= _cases; seed++)
        {
            var random = new Random(seed);
            var script = new Script();
            await using var harness = await StartAsync(script, random);
            var count = random.Next(1, 8);
            var due = new Dictionary<int, DateTimeOffset>();
            for (var key = 0; key < count; key++)
            {
                if (Failure(random) is { } thrown)
                {
                    script.Throw(key, thrown);
                }

                var delay = TimeSpan.FromSeconds(random.Next(1, 7200));
                due[key] = _start + delay;
                if (random.Next(2) == 0)
                {
                    await harness.Client.ScheduleAsync(new ScriptedJob(key), _start + delay, ct: Ct);
                }
                else
                {
                    await harness.Client.ScheduleAsync(new ScriptedJob(key), delay, ct: Ct);
                }
            }

            script.Runs.Should().BeEmpty($"seed {seed}: a schedule call runs nothing");
            for (var step = 0; step < 6; step++)
            {
                var by = TimeSpan.FromSeconds(random.Next(0, 1800));
                if (random.Next(2) == 0)
                {
                    await harness.AdvanceTimeAsync(by, Ct);
                }
                else
                {
                    harness.Time.Advance(by);
                    await harness.RunPendingAsync(Ct);
                }

                var now = harness.Time.GetUtcNow();
                foreach (var run in script.Runs)
                {
                    run.RanAt.Should().BeOnOrAfter(due[run.Key], $"seed {seed}: job {run.Key} never runs before its time");
                }

                due.Where(entry => entry.Value <= now).Select(entry => script.RunsOf(entry.Key))
                    .Should().AllSatisfy(runs => runs.Should().Be(1), $"seed {seed}: every job whose time passed ran once");
            }

            await harness.AdvanceTimeAsync(TimeSpan.FromDays(31), Ct);
            script.Runs.Select(run => run.Key).Should().BeEquivalentTo(due.Keys, $"seed {seed}: each ran once, failures never retried");
        }
    }

    /// <summary>An exception the handler throws, of each kind Inline execution must not retry; null for one that returns.</summary>
    private static Exception? Failure(Random random) => random.Next(5) switch
    {
        0 => new InvalidOperationException("broken"),
        1 => new OperationCanceledException("cancelled by the handler"),
        2 => new PermanentJobFailureException("never works"),
        3 => new TimeoutException("too slow"),
        _ => null,
    };

    private static Task<BellhopTestHarness> StartAsync(Script script, Random random)
    {
        var policy = random.Next(3);
        return BellhopTestHarness.StartAsync(
            bellhop => bellhop.UseInlineExecution().AddJob<ScriptedJob, ScriptedJobHandler>(),
            services =>
            {
                services.AddSingleton(script);
                if (policy > 0)
                {
                    services.AddSingleton<IRetryPolicy>(new FixedRetryPolicy(allows: policy == 1));
                }
            },
            new FakeTimeProvider(_start),
            Ct);
    }

    private sealed class FixedRetryPolicy(bool allows) : IRetryPolicy
    {
        public bool ShouldRetry(RetryContext context) => allows;
    }
}
