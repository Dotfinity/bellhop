namespace Bellhop.Samples.Jobs;

/// <summary>The application's own service that the handlers call: email, SMS, a message bus.</summary>
public interface IOrderNotifier
{
    /// <summary>Tells the customer that their order was placed.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task that completes when the confirmation is sent.</returns>
    Task SendConfirmationAsync(Guid orderId, CancellationToken ct);

    /// <summary>Sends the sales team the summary of one day's sales.</summary>
    /// <param name="day">The day, in UTC.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>A task that completes when the summary is sent.</returns>
    Task SendDailySalesSummaryAsync(DateOnly day, CancellationToken ct);
}
