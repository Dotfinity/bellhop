namespace Bellhop.Execution;

/// <summary>
/// Decides whether a job whose attempt failed is tried again. Register one in dependency injection with
/// <c>AddSingleton</c>, <c>AddScoped</c> or <c>AddTransient</c>, before or after <c>AddBellhop</c>, to replace the
/// default, which allows every retry.
/// </summary>
/// <remarks>
/// <para>
/// It is asked only when the job has attempts left and the exception is not a
/// <see cref="PermanentJobFailureException"/>; in those cases the job is dead-lettered without asking. When it allows
/// another attempt, the job is marked failed and enqueued again after its backoff: the retry delays set globally, on
/// the job type or when the job was enqueued. When it declines, the job is dead-lettered.
/// </para>
/// <para>
/// It is resolved from a dependency-injection scope created for the one decision, on the node that ran the attempt. If
/// it cannot be resolved or throws, the failure is logged and the job is tried again as if it had allowed it.
/// </para>
/// </remarks>
public interface IRetryPolicy
{
    /// <summary>Decides whether the failed attempt is followed by another.</summary>
    /// <param name="context">The job, the attempt that failed and its exception.</param>
    /// <returns>True to try the job again after its backoff; false to dead-letter it.</returns>
    bool ShouldRetry(RetryContext context);
}
