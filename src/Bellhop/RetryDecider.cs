using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop;

/// <summary>
/// Decides how a failed attempt ends: dead-lettered for a <see cref="PermanentJobFailureException"/>, at the job's last
/// attempt, or when the <see cref="IRetryPolicy"/> declines; otherwise failed, to be retried after its backoff. Never
/// throws: a policy that fails is logged and counts as allowing the retry.
/// </summary>
internal sealed class RetryDecider(IServiceScopeFactory scopes, ILogger<RetryDecider> logger)
{
    public async Task<RetryVerdict> DecideAsync(JobInfo job, Exception exception)
    {
        if (exception is PermanentJobFailureException)
        {
            return new RetryVerdict(null, JobTransitionReason.PermanentFailure);
        }

        if (job.Attempt >= job.MaxAttempts)
        {
            return new RetryVerdict(null, JobTransitionReason.AttemptsExhausted);
        }

        if (!await AllowsAsync(job, exception).ConfigureAwait(false))
        {
            return new RetryVerdict(null, JobTransitionReason.RetryDeclined);
        }

        return new RetryVerdict(RetryBackoff.Delay(DelaysOf(job), job.Attempt, Random.Shared.NextDouble()), JobTransitionReason.Failed);
    }

    // A failed policy must not cost the job its remaining attempts; the attempts still bound the retries.
    private async Task<bool> AllowsAsync(JobInfo job, Exception exception)
    {
        AsyncServiceScope scope;
        try
        {
            scope = scopes.CreateAsyncScope();
        }
        catch (Exception failure)
        {
            BellhopLog.RetryPolicyFailed(logger, job.Id, job.Name, failure);
            return true;
        }

        var allows = true;
        try
        {
            var policy = scope.ServiceProvider.GetRequiredService<IRetryPolicy>();
            allows = policy.ShouldRetry(new RetryContext
            {
                JobId = job.Id,
                JobName = job.Name,
                Queue = job.Queue,
                Attempt = job.Attempt,
                MaxAttempts = job.MaxAttempts,
                Exception = exception,
            });
        }
        catch (Exception failure)
        {
            BellhopLog.RetryPolicyFailed(logger, job.Id, job.Name, failure);
        }

        try
        {
            await scope.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            BellhopLog.RetryPolicyScopeDisposalFailed(logger, job.Id, job.Name, failure);
        }

        return allows;
    }

    // Stored data: another writer may have stored delays Bellhop would refuse.
    private IReadOnlyList<TimeSpan> DelaysOf(JobInfo job)
    {
        if (job.RetryDelays is { } delays && RetryBackoff.FindProblem(delays) is null)
        {
            return delays;
        }

        BellhopLog.StoredRetryDelaysInvalid(logger, job.Id);
        return RetryBackoff.DefaultDelays;
    }
}

/// <summary>How a failed attempt ends: retried after <see cref="Delay"/>, or dead-lettered when it is null, and why.</summary>
internal readonly record struct RetryVerdict(TimeSpan? Delay, JobTransitionReason Reason);
