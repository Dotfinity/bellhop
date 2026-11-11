namespace Bellhop.Jobs;

/// <summary>
/// Marks a type as a job: plain serializable data, stored under its job name, whose behaviour lives in an
/// <see cref="IJobHandler{TJob}"/>.
/// </summary>
public interface IJob;

/// <summary>
/// Marks a type as a job that produces a result, handled by an <see cref="IJobHandler{TJob, TResult}"/>.
/// </summary>
/// <typeparam name="TResult">The type of the result the handler returns.</typeparam>
/// <remarks>A job type implements either <see cref="IJob"/> or one <see cref="IJob{TResult}"/>, never both.</remarks>
public interface IJob<TResult>;
