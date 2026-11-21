/// <summary>Stands for the application's own email service, which the page's handler uses.</summary>
public interface IEmailSender
{
    Task SendWelcomeAsync(Guid userId, CancellationToken ct);
}
