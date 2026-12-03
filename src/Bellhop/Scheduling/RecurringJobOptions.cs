namespace Bellhop.Scheduling;

/// <summary>How a recurring job declared with <c>AddRecurring</c> evaluates its schedule and what its policies are.</summary>
public sealed record RecurringJobOptions
{
    internal static RecurringJobOptions Default { get; } = new();

    /// <summary>The clock the schedule is evaluated on; <see cref="TimeMode.Utc"/> by default.</summary>
    public TimeMode TimeMode { get; init; }

    /// <summary>
    /// The IANA time zone id, such as <c>Europe/Berlin</c>, for <see cref="TimeMode.Local"/>; it must be null in
    /// <see cref="TimeMode.Utc"/>.
    /// </summary>
    public string? TimeZone { get; init; }

    /// <summary>What the trigger does with due instants it missed; <see cref="MisfirePolicy.RunOnce"/> by default.</summary>
    public MisfirePolicy MisfirePolicy { get; init; }

    /// <summary>
    /// The most occurrences one trigger creates under <see cref="MisfirePolicy.RunAll"/>, from 1 to
    /// <see cref="RecurringJobRecord.MaxRunAllLimit"/>; 1 by default. Every on-time instant gets its occurrence, beyond
    /// it if need be; the most recent missed instants fill what is left, and the older ones are dropped. Only
    /// <see cref="MisfirePolicy.RunAll"/> runs more than one missed instant, so with any other policy it must stay 1.
    /// </summary>
    public int MaxRunAllOccurrences { get; init; } = 1;

    /// <summary>What happens when an occurrence falls due before the earlier one finished; <see cref="OverlapPolicy.Skip"/> by default.</summary>
    public OverlapPolicy OverlapPolicy { get; init; }

    /// <summary>
    /// How many occurrences may wait at once under <see cref="OverlapPolicy.Queue"/>, at least 1; 1 by default. Beyond
    /// it a new occurrence is skipped. Only <see cref="OverlapPolicy.Queue"/> keeps occurrences waiting, so with any
    /// other policy it must stay 1.
    /// </summary>
    public int MaxQueuedOccurrences { get; init; } = 1;

    /// <summary>What happens once no running worker node declares the job; <see cref="OrphanPolicy.Orphan"/> by default.</summary>
    public OrphanPolicy OrphanPolicy { get; init; }

    /// <summary>
    /// Whether an operator may edit the stored definition at runtime. The edit lasts until the declaration in code or configuration itself
    /// changes; false by default.
    /// </summary>
    public bool AllowRuntimeOverride { get; init; }

    /// <summary>
    /// The start of the job's validity window: the earliest instant of its schedule that the trigger creates an
    /// occurrence for; null for no start. The bound is included and is a whole number of seconds.
    /// </summary>
    /// <remarks>
    /// Instants outside the window are not occurrences of the job at all: none is created for them on schedule, none is
    /// recorded as missed, and the job's next run is its first instant in the window, or none once the window has
    /// ended. An instant is judged by its due time, so a late trigger's catch-up of an instant inside the window
    /// follows the misfire policy. Triggering the job now is not limited by the window.
    /// </remarks>
    public DateTimeOffset? ActiveFrom { get; init; }

    /// <summary>
    /// The end of the job's validity window: the latest instant of its schedule that the trigger creates an occurrence
    /// for; null for no end. The bound is included, is a whole number of seconds and is not before
    /// <see cref="ActiveFrom"/>. See <see cref="ActiveFrom"/> for what the window limits.
    /// </summary>
    public DateTimeOffset? ActiveUntil { get; init; }

    /// <summary>
    /// Checks that every policy is defined, that the queue's and RunAll's maximums fit their policies, that the validity
    /// window is whole seconds and does not end before it starts, and that the time mode and zone resolve to a zone.
    /// </summary>
    /// <returns>The zone the schedule is evaluated in.</returns>
    /// <exception cref="ArgumentException">An option is not valid; the message says which and why.</exception>
    internal TimeZoneInfo Validate()
    {
        RequireDefined(MisfirePolicy, nameof(MisfirePolicy));
        RequireDefined(OverlapPolicy, nameof(OverlapPolicy));
        RequireDefined(OrphanPolicy, nameof(OrphanPolicy));
        if (MaxQueuedOccurrences < 1)
        {
            throw new ArgumentException(
                $"The {nameof(MaxQueuedOccurrences)} {MaxQueuedOccurrences} is less than 1; at least one occurrence must be able to wait.",
                nameof(MaxQueuedOccurrences));
        }

        if (MaxRunAllOccurrences < 1 || MaxRunAllOccurrences > RecurringJobRecord.MaxRunAllLimit)
        {
            throw new ArgumentException(
                $"The {nameof(MaxRunAllOccurrences)} {MaxRunAllOccurrences} is not from 1 to {RecurringJobRecord.MaxRunAllLimit}.",
                nameof(MaxRunAllOccurrences));
        }

        if (MaxRunAllOccurrences != 1 && MisfirePolicy != MisfirePolicy.RunAll)
        {
            throw new ArgumentException(
                $"The {nameof(MaxRunAllOccurrences)} is {MaxRunAllOccurrences}, but the {nameof(MisfirePolicy)} is {MisfirePolicy}, " +
                $"which runs at most one missed instant per trigger. Set the {nameof(MisfirePolicy)} to {nameof(MisfirePolicy.RunAll)}, or " +
                $"leave {nameof(MaxRunAllOccurrences)} at 1.",
                nameof(MaxRunAllOccurrences));
        }

        if (MaxQueuedOccurrences != 1 && OverlapPolicy != OverlapPolicy.Queue)
        {
            throw new ArgumentException(
                $"The {nameof(MaxQueuedOccurrences)} is {MaxQueuedOccurrences}, but the {nameof(OverlapPolicy)} is {OverlapPolicy}, " +
                $"which keeps no occurrence waiting. Set the {nameof(OverlapPolicy)} to {nameof(OverlapPolicy.Queue)}, or leave " +
                $"{nameof(MaxQueuedOccurrences)} at 1.",
                nameof(MaxQueuedOccurrences));
        }

        if (ValidityWindow.FindProblem(ActiveFrom, ActiveUntil) is { } windowProblem)
        {
            throw new ArgumentException(windowProblem, nameof(ActiveUntil));
        }

        return ScheduleTimeZone.Resolve(TimeMode, TimeZone);
    }

    private static void RequireDefined<TEnum>(TEnum value, string name)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentException($"The {name} {value} is not defined.", name);
        }
    }
}
