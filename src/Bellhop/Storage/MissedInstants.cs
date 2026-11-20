using System.Globalization;
using Bellhop.Scheduling;

namespace Bellhop.Storage;

/// <summary>
/// The due instants a recurring write passes over without running them, as the writer judged them from what it read,
/// for <see cref="IJobStore.WriteRecurringJobAsync"/> to record as a <see cref="RecurringMiss"/>.
/// </summary>
public sealed class MissedInstants
{
    /// <summary>Creates the description.</summary>
    /// <param name="first">The first missed instant.</param>
    /// <param name="last">The last missed instant; <paramref name="first"/> when one was missed.</param>
    /// <param name="count">How many instants were missed, at least 1.</param>
    /// <param name="dropped">How many of them, the oldest, get no occurrence: from 0 to <paramref name="count"/>.</param>
    /// <param name="droppedBy">What dropped them; null exactly when <paramref name="dropped"/> is 0.</param>
    /// <param name="catchUpOccurrences">
    /// How many of a trigger's occurrences, the first ones, were created for the missed instants; 0 for any other write.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">A count is out of range, or <paramref name="last"/> is before <paramref name="first"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="droppedBy"/> does not fit <paramref name="dropped"/>.</exception>
    public MissedInstants(DateTimeOffset first, DateTimeOffset last, long count, long dropped, RecurringMissDropReason? droppedBy, int catchUpOccurrences = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(dropped);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dropped, count);
        ArgumentOutOfRangeException.ThrowIfNegative(catchUpOccurrences);
        if (last < first || (count == 1 && last != first))
        {
            throw new ArgumentOutOfRangeException(
                nameof(last), last, string.Create(CultureInfo.InvariantCulture, $"The last missed instant must not be before the first, {first:O}, and is the first when one was missed."));
        }

        if (droppedBy is { } reason && !Enum.IsDefined(reason))
        {
            throw new ArgumentException("The reason the instants were dropped is not a defined value.", nameof(droppedBy));
        }

        if ((dropped == 0) != (droppedBy is null))
        {
            throw new ArgumentException("Dropped instants need what dropped them, and no instant dropped needs none.", nameof(droppedBy));
        }

        First = first.ToUniversalTime();
        Last = last.ToUniversalTime();
        Count = count;
        Dropped = dropped;
        DroppedBy = droppedBy;
        CatchUpOccurrences = catchUpOccurrences;
    }

    /// <summary>Gets the first missed instant, in UTC.</summary>
    public DateTimeOffset First { get; }

    /// <summary>Gets the last missed instant, in UTC.</summary>
    public DateTimeOffset Last { get; }

    /// <summary>Gets how many instants were missed.</summary>
    public long Count { get; }

    /// <summary>Gets how many of them, the oldest, get no occurrence.</summary>
    public long Dropped { get; }

    /// <summary>Gets what dropped them; null when none was dropped.</summary>
    public RecurringMissDropReason? DroppedBy { get; }

    /// <summary>Gets how many of a trigger's occurrences, the first ones, were created for the missed instants.</summary>
    public int CatchUpOccurrences { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Count} missed from {First:O} to {Last:O}, {Dropped} dropped{(DroppedBy is null ? string.Empty : $" by {DroppedBy}")}");
}
