using Bellhop.Jobs;

namespace Bellhop.Docs.Migration.After;

/// <summary>The Bellhop continuation snippet, wrapped in a method that gives it its variables.</summary>
public static class Continuations
{
    /// <summary>Provisions a user's account, and sends the welcome email once that has succeeded.</summary>
    /// <param name="jobs">The job client.</param>
    /// <param name="userId">The user.</param>
    /// <param name="ct">Cancels the calls.</param>
    /// <returns>The continuation's result.</returns>
    public static async Task<EnqueueResult> ProvisionThenWelcomeAsync(IJobClient jobs, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        #region bellhop-continuation
        var provision = await jobs.EnqueueAsync(new ProvisionAccount(userId), ct: ct);
        var welcome = await jobs.ContinueWithAsync(provision.JobId, new SendWelcomeEmail(userId), ContinuationCondition.OnSuccess, ct: ct);
        #endregion

        return welcome;
    }
}
