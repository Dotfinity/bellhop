namespace Bellhop.Docs.GettingStarted.Acceptance;

/// <summary>The application's email service, which here only logs the welcome email it would send.</summary>
public sealed partial class LoggingEmailSender(ILogger<LoggingEmailSender> logger) : IEmailSender
{
    public Task SendWelcomeAsync(Guid userId, CancellationToken ct)
    {
        WelcomeSent(logger, userId);
        return Task.CompletedTask;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Sent the welcome email of user {UserId}.")]
    private static partial void WelcomeSent(ILogger logger, Guid userId);
}
