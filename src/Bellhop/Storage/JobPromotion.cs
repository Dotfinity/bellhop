using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// What <see cref="IJobStore.PromoteDueJobsAsync"/> did: the jobs it moved, and how soon the next job falls due, so the
/// caller can promote again then rather than a whole poll later.
/// </summary>
public sealed class JobPromotion
{
    /// <summary>Creates the result.</summary>
    /// <param name="promoted">The ids of the jobs the call moved, the earliest due first; the list is kept as given.</param>
    /// <param name="nextDueIn">How long after the store's time the next job falls due; null for none within the look-ahead.</param>
    /// <exception cref="ArgumentNullException"><paramref name="promoted"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="nextDueIn"/> is zero or negative.</exception>
    public JobPromotion(IReadOnlyList<JobId> promoted, TimeSpan? nextDueIn)
    {
        ArgumentNullException.ThrowIfNull(promoted);
        if (nextDueIn is { } until)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(until, TimeSpan.Zero, nameof(nextDueIn));
        }

        Promoted = promoted;
        NextDueIn = nextDueIn;
    }

    /// <summary>Gets the ids of the jobs the call moved, the earliest due first.</summary>
    public IReadOnlyList<JobId> Promoted { get; }

    /// <summary>
    /// Gets how long after the store's time, as the call read it, the earliest job still waiting falls due; null when
    /// none falls due within the call's look-ahead.
    /// </summary>
    public TimeSpan? NextDueIn { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{nameof(JobPromotion)} ({Promoted.Count} jobs{(NextDueIn is { } until ? $", next due in {until}" : string.Empty)})";
}
