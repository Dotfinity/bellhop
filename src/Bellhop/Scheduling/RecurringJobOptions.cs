namespace Bellhop.Scheduling;

/// <summary>How a recurring job declared with <c>AddRecurring</c> evaluates its schedule.</summary>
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
}
