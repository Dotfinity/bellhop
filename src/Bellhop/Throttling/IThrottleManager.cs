using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Throttling;

/// <summary>
/// Sets how many jobs with one concurrency key may be processing at once, and how many jobs with one rate-limit key may
/// start in a window. Each setting is kept in the store, so it holds for every node sharing the store at their next
/// claim and survives restarts and redeploys. It is registered by <see cref="BellhopBuilder.AddClient"/> and by
/// <see cref="BellhopBuilder.AddWorker(Action{BellhopWorkerOptions})"/>.
/// </summary>
/// <remarks>
/// <para>
/// A job names its keys in code, by type (<see cref="Attributes.ConcurrencyAttribute"/>,
/// <see cref="Attributes.RateLimitAttribute"/> or <see cref="JobMetadataBuilder"/>) or, for the concurrency key, per
/// enqueue (<see cref="EnqueueOptions.ConcurrencyKey"/>); the limits are set only here. A concurrency key with no
/// setting is a mutex: one of its jobs processes at a time. A rate-limit key with no rate limit is not limited. Keys are
/// 1 to <see cref="NewJob.MaxThrottleKeyLength"/> characters, with no control character and no white space at either
/// end, compared ordinally; one key's concurrency setting and rate limit are independent.
/// </para>
/// <para>
/// A limit counts the jobs that are processing, on any node, whichever queue they are in. None of these settings stops
/// a job that is already running: a lowered limit holds back the following claims until the jobs processing or the
/// starts in the window are below it. A job held back stays enqueued, with its attempt unchanged, and never holds back
/// the jobs behind it in its queue.
/// </para>
/// <para>
/// Every call answers whether it changed anything, so a repeated call is harmless and returns false. It works once the
/// node is running, as <see cref="IJobClient"/> does; earlier calls fail with <see cref="InvalidOperationException"/>. A
/// call that fails because the store failed is logged and thrown, and may have made its change; calling it again is safe.
/// </para>
/// </remarks>
public interface IThrottleManager
{
    /// <summary>
    /// Sets or removes the most jobs with a concurrency key that may be processing at once across all nodes. A Max
    /// lowered below the jobs already processing stops none of them; the key's next claim waits until fewer are.
    /// </summary>
    /// <param name="key">The concurrency key, compared ordinally.</param>
    /// <param name="max">The Max, at least 1; null to remove it, so the key is a mutex again.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the setting changed; false when it already was <paramref name="max"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The key is blank, padded, longer than <see cref="NewJob.MaxThrottleKeyLength"/>, or holds a control character or
    /// an unpaired surrogate.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="max"/> is less than 1.</exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> SetConcurrencyKeyMaxAsync(string key, int? max, CancellationToken ct = default);

    /// <summary>
    /// Sets, replaces or removes the rate limit of a rate-limit key. Setting one where none was set counts the starts
    /// from then on; replacing one judges the following starts against the new limit, counting the starts already
    /// recorded, which are the latest ones up to the old limit; removing one forgets the key's starts.
    /// </summary>
    /// <param name="key">The rate-limit key, compared ordinally.</param>
    /// <param name="limit">The rate limit; null to remove it, so the key's jobs start without limit.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>True when the rate limit changed; false when it already was <paramref name="limit"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The key is blank, padded, longer than <see cref="NewJob.MaxThrottleKeyLength"/>, or holds a control character or
    /// an unpaired surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<bool> SetRateLimitAsync(string key, RateLimit? limit, CancellationToken ct = default);

    /// <summary>Reads every key that has a concurrency setting or a rate limit, ordered by key (ordinal).</summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The settings as the store has them now; a key not listed is a mutex and is not rate-limited.</returns>
    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<IReadOnlyList<ThrottleSettings>> GetThrottlesAsync(CancellationToken ct = default);
}
