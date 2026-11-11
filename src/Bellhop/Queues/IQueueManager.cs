using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Queues;

/// <summary>
/// Pauses and resumes queues, limits how many of a queue's jobs run at once, and turns the maintenance pause on and
/// off. Each setting is kept in the store, so it holds for every node sharing the store at their next claim. It is
/// registered by <see cref="BellhopBuilder.AddClient"/> and by
/// <see cref="BellhopBuilder.AddWorker(Action{BellhopWorkerOptions})"/>.
/// </summary>
/// <remarks>
/// <para>
/// None of these settings stops a job that is already running, and none stops due scheduled jobs and retries from
/// being enqueued: they only hold back claims. A queue's jobs keep their state, attempt and place in the queue while
/// it is paused. Pausing a queue and the maintenance pause are independent: ending maintenance resumes no paused queue.
/// </para>
/// <para>
/// Every call answers whether it changed anything, so a repeated call is harmless and returns false. A queue need not
/// hold a job or be served by a worker: a queue paused before its first job holds that job back.
/// </para>
/// <para>
/// It works once the node is running, as <see cref="IJobClient"/> does; earlier calls fail with
/// <see cref="InvalidOperationException"/>. A call that fails because the store failed is logged and thrown, and may
/// have made its change; calling it again is safe.
/// </para>
/// </remarks>
public interface IQueueManager
{
    /// <summary>Pauses a queue: no node claims a job from it until it is resumed.</summary>
    /// <param name="queue">The queue's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the queue was active and is now paused; false when it already was paused.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="queue"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The queue is blank, padded, longer than <see cref="NewJob.MaxQueueLength"/>, or holds a control character or an
    /// unpaired surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> PauseAsync(string queue, CancellationToken ct = default);

    /// <summary>Resumes a paused queue: workers serving it claim its jobs again, in their order.</summary>
    /// <param name="queue">The queue's name.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the queue was paused and is now active; false when it already was active.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="queue"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The queue is blank, padded, longer than <see cref="NewJob.MaxQueueLength"/>, or holds a control character or an
    /// unpaired surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> ResumeAsync(string queue, CancellationToken ct = default);

    /// <summary>
    /// Sets or removes a queue's concurrency limit: the most of its jobs processing at once across all nodes. A limit
    /// lowered below the jobs already processing stops none of them; the queue's next claim waits until fewer are.
    /// </summary>
    /// <param name="queue">The queue's name.</param>
    /// <param name="limit">The limit, at least 1; null to remove it, so only each node's concurrency limit applies.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the limit changed; false when it already was <paramref name="limit"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="queue"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The queue is blank, padded, longer than <see cref="NewJob.MaxQueueLength"/>, or holds a control character or an
    /// unpaired surrogate.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is less than 1; pause the queue instead.</exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> SetConcurrencyLimitAsync(string queue, int? limit, CancellationToken ct = default);

    /// <summary>
    /// Turns the maintenance pause on: no node claims any job until it is turned off. Due jobs are still enqueued, and
    /// paused queues stay paused.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when maintenance was off and is now on; false when it already was on.</returns>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> StartMaintenanceAsync(CancellationToken ct = default);

    /// <summary>Turns the maintenance pause off: workers claim again from every queue that is not paused.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when maintenance was on and is now off; false when it already was off.</returns>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> EndMaintenanceAsync(CancellationToken ct = default);

    /// <summary>Reads whether maintenance is on, and every queue that is paused or has a concurrency limit.</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The settings as the store has them now.</returns>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<ProcessingControls> GetControlsAsync(CancellationToken ct = default);
}
