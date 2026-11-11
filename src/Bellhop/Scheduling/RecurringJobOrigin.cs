namespace Bellhop.Scheduling;

/// <summary>Where a stored recurring job was defined.</summary>
public enum RecurringJobOrigin
{
    /// <summary>In code, with the [Recurring] attribute or <c>AddRecurring</c>; worker nodes keep it in line with their code.</summary>
    Code = 0,

    /// <summary>At runtime, through the recurring job manager or the dashboard.</summary>
    Runtime = 1,

    /// <summary>In configuration, under <c>Bellhop:RecurringJobs</c>.</summary>
    Configuration = 2,
}
