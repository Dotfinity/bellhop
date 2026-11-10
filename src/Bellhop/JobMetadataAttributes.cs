using System.Diagnostics.CodeAnalysis;

namespace Bellhop;

// Attributes hold values only; the registry validates them when the job type is registered, so reading one
// never throws.

/// <summary>Sets the queue jobs of this type are enqueued in.</summary>
/// <param name="name">The queue name.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class QueueAttribute(string name) : Attribute
{
    /// <summary>Gets the queue name.</summary>
    public string Name { get; } = name;
}

/// <summary>Sets the priority of jobs of this type within their queue.</summary>
/// <param name="priority">The priority.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class PriorityAttribute(int priority) : Attribute
{
    /// <summary>Gets the priority.</summary>
    public int Priority { get; } = priority;
}

/// <summary>
/// Sets how many attempts a job of this type gets in total, the first one included, and optionally the waits between
/// them.
/// </summary>
/// <param name="maxAttempts">The number of attempts, at least 1.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class RetryAttribute(int maxAttempts) : Attribute
{
    /// <summary>Gets the number of attempts.</summary>
    public int MaxAttempts { get; } = maxAttempts;

    /// <summary>
    /// Gets or sets the waits after failed attempts, in seconds, as <see cref="BellhopOptions.RetryDelays"/> describes
    /// them; null, the default, for the global delays. From 1 to 100 delays, each from 0 to 30 days.
    /// </summary>
    [SuppressMessage("Performance", "CA1819", Justification = "An attribute argument can only be an array.")]
    public int[]? DelaySeconds { get; set; }
}

/// <summary>Sets how long one execution of a job of this type may run.</summary>
/// <param name="seconds">The timeout in seconds, at least 1.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class TimeoutAttribute(int seconds) : Attribute
{
    /// <summary>Gets the timeout in seconds.</summary>
    public int Seconds { get; } = seconds;
}

/// <summary>Sets what happens when a job of this type is created with a unique key that an active job holds.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class UniqueAttribute : Attribute
{
    /// <summary>Gets or sets the duplicate policy.</summary>
    public DuplicatePolicy Policy { get; set; } = DuplicatePolicy.Ignore;
}

/// <summary>Sets the concurrency key that limits how many jobs of this type run at once across all nodes.</summary>
/// <param name="key">The concurrency key.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class ConcurrencyAttribute(string key) : Attribute
{
    /// <summary>Gets the concurrency key.</summary>
    public string Key { get; } = key;
}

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
