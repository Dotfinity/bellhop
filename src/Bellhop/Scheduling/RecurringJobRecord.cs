using System.Globalization;
using Bellhop.Storage;

namespace Bellhop.Scheduling;

/// <summary>
/// A recurring job as the store keeps it: its definition, where it was defined, its state and when it next runs. Stores
/// read and write it through <see cref="IJobStore.GetRecurringJobsAsync"/>,
/// <see cref="IJobStore.AddRecurringJobAsync"/> and <see cref="IJobStore.WriteRecurringJobAsync"/>.
/// </summary>
/// <remarks>Printing it never prints the payload.</remarks>
public sealed record RecurringJobRecord
{
    /// <summary>The largest <see cref="MaxRunAllOccurrences"/>: the most occurrences one trigger may create.</summary>
    public const int MaxRunAllLimit = 1000;

    /// <summary>Gets the recurring job's name, its identity in the store.</summary>
    public required string Name { get; init; }

    /// <summary>Gets where the job was defined. No reconciliation changes it.</summary>
    public required RecurringJobOrigin Origin { get; init; }

    /// <summary>Gets the job's state.</summary>
    public RecurringJobState State { get; init; }

    /// <summary>Gets the state the job had when it was orphaned, which it returns to; null unless it is orphaned.</summary>
    public RecurringJobState? StateBeforeOrphan { get; init; }

    /// <summary>Gets the stable name of the job type each occurrence creates.</summary>
    public required string JobName { get; init; }

    /// <summary>
    /// Gets the schedule's text: a cron expression or <c>@every</c> and an interval, which
    /// <see cref="Schedule.Parse(string)"/> reads, or the text of an application's own schedule.
    /// </summary>
    public required string Schedule { get; init; }

    /// <summary>Gets the clock the schedule is evaluated on.</summary>
    public TimeMode TimeMode { get; init; }

    /// <summary>Gets the IANA time zone id for <see cref="TimeMode.Local"/>; null in <see cref="TimeMode.Utc"/>.</summary>
    public string? TimeZone { get; init; }

    /// <summary>Gets what the trigger does with due instants it missed.</summary>
    public MisfirePolicy MisfirePolicy { get; init; }

    /// <summary>
    /// Gets the most occurrences one trigger creates under <see cref="MisfirePolicy.RunAll"/>, from 1 to
    /// <see cref="MaxRunAllLimit"/>; 1 by default. Every on-time instant gets its occurrence, beyond it if need be.
    /// </summary>
    public int MaxRunAllOccurrences { get; init; } = 1;

    /// <summary>Gets what happens when an occurrence falls due before the earlier one finished.</summary>
    public OverlapPolicy OverlapPolicy { get; init; }

    /// <summary>Gets how many occurrences may wait at once under <see cref="OverlapPolicy.Queue"/>, at least 1; 1 by default.</summary>
    public int MaxQueuedOccurrences { get; init; } = 1;

    /// <summary>Gets what happens once no running worker node declares a job defined in code or configuration.</summary>
    public OrphanPolicy OrphanPolicy { get; init; }

    /// <summary>Gets whether an operator may edit the definition of a job defined in code or configuration.</summary>
    public bool AllowRuntimeOverride { get; init; }

    /// <summary>
    /// Gets the start of the validity window, the earliest instant of the schedule the trigger creates an occurrence
    /// for, included; null for no start.
    /// </summary>
    public DateTimeOffset? ActiveFrom { get; init; }

    /// <summary>
    /// Gets the end of the validity window, the latest instant of the schedule the trigger creates an occurrence for,
    /// included; null for no end.
    /// </summary>
    public DateTimeOffset? ActiveUntil { get; init; }

    /// <summary>Gets the serialized job each occurrence gets, a JSON document; null for none.</summary>
    public string? Payload { get; init; }

    /// <summary>
    /// Gets the hash of the code or configuration definition last applied; null for a job defined at runtime. An
    /// operator's edit changes the definition but not the hash, so the edit lasts until the declaration itself changes. A
    /// configuration definition's hash starts with <c>configuration:</c>.
    /// </summary>
    public string? DefinitionHash { get; init; }

