namespace Bellhop.Docs.Migration.After;

/// <summary>The application's email service, which the Bellhop handlers call.</summary>
public interface IEmailSender
{
    /// <summary>Sends a new user's welcome email.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="ct">Cancels the send.</param>
    /// <returns>A task that completes once the email is sent.</returns>
    Task SendWelcomeAsync(Guid userId, CancellationToken ct);

    /// <summary>Sends a user's follow-up email.</summary>
    /// <param name="userId">The user.</param>
    /// <param name="ct">Cancels the send.</param>
    /// <returns>A task that completes once the email is sent.</returns>
    Task SendFollowUpAsync(Guid userId, CancellationToken ct);
}
