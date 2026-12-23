using System.Runtime.CompilerServices;
using Bellhop.Scheduling;

namespace Bellhop.Storage;

/// <summary>
/// One write of a recurring job for <see cref="IJobStore.WriteRecurringJobAsync"/>: a new job, or the job as the writer
/// read it, what to store instead, and what the writer decided from its read, which the store checks at the write.
/// </summary>
public sealed class RecurringJobWrite
{
    /// <summary>Creates a write that replaces or removes the job, such as an edit, a pause, an orphaning or a removal.</summary>
    /// <param name="read">The job as the writer read it.</param>
    /// <param name="replacement">The job as it is to be stored, with the same name; null to remove the job.</param>
    /// <param name="landsBefore">
    /// The store time from which the writer's decision no longer holds, such as the job's next due instant after the
    /// writer read the time; the write lands only before it. Null for a write whose decision time does not change.
    /// </param>
    /// <param name="missed">
    /// The due instants the write passes over, all dropped by it, for the store to record; null when there are none.
    /// Only an <see cref="RecurringJobState.Active"/> job misses instants.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="read"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="replacement"/> has another name, or <paramref name="missed"/> does not describe a write that drops
    /// every instant it passes over.
    /// </exception>
    public RecurringJobWrite(
        RecurringJobRecord read, RecurringJobRecord? replacement, DateTimeOffset? landsBefore = null, MissedInstants? missed = null)
        : this(NameOf(read), read, replacement, landsBefore, isTrigger: false, occurrences: [], missed)
    {
        if (missed is not null &&
            (read.State != RecurringJobState.Active || missed.Dropped != missed.Count ||
             missed.DroppedBy == RecurringMissDropReason.MisfirePolicy || missed.CatchUpOccurrences != 0))
        {
            throw new ArgumentException(
                "Only an active job's write misses instants, and a write that is not a trigger drops every instant it misses, " +
                "for a reason other than the misfire policy.",
                nameof(missed));
        }
    }

    private RecurringJobWrite(
        string name,
        RecurringJobRecord? read,
        RecurringJobRecord? replacement,
        DateTimeOffset? landsBefore,
        bool isTrigger,
        IReadOnlyList<NewOccurrence> occurrences,
        MissedInstants? missed)
    {
        if (replacement is not null && !string.Equals(replacement.Name, name, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The replacement is named \"{replacement.Name}\", but the job read is \"{name}\"; a write replaces the job it read.",
                nameof(replacement));
        }

        Name = name;
        Read = read;
        Replacement = replacement;
        LandsBefore = landsBefore?.ToUniversalTime();
        IsTrigger = isTrigger;
        Occurrences = occurrences;
        Missed = missed;
    }

    /// <summary>Gets the recurring job's name.</summary>
    public string Name { get; }

    /// <summary>Gets the job as the writer read it; null for a write that adds a new one.</summary>
    public RecurringJobRecord? Read { get; }

    /// <summary>Gets the job as it is to be stored; null to remove it.</summary>
    public RecurringJobRecord? Replacement { get; }

    /// <summary>Gets the store time, in UTC, from which the write no longer lands; null for no such time.</summary>
    public DateTimeOffset? LandsBefore { get; }

    /// <summary>Gets whether the write is a scheduled trigger, which also needs the maintenance pause to be off.</summary>
    public bool IsTrigger { get; }

    /// <summary>Gets the occurrences a trigger creates, oldest first; empty for any other write.</summary>
    public IReadOnlyList<NewOccurrence> Occurrences { get; }

    /// <summary>Gets the due instants the write passes over without running them; null when there are none.</summary>
    public MissedInstants? Missed { get; }

    /// <summary>Creates a write that adds a new job, which lands only while no recurring job has its name.</summary>
    /// <param name="job">The job to store.</param>
    /// <returns>The write.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    public static RecurringJobWrite Add(RecurringJobRecord job) =>
        new(NameOf(job), read: null, job, landsBefore: null, isTrigger: false, occurrences: [], missed: null);

    /// <summary>
    /// Creates the write of a scheduled trigger: it moves the job's next run on and creates the occurrences its misfire
    /// policy calls for, in that order.
    /// </summary>
    /// <param name="read">The job as the trigger read it: active and due.</param>
    /// <param name="nextRunAt">The job's next run after the trigger; null when its schedule has no further occurrence.</param>
    /// <param name="landsBefore">
    /// The store time from which the trigger's decision no longer holds: the next due instant after it read the time,
    /// or the time an instant it judged on time becomes late, whichever is earlier; null when neither ever comes.
    /// </param>
    /// <param name="occurrences">The occurrences to create, oldest first, each of the read job's name; possibly none.</param>
    /// <param name="missed">The instants the trigger missed, dropped only by the misfire policy; null when it missed none.</param>
    /// <returns>The write.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="read"/> or <paramref name="occurrences"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// The job read is not active and due, an occurrence is another job's, or <paramref name="missed"/> does not fit the
    /// occurrences or names another reason than the misfire policy.
    /// </exception>
    public static RecurringJobWrite Trigger(
        RecurringJobRecord read,
        DateTimeOffset? nextRunAt,
        DateTimeOffset? landsBefore,
        IReadOnlyList<NewOccurrence> occurrences,
        MissedInstants? missed)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(occurrences);
        if (read is not { State: RecurringJobState.Active, NextRunAt: not null })
        {
            throw new ArgumentException("A trigger writes an active job with a next run.", nameof(read));
        }

        if (occurrences.Any(o => o is null || !string.Equals(o.RecurringJobName, read.Name, StringComparison.Ordinal)))
        {
            throw new ArgumentException($"Every occurrence of a trigger belongs to the job it read, \"{read.Name}\".", nameof(occurrences));
        }

        if (missed is not null &&
            ((missed.DroppedBy is { } reason && reason != RecurringMissDropReason.MisfirePolicy) ||
             missed.CatchUpOccurrences > occurrences.Count))
        {
            throw new ArgumentException(
                "A trigger drops missed instants only by its misfire policy, and creates at least the catch-up occurrences it names.",
                nameof(missed));
        }

        return new RecurringJobWrite(read.Name, read, read with { NextRunAt = nextRunAt }, landsBefore, isTrigger: true, [.. occurrences], missed);
    }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{nameof(RecurringJobWrite)} of {Name} ({(IsTrigger ? "trigger" : Read is null ? "add" : Replacement is null ? "removal" : "replacement")}, {Occurrences.Count} occurrences)";

    private static string NameOf(RecurringJobRecord job, [CallerArgumentExpression(nameof(job))] string? paramName = null)
    {
        ArgumentNullException.ThrowIfNull(job, paramName);
        return job.Name;
    }
}
