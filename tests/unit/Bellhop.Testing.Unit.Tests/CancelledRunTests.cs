using System.Collections.Concurrent;
using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Testing.Tests;

/// <summary>
/// A job whose cancellation is requested while the harness, or an Inline enqueue, runs it: once its handler ends, the
/// request decides the outcome as on a worker.
/// </summary>
public sealed class CancelledRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(BellhopTestHarness Harness, Script Script, Observer Events)> StartAsync(bool inline)
    {
        var script = new Script();
        var events = new Observer();
        var harness = await BellhopTestHarness.StartAsync(
            bellhop =>
            {
                bellhop.AddJob<ScriptedJob, ScriptedJobHandler>();
                if (inline)
                {
                    bellhop.UseInlineExecution();
                }
            },
            services => services.AddSingleton(script).AddSingleton<IJobEvents>(events),
            ct: Ct);
        return (harness, script, events);
    }

    /// <summary>A step that requests its own job's cancellation, then ends as <paramref name="end"/> says.</summary>
    private static Func<ScriptedJob, JobContext, IJobClient, CancellationToken, Task> CancelThen(Func<Task> end) =>
        async (_, ctx, client, ct) =>
        {
            (await client.CancelAsync(ctx.JobId, ct)).Should().Be(JobState.Processing, "a running job's cancellation is only requested");
            await end();
        };

    private static async Task<JobId> RunAsync(BellhopTestHarness harness, bool inline, int maxAttempts = 3)
    {
        if (!inline)
        {
            var id = (await harness.Client.EnqueueAsync(new ScriptedJob(1), new EnqueueOptions { MaxAttempts = maxAttempts }, Ct)).JobId;
            await harness.RunPendingAsync(Ct);
            return id;
        }

        try
        {
            await harness.Client.EnqueueAsync(new ScriptedJob(1), new EnqueueOptions { MaxAttempts = maxAttempts }, Ct);
        }
#pragma warning disable RCS1075 // The comment below says why the failure is dropped.
        catch (Exception)
#pragma warning restore RCS1075
        {
            // The handler's exception, rethrown by Inline execution; each test checks the job instead.
        }

        return harness.Jobs<ScriptedJob>().Single().Id;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "REQ-146")]
    public async Task AHandlerThatThrowsOperationCanceled_AfterItsCancellationWasRequested_CancelsTheJob(bool inline)
    {
        var (harness, script, events) = await StartAsync(inline);
        await using var _ = harness;
        script.On(1, CancelThen(() => Task.FromException(new OperationCanceledException("honoured the request"))));

        var id = await RunAsync(harness, inline);

        (await harness.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Cancelled);
        (await harness.Store.GetJobHistoryAsync(id, Ct))![^1].Reason.Should().Be(JobTransitionReason.Cancelled);
        events.Of(id).Should().Equal("started", "cancelled");
    }

    [Fact]
    [Trait("Req", "TECH-102")]
    public async Task AFailureThatWouldBeRetried_AfterTheCancellationWasRequested_CancelsTheJobInADrain()
    {
        var (harness, script, events) = await StartAsync(inline: false);
        await using var _ = harness;
        script.On(1, CancelThen(() => Task.FromException(new InvalidOperationException("broken"))));

        var id = await RunAsync(harness, inline: false);

        (await harness.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Cancelled, "a retry would run a job whose cancellation was requested");
        (await harness.Store.GetJobHistoryAsync(id, Ct))![^1].Failure!.Message.Should().Be("broken");
        events.Of(id).Should().Equal("started", "cancelled");
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "INV-131")]
    public async Task AFailureThatIsNotRetried_AfterTheCancellationWasRequested_StillDeadLettersTheJob(bool inline, int maxAttempts)
    {
        var (harness, script, events) = await StartAsync(inline);
        await using var _ = harness;
        script.On(1, CancelThen(() => Task.FromException(new InvalidOperationException("broken"))));

        var id = await RunAsync(harness, inline, maxAttempts);

        (await harness.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.DeadLettered, "Inline retries nothing, and a last attempt is dead-lettered on a worker too");
        (await harness.Store.GetJobHistoryAsync(id, Ct))![^1].Reason
            .Should().Be(inline ? JobTransitionReason.InlineFailure : JobTransitionReason.AttemptsExhausted);
        events.Of(id).Should().Equal("started", "dead-lettered");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "TECH-102")]
    [Trait("Req", "REQ-146")]
    public async Task AHandlerThatReturns_AfterItsCancellationWasRequested_Succeeds(bool inline)
    {
        var (harness, script, events) = await StartAsync(inline);
        await using var _ = harness;
        script.On(1, CancelThen(() => Task.CompletedTask));

        var id = await RunAsync(harness, inline);

        (await harness.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Succeeded);
        events.Of(id).Should().Equal("started", "succeeded");
    }

    public sealed class Observer : IJobEvents
    {
        private readonly ConcurrentQueue<(JobId JobId, string Event)> _events = new();

        public IReadOnlyList<string> Of(JobId id) => [.. _events.Where(e => e.JobId == id && e.Event != "enqueued").Select(e => e.Event)];

        public Task OnEnqueued(JobEvent jobEvent, CancellationToken ct) => Add(jobEvent, "enqueued");

        public Task OnStarted(JobEvent jobEvent, CancellationToken ct) => Add(jobEvent, "started");

        public Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => Add(jobEvent, "succeeded");

        public Task OnFailed(JobEvent jobEvent, CancellationToken ct) => Add(jobEvent, "failed");

        public Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct) => Add(jobEvent, "dead-lettered");

        public Task OnCancelled(JobEvent jobEvent, CancellationToken ct) => Add(jobEvent, "cancelled");

        private Task Add(JobEvent jobEvent, string name)
        {
            _events.Enqueue((jobEvent.JobId, name));
            return Task.CompletedTask;
        }
    }
}
