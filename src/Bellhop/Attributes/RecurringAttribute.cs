using Bellhop.Scheduling;

namespace Bellhop.Attributes;

/// <summary>Declares a recurring job that creates a job of this type on a schedule.</summary>
/// <param name="name">The recurring job's name, unique among recurring jobs.</param>
/// <param name="schedule">
/// The schedule in its text form: a 5- or 6-field cron expression such as <c>0 3 * * *</c>, or an interval such as
/// <c>@every 00:15:00</c> (see <see cref="Schedule.Parse(string)"/>).
/// </param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
public sealed class RecurringAttribute(string name, string schedule) : Attribute
{
    /// <summary>Gets the recurring job's name.</summary>
    public string Name { get; } = name;

    /// <summary>Gets the schedule's text form.</summary>
    public string Schedule { get; } = schedule;

    /// <summary>Gets or sets the clock the schedule is evaluated on; <see cref="TimeMode.Utc"/> by default.</summary>
    public TimeMode TimeMode { get; set; }

    /// <summary>
    /// Gets or sets the IANA time zone id, such as <c>Europe/Berlin</c>, for <see cref="TimeMode.Local"/>; it must be
    /// null in <see cref="TimeMode.Utc"/>.
    /// </summary>
    public string? TimeZone { get; set; }

    /// <summary>Gets or sets what the trigger does with due instants it missed; <see cref="MisfirePolicy.RunOnce"/> by default.</summary>
    public MisfirePolicy MisfirePolicy { get; set; }

    /// <summary>
    /// Gets or sets the most occurrences one trigger creates under <see cref="MisfirePolicy.RunAll"/>, from 1 to 1000; 1
    /// by default. Every on-time instant gets its occurrence, beyond it if need be. With any other policy it must stay 1.
    /// </summary>
    public int MaxRunAllOccurrences { get; set; } = 1;

    /// <summary>Gets or sets what happens when an occurrence falls due before the earlier one finished; <see cref="OverlapPolicy.Skip"/> by default.</summary>
    public OverlapPolicy OverlapPolicy { get; set; }

    /// <summary>
    /// Gets or sets how many occurrences may wait at once under <see cref="OverlapPolicy.Queue"/>, at least 1; 1 by
    /// default. With any other policy it must stay 1.
    /// </summary>
    public int MaxQueuedOccurrences { get; set; } = 1;

    /// <summary>Gets or sets what happens once no running worker node declares the job; <see cref="OrphanPolicy.Orphan"/> by default.</summary>
    public OrphanPolicy OrphanPolicy { get; set; }

    /// <summary>Gets or sets whether an operator may edit the stored definition at runtime; false by default.</summary>
    public bool AllowRuntimeOverride { get; set; }
}
