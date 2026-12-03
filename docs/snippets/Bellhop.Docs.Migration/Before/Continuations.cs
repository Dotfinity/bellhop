using Hangfire;

namespace Bellhop.Docs.Migration.Before;

/// <summary>The Hangfire continuation snippet, wrapped in a method that gives it its variables.</summary>
public static class Continuations
{
    /// <summary>Provisions a user's account, and sends the welcome email once that has succeeded.</summary>
    /// <param name="jobs">The Hangfire job client.</param>
    /// <param name="userId">The user.</param>
    /// <returns>The continuation's job id.</returns>
    public static string ProvisionThenWelcome(IBackgroundJobClient jobs, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        #region hangfire-continuation
        var provisionId = jobs.Enqueue<IAccountProvisioner>(accounts => accounts.ProvisionAsync(userId, CancellationToken.None));
        var welcomeId = jobs.ContinueJobWith<IEmailSender>(provisionId, sender => sender.SendWelcomeAsync(userId, CancellationToken.None));
        #endregion

        return welcomeId;
    }
}
