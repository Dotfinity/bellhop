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

    /// <summary>What happens when an occurrence falls due before the earlier one finished; <see cref="OverlapPolicy.Skip"/> by default.</summary>
    public OverlapPolicy OverlapPolicy { get; init; }

    /// <summary>What happens once no running worker node declares the job; <see cref="OrphanPolicy.Orphan"/> by default.</summary>
    public OrphanPolicy OrphanPolicy { get; init; }

    /// <summary>
    /// Whether an operator may edit the stored definition at runtime. The edit lasts until the code definition itself
    /// changes; false by default.
    /// </summary>
    public bool AllowRuntimeOverride { get; init; }

    /// <summary>Checks that every policy is defined and that the time mode and zone resolve to a zone.</summary>
    /// <returns>The zone the schedule is evaluated in.</returns>
    /// <exception cref="ArgumentException">An option is not valid; the message says which and why.</exception>
    internal TimeZoneInfo Validate()
    {
        RequireDefined(MisfirePolicy, nameof(MisfirePolicy));
        RequireDefined(OverlapPolicy, nameof(OverlapPolicy));
        RequireDefined(OrphanPolicy, nameof(OrphanPolicy));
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
