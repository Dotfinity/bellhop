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
}
