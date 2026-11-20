using Bellhop.Scheduling;

namespace Bellhop.Storage;

/// <summary>What a write of <see cref="IJobStore.WriteRecurringJobAsync"/> that landed did.</summary>
public sealed class RecurringJobWriteResult
{
    /// <summary>Creates the answer.</summary>
    /// <param name="written">The job as stored, with its new version; null when the write removed it.</param>
    /// <param name="occurrences">What the write decided for each occurrence it created, in creation order; empty for none.</param>
    /// <param name="miss">The record of the instants it missed; null when it recorded none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="occurrences"/> is null.</exception>
    public RecurringJobWriteResult(RecurringJobRecord? written, IReadOnlyList<OccurrenceDecision> occurrences, RecurringMiss? miss)
    {
        ArgumentNullException.ThrowIfNull(occurrences);
        Written = written;
        Occurrences = occurrences;
        Miss = miss;
    }

    /// <summary>Gets the job as stored, with its new version; null when the write removed it.</summary>
    public RecurringJobRecord? Written { get; }

    /// <summary>Gets what the write decided for each occurrence it created, in creation order.</summary>
    public IReadOnlyList<OccurrenceDecision> Occurrences { get; }

    /// <summary>Gets the record of the instants the write missed; null when it recorded none.</summary>
    public RecurringMiss? Miss { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{nameof(RecurringJobWriteResult)} ({Written?.ToString() ?? "removed"}, {Occurrences.Count} occurrences{(Miss is null ? string.Empty : $", {Miss}")})";
}
