// Application/Email.cs
public interface IEmailSender
{
    Task SendWelcomeAsync(Guid userId, CancellationToken ct);

    Task SendFollowUpAsync(Guid userId, CancellationToken ct);
}

// Stands for your email service: it logs each email instead of sending it.
public sealed partial class LoggingEmailSender(ILogger<LoggingEmailSender> logger) : IEmailSender
{
    public Task SendWelcomeAsync(Guid userId, CancellationToken ct)
    {
        Sending(logger, "welcome", userId);
        return Task.CompletedTask;
    }

    public Task SendFollowUpAsync(Guid userId, CancellationToken ct)
    {
        Sending(logger, "follow-up", userId);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sending the {Email} email to user {UserId}.")]
    private static partial void Sending(ILogger logger, string email, Guid userId);
}
