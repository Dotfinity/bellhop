using Bellhop.Jobs;

namespace Bellhop.Execution;

/// <summary>A failed attempt, as <see cref="IRetryPolicy"/> is asked about it.</summary>
public sealed class RetryContext
{
    /// <summary>Gets the job's id.</summary>
    public required JobId JobId { get; init; }

    /// <summary>Gets the job's stable name, as it is stored.</summary>
    public required string JobName { get; init; }

    /// <summary>Gets the job's queue.</summary>
    public required string Queue { get; init; }

    /// <summary>Gets the number of the attempt that failed, from 1; always below <see cref="MaxAttempts"/>.</summary>
    public required int Attempt { get; init; }

    /// <summary>Gets how many attempts the job gets in all.</summary>
    public required int MaxAttempts { get; init; }

    /// <summary>
    /// Gets the exception the attempt failed with; a <see cref="TimeoutException"/> for an attempt that timed out, holding
    /// the handler's OperationCanceledException when it threw one.
    /// </summary>
    public required Exception Exception { get; init; }
}
