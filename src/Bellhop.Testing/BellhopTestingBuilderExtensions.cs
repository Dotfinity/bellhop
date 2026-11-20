using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Testing;

#pragma warning disable IDE0130 // In the namespace of the builder it extends, so UseInlineExecution needs no using.
namespace Bellhop;

/// <summary>Selects Inline execution, for tests.</summary>
public static class BellhopTestingBuilderExtensions
{
    /// <summary>
    /// Runs every job in the call that enqueues it (Inline execution), for tests: <see cref="IJobClient.EnqueueAsync"/>
    /// stores the job, runs its middleware and handler before it returns, and rethrows what the handler threw. Registers
    /// the client.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A job runs once: a failure is never retried, whatever the job's attempts and retry policy, and the job is
    /// dead-lettered, with reason <see cref="JobTransitionReason.InlineFailure"/> while it had attempts left. A job that
    /// the handler enqueues runs inside the handler's call in the same way, so its exception reaches the handler.
    /// </para>
    /// <para>
    /// A schedule call (<see cref="IJobClient.ScheduleAsync{TJob}(TJob, DateTimeOffset, EnqueueOptions, CancellationToken)"/>)
    /// stores the job without running it, also for a time that is not in the future, when the job is stored enqueued:
    /// <see cref="BellhopTestHarness.RunPendingAsync"/> runs it once it is due on the test's clock. So does a requeued
    /// job (<see cref="IJobClient.RequeueAsync"/>): only an enqueue runs its job in the call.
    /// </para>
    /// <para>
    /// The handler is awaited in the caller's call, with the caller's token, and no timeout is enforced. A node with
    /// Inline execution cannot also run the worker, whose claim loop could run the job first: its start fails, except in
    /// <see cref="BellhopTestHarness"/>, which runs the worker's work in its own calls.
    /// </para>
    /// </remarks>
    /// <param name="builder">The Bellhop builder.</param>
    /// <returns>The builder.</returns>
    public static BellhopBuilder UseInlineExecution(this BellhopBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.EnableInlineExecution();
    }
}
