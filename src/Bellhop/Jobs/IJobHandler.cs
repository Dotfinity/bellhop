namespace Bellhop.Jobs;

/// <summary>The behaviour of a job of type <typeparamref name="TJob"/>, constructed through dependency injection.</summary>
/// <typeparam name="TJob">The job type.</typeparam>
public interface IJobHandler<TJob>
    where TJob : IJob
{
    /// <summary>Runs one execution of the job.</summary>
    /// <param name="job">The job, read from its stored payload.</param>
    /// <param name="ctx">The context of this execution.</param>
    /// <param name="ct">Signalled when the execution should stop.</param>
    /// <returns>A task that completes when the execution ends.</returns>
    Task HandleAsync(TJob job, JobContext ctx, CancellationToken ct);
}

/// <summary>The behaviour of a job of type <typeparamref name="TJob"/> that produces a result.</summary>
/// <typeparam name="TJob">The job type.</typeparam>
/// <typeparam name="TResult">The type of the result.</typeparam>
public interface IJobHandler<TJob, TResult>
    where TJob : IJob<TResult>
{
    /// <summary>Runs one execution of the job and returns its result.</summary>
    /// <param name="job">The job, read from its stored payload.</param>
    /// <param name="ctx">The context of this execution.</param>
    /// <param name="ct">Signalled when the execution should stop.</param>
    /// <returns>The job's result.</returns>
    Task<TResult> HandleAsync(TJob job, JobContext ctx, CancellationToken ct);
}