    /// <summary>Gets when the job next falls due, by the store's clock; null when its schedule has no further occurrence.</summary>
    public DateTimeOffset? NextRunAt { get; init; }

    /// <summary>
    /// Gets the version the store gave the record when it was last written. Every write gives a new one, never reused
    /// for the name even after the job is removed and added again, so <see cref="IJobStore.WriteRecurringJobAsync"/>
    /// can tell whether the record changed since it was read. A store ignores the version of a record it is given.
    /// </summary>
    public long Version { get; init; }

    /// <summary>
    /// Whether the schedule, time mode, zone and validity window are <paramref name="other"/>'s; when one differs,
    /// nextRunAt is computed again.
    /// </summary>
    internal bool HasSameScheduleAs(RecurringJobRecord other) =>
        HasSameRecurrenceAs(other) && ActiveFrom == other.ActiveFrom && ActiveUntil == other.ActiveUntil;

    /// <summary>Whether the schedule, time mode and zone are <paramref name="other"/>'s, so one schedule instance evaluates both.</summary>
    internal bool HasSameRecurrenceAs(RecurringJobRecord other) =>
        string.Equals(Schedule, other.Schedule, StringComparison.Ordinal) &&
        TimeMode == other.TimeMode &&
        string.Equals(TimeZone, other.TimeZone, StringComparison.Ordinal);

    /// <summary>Checks a record a store is given: what every store must be able to keep.</summary>
    /// <exception cref="ArgumentException">The record is not valid; the message says what is wrong.</exception>
    internal static void Validate(RecurringJobRecord job, string paramName)
    {
        ArgumentNullException.ThrowIfNull(job, paramName);
        if (FindProblem(job) is { } problem)
        {
            throw new ArgumentException($"The recurring job {Quote(job.Name)} cannot be stored. {problem}", paramName);
        }
    }

    /// <inheritdoc/>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Name} ({Origin}, {State}, {Schedule}, next run {NextRunAt:O}, version {Version})");

    private static string? FindProblem(RecurringJobRecord job)
    {
        if (job.Name is null)
        {
            return "Its name is null.";
        }

        if (NewJob.FindIdentifierProblem(job.Name, NewJob.MaxNameLength) is { } nameProblem)
        {
            return $"Its name is not valid. {nameProblem}";
        }

        if (job.JobName is null || NewJob.FindIdentifierProblem(job.JobName, NewJob.MaxNameLength) is not null)
        {
            return $"Its job name {Quote(job.JobName)} is not a valid job name.";
        }

        if (string.IsNullOrWhiteSpace(job.Schedule))
        {
            return "It has no schedule.";
        }

        if (!Enum.IsDefined(job.Origin) || !Enum.IsDefined(job.State) || !Enum.IsDefined(job.TimeMode) ||
            !Enum.IsDefined(job.MisfirePolicy) || !Enum.IsDefined(job.OverlapPolicy) || !Enum.IsDefined(job.OrphanPolicy))
        {
            return "One of its origin, state, time mode or policies is not a defined value.";
        }

        if (job.MaxQueuedOccurrences < 1)
        {
            return "Its MaxQueuedOccurrences is less than 1.";
        }

        if (job.MaxRunAllOccurrences < 1 || job.MaxRunAllOccurrences > MaxRunAllLimit)
        {
            return $"Its MaxRunAllOccurrences is not from 1 to {MaxRunAllLimit}.";
        }

        if (ValidityWindow.FindProblem(job.ActiveFrom, job.ActiveUntil) is { } windowProblem)
        {
            return windowProblem;
        }

        return (job.State, job.StateBeforeOrphan) switch
        {
            (RecurringJobState.Orphaned, null or RecurringJobState.Orphaned) =>
                "It is orphaned, so it needs the state it had before, Active or Paused.",
            (RecurringJobState.Orphaned, { } before) when !Enum.IsDefined(before) => "The state it had before it was orphaned is not a defined value.",
            (not RecurringJobState.Orphaned, not null) => "Only an orphaned job has a state from before it was orphaned.",
            _ => null,
        };
    }

    private static string Quote(string? value) => value is null ? "(null)" : $"\"{value}\"";
}
