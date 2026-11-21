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
    /// The bulk enqueue, chains, continuations, batches and a recurring job's trigger run the jobs they store
    /// enqueued in the call too, and every call runs the continuations, chain steps and batch continuations that a job's
    /// outcome releases right after it, before it returns. A job whose concurrency key is held by as many processing jobs
    /// as its Max is not run by its own call but deferred: it runs on the call of the job holding the key, once that job
    /// ends. A job whose rate limit is reached stays enqueued for <see cref="BellhopTestHarness.RunPendingAsync"/>. A call
    /// that ran several jobs rethrows the first exception, once its other work is done.
    /// </para>
    /// <para>
    /// A schedule call (<see cref="IJobClient.ScheduleAsync{TJob}(TJob, DateTimeOffset, EnqueueOptions, CancellationToken)"/>)
    /// stores the job without running it, also for a time that is not in the future, when the job is stored enqueued:
    /// <see cref="BellhopTestHarness.RunPendingAsync"/> runs it once it is due on the test's clock. So does a requeued
    /// job (<see cref="IJobClient.RequeueAsync"/>): only the calls that create jobs enqueued run them.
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
