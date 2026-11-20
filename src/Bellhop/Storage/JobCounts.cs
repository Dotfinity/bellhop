using System.Collections.Frozen;
using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// What <see cref="IJobStore.GetJobCountsAsync"/> read: how many jobs are in each state, and how many succeeded and how
/// many attempts failed in the window before <see cref="At"/>, as one consistent snapshot.
/// </summary>
public sealed class JobCounts
{
    /// <summary>Creates the answer.</summary>
    /// <param name="at">The store's time the counts were read at.</param>
    /// <param name="window">How far back from <paramref name="at"/> the recent counts reach.</param>
    /// <param name="byState">How many jobs are in each state, with an entry for every <see cref="JobState"/> value.</param>
    /// <param name="succeeded">How many transitions into <see cref="JobState.Succeeded"/> the window holds.</param>
    /// <param name="failedAttempts">How many transitions that ended a failed attempt the window holds.</param>
    /// <exception cref="ArgumentNullException"><paramref name="byState"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="byState"/> lacks a <see cref="JobState"/> value, or holds a negative count.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="window"/> is not positive, or <paramref name="succeeded"/> or <paramref name="failedAttempts"/> is
    /// negative.
    /// </exception>
    public JobCounts(DateTimeOffset at, TimeSpan window, IReadOnlyDictionary<JobState, long> byState, long succeeded, long failedAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(byState);
        ArgumentOutOfRangeException.ThrowIfNegative(succeeded);
        ArgumentOutOfRangeException.ThrowIfNegative(failedAttempts);
        foreach (var state in Enum.GetValues<JobState>())
        {
            if (!byState.ContainsKey(state))
            {
                throw new ArgumentException($"The counts have no entry for {state}.", nameof(byState));
            }
        }

        if (byState.Values.Any(static count => count < 0))
        {
            throw new ArgumentException("A count must not be negative.", nameof(byState));
        }

        At = at.ToUniversalTime();
        Window = window;
        ByState = byState.ToFrozenDictionary();
        Succeeded = succeeded;
        FailedAttempts = failedAttempts;
    }

    /// <summary>Gets the store's time the counts were read at, read once for all of them.</summary>
    public DateTimeOffset At { get; }

    /// <summary>Gets how far back from <see cref="At"/> the recent counts reach, as the call asked.</summary>
    public TimeSpan Window { get; }

    /// <summary>
    /// Gets how many jobs are in each state, with an entry for every <see cref="JobState"/> value, 0 where none is, so
    /// a missing entry never stands for none.
    /// </summary>
    public IReadOnlyDictionary<JobState, long> ByState { get; }

    /// <summary>
    /// Gets how many transitions into <see cref="JobState.Succeeded"/> were recorded later than <see cref="At"/> minus
    /// <see cref="Window"/> and not later than <see cref="At"/>; one exactly at the window's start is out.
    /// </summary>
    public long Succeeded { get; }

    /// <summary>
    /// Gets how many transitions in the same window as <see cref="Succeeded"/> ended a failed attempt: those recorded
    /// with <see cref="JobTransitionReason.Failed"/>, <see cref="JobTransitionReason.AttemptsExhausted"/>,
    /// <see cref="JobTransitionReason.RetryDeclined"/>, <see cref="JobTransitionReason.PermanentFailure"/>,
    /// <see cref="JobTransitionReason.Interrupted"/>, <see cref="JobTransitionReason.Timeout"/> or
    /// <see cref="JobTransitionReason.InlineFailure"/>.
    /// </summary>
    /// <remarks>
    /// A <see cref="JobTransitionReason.Shutdown"/> takes its attempt back and a cancellation is not the attempt's
    /// failure, so neither counts.
    /// </remarks>
    public long FailedAttempts { get; }

    /// <summary>The reasons that record a failed attempt, which <see cref="FailedAttempts"/> counts, for every store.</summary>
    internal static FrozenSet<JobTransitionReason> FailedAttemptReasons { get; } = FrozenSet.Create(
        JobTransitionReason.Failed,
        JobTransitionReason.AttemptsExhausted,
        JobTransitionReason.RetryDeclined,
        JobTransitionReason.PermanentFailure,
        JobTransitionReason.Interrupted,
        JobTransitionReason.Timeout,
        JobTransitionReason.InlineFailure);

    /// <inheritdoc/>
    public override string ToString() =>
        $"{nameof(JobCounts)} at {At:O} over {Window}: {Succeeded} succeeded, {FailedAttempts} failed attempts";
}
