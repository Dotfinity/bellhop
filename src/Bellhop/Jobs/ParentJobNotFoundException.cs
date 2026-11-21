namespace Bellhop.Jobs;

/// <summary>
/// A continuation was added to a parent job id that no stored job has, because no job ever had it or because the job was
/// deleted or removed by retention, so the call stored nothing.
/// </summary>
/// <remarks>A <see cref="JobNotFoundException"/> whose <see cref="JobNotFoundException.JobId"/> is the parent id.</remarks>
public sealed class ParentJobNotFoundException : JobNotFoundException
{
    /// <summary>Creates the exception.</summary>
    public ParentJobNotFoundException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    /// <param name="message">The message.</param>
    public ParentJobNotFoundException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public ParentJobNotFoundException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception for a refused call, as a test double of the client may.</summary>
    /// <param name="parentId">The parent id the call named.</param>
    /// <exception cref="ArgumentNullException"><paramref name="parentId"/> is null.</exception>
    public ParentJobNotFoundException(JobId parentId)
        : base(parentId, CreateMessage(parentId))
    {
    }

    /// <summary>Gets the parent id the call named; null when the exception was created without one.</summary>
    public JobId? ParentId => JobId;

    private static string CreateMessage(JobId parentId)
    {
        ArgumentNullException.ThrowIfNull(parentId);
        return $"No continuation was added: the store has no job {parentId} to continue. It never existed, or it was " +
            "deleted or removed by retention. Add the continuation to a job that is stored.";
    }
}
