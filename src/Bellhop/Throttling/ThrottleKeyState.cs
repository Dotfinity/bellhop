using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Throttling;

/// <summary>
/// One throttle key as <see cref="IJobStore.GetThrottleKeysAsync"/> reads it: its settings, the jobs holding it and the
/// jobs waiting for it.
/// </summary>
/// <remarks>
/// Holders and waiting jobs concern the key as a concurrency key; a key that is only a rate-limit key shows its
/// <see cref="RateLimit"/> with no holders and none waiting.
/// </remarks>
public sealed class ThrottleKeyState
{
    /// <summary>The most holders <see cref="Holders"/> lists.</summary>
    public const int MaxListedHolders = 20;

    /// <summary>The most keys one <see cref="IJobStore.GetThrottleKeysAsync"/> reads.</summary>
    internal const int MaxKeysPerRead = 1000;

    /// <summary>Gets the key, compared ordinally.</summary>
    public required string Key { get; init; }

    /// <summary>
    /// Gets the most jobs whose concurrency key this is that may be processing at once across all nodes; null when none
    /// is set, so the key is a mutex, held by one job at a time.
    /// </summary>
    public int? ConcurrencyKeyMax { get; init; }

    /// <summary>Gets the rate limit of the jobs whose rate-limit key this is; null when they are not rate-limited.</summary>
    public RateLimit? RateLimit { get; init; }

    /// <summary>
    /// Gets how many <see cref="JobState.Processing"/> jobs of every namespace hold the key as their concurrency key:
    /// the number a claim judges <see cref="ConcurrencyKeyMax"/> against.
    /// </summary>
    public required long Running { get; init; }

    /// <summary>
    /// Gets the ids of the store namespace's <see cref="JobState.Processing"/> jobs holding the key, ascending by id
    /// (ordinal), at most <see cref="MaxListedHolders"/> of them; empty when none of the namespace's jobs holds it.
    /// </summary>
    public required IReadOnlyList<JobId> Holders { get; init; }

    /// <summary>
    /// Gets how many of the store namespace's <see cref="JobState.Enqueued"/> jobs have the key as their concurrency key.
    /// </summary>
    public required long Waiting { get; init; }

    /// <summary>
    /// Gets when the longest-waiting of the <see cref="Waiting"/> jobs entered <see cref="JobState.Enqueued"/>, by the
    /// store's clock; null when none is waiting.
    /// </summary>
    public DateTimeOffset? WaitingSince { get; init; }

    /// <summary>Validates the arguments of <see cref="IJobStore.GetThrottleKeysAsync"/>, as every store does.</summary>
    /// <exception cref="ArgumentException"><paramref name="after"/> is not a key every store can keep.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is outside 1 to <see cref="MaxKeysPerRead"/>.</exception>
    internal static void ValidateRead(string? after, int maxCount)
    {
        if (after is not null && NewJob.FindIdentifierProblem(after, NewJob.MaxThrottleKeyLength) is { } problem)
        {
            throw new ArgumentException($"The key is not valid. {problem}", nameof(after));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxCount, MaxKeysPerRead);
    }
}
