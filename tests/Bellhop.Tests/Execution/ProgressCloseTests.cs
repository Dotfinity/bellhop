using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Execution;

/// <summary>
/// Once a handler has returned, the reports it did not await never race its outcome: the write in flight ends before the
/// outcome is written, the report waiting behind it is dropped with its task completed, and a report made later through
/// the run's context makes no store call. In-memory store, fake clocks, a progress write held by the store's hook.
/// </summary>
public sealed class ProgressCloseTests
{
    private const string _label = "unawaited";

    private static readonly EnqueueOptions _noTimeout = new() { Timeout = TimeSpan.FromDays(30) };

    // Only bounds a wait on an event that is due at once, so a broken build fails instead of hanging.
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "INV-128")]
    public async Task AHandlerReturningWithoutAwaitingItsReports_HasTheWriteInFlightEndBeforeItsOutcome_TheWaitingReportDropped_AndLaterReportsReachNoStore()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var (entered, release) = (NewGate(), NewGate());
        Task? inFlight = null;
        Task? waiting = null;
        var script = new FlowScript().On(_label, (ctx, _, _) =>
        {
            inFlight = ctx.ReportProgressAsync(0.2, "in flight");
            waiting = ctx.ReportProgressAsync(0.3, "waiting");
            return Task.CompletedTask;
        });
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddFlowJobs(script));
        JobProgress? progressAtOutcome = null;
        node.Store.OnCompletion = id => progressAtOutcome = store.Job(id).Progress;
        node.Store.BeforeProgress = async (_, _, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        try
        {
            var id = (await node.Client.EnqueueAsync(new FlowJob(_label), _noTimeout, Ct)).JobId;
            await node.RunUntilAsync(
                () => (waiting?.IsCompleted ?? false) || node.Store.CompletionCalls > 0,
                "the handler returned, and the run either dropped the waiting report or wrote its outcome");

            node.Store.CompletionCalls.Should().Be(0, "the outcome is written only once the write in flight has ended");
            entered.Task.IsCompleted.Should().BeTrue();
            waiting!.IsCompletedSuccessfully.Should().BeTrue("the report still waiting once the handler returned is dropped, its task completed");
            inFlight!.IsCompleted.Should().BeFalse("its write is held");
            node.Store.ProgressWrites.Should().Equal([(0.2, "in flight")]);

            release.SetResult();
            await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

            await inFlight.WaitAsync(_within, Ct);
            progressAtOutcome.Should().NotBeNull("the write in flight was stored before the outcome");
            (progressAtOutcome!.Fraction, progressAtOutcome.Message).Should().Be((0.2, "in flight"));
            node.Store.ProgressWrites.Should().Equal([(0.2, "in flight")], "the dropped report never reached the store");
            node.Logged("StaleProgressRefused").Should().BeEmpty("no report reached the store once the run had ended");

            var late = script.Contexts[_label].ReportProgressAsync(0.9, "late");

            late.IsCompletedSuccessfully.Should().BeTrue("a report once the run has ended completes at once");
            node.Store.ProgressWrites.Should().HaveCount(1, "it makes no store call");
            (store.Job(id).Progress!.Fraction, store.Job(id).Progress!.Message).Should().Be((0.2, "in flight"));
            node.Logged("StaleProgressRefused").Should().BeEmpty();
            node.Logged("ProgressWriteFailed").Should().BeEmpty();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
