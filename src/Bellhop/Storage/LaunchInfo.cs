using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>A recorded dashboard launch: who launched what, and when (<see cref="IJobStore.RecordLaunchAsync"/>).</summary>
public sealed class LaunchInfo
{
    /// <summary>Gets the id the store gave the launch: positive, and greater than the id of every earlier launch of its namespace.</summary>
    public required long Id { get; init; }

    /// <summary>Gets what the launch created.</summary>
    public required LaunchKind Kind { get; init; }

    /// <summary>Gets the name of the job type launched.</summary>
    public required string JobName { get; init; }

    /// <summary>Gets the id of the job a run-now or scheduled launch created; null for a recurring one. The job may be gone since.</summary>
    public JobId? JobId { get; init; }

    /// <summary>Gets the name of the recurring job a recurring launch added; null for any other. It may be gone since.</summary>
    public string? RecurringJobName { get; init; }

    /// <summary>Gets the principal name of the operator who launched it, exactly as <see cref="NewLaunch.LaunchedBy"/> gave it.</summary>
    public required string LaunchedBy { get; init; }

    /// <summary>Gets when it was launched, as <see cref="NewLaunch.LaunchedAt"/> gave it, at the store's time resolution.</summary>
    public required DateTimeOffset LaunchedAt { get; init; }
}
