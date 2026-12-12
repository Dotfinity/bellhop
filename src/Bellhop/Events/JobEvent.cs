using Bellhop.Jobs;

namespace Bellhop.Events;

/// <summary>A job's transition, as <see cref="IJobEvents"/> hears of it.</summary>
public sealed class JobEvent
{
    /// <summary>Gets the job's id.</summary>
    public required JobId JobId { get; init; }

    /// <summary>Gets the job's stable name, as it is stored.</summary>
    public required string JobName { get; init; }

    /// <summary>Gets the job's queue.</summary>
    public required string Queue { get; init; }

    /// <summary>Gets the number of the attempt the transition belongs to; 0 for a job that has not been claimed yet.</summary>
    public required int Attempt { get; init; }

    /// <summary>Gets the id of the node that made the transition, where the event is raised.</summary>
    public required string Node { get; init; }

    /// <summary>
    /// Gets the exception the attempt failed with, for a failure, a dead letter or a cancellation whose last attempt threw
    /// or timed out (a <see cref="TimeoutException"/>); null otherwise, as for a job dead-lettered because its lease ended
    /// or cancelled because its handler honoured the cancellation.
    /// </summary>
    public Exception? Exception { get; init; }

    /// <summary>Creates the event of a transition of <paramref name="job"/>, made by <paramref name="node"/>.</summary>
    internal static JobEvent Of(JobInfo job, string node, Exception? exception = null) =>
        new() { JobId = job.Id, JobName = job.Name, Queue = job.Queue, Attempt = job.Attempt, Node = node, Exception = exception };
}
