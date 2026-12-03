using Microsoft.Extensions.Logging;

namespace Bellhop.Samples.Jobs;

/// <summary>Stands for the application's notifier: it logs each message instead of sending it.</summary>
public sealed partial class LoggingOrderNotifier(ILogger<LoggingOrderNotifier> logger) : IOrderNotifier
{
    /// <inheritdoc />
    public Task SendConfirmationAsync(Guid orderId, CancellationToken ct)
    {
        SendingConfirmation(logger, orderId);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task SendDailySalesSummaryAsync(DateOnly day, CancellationToken ct)
    {
        SendingSalesSummary(logger, day);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sending the confirmation of order {OrderId}.")]
    private static partial void SendingConfirmation(ILogger logger, Guid orderId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sending the sales summary of {Day}.")]
    private static partial void SendingSalesSummary(ILogger logger, DateOnly day);
}
