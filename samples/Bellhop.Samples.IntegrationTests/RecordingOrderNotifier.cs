using System.Collections.Concurrent;
using Bellhop.Samples.Jobs;

namespace Bellhop.Samples.IntegrationTests;

/// <summary>
/// The tests' notifier: it records the orders whose confirmation was sent. Thread-safe, as the worker runs handlers on its
/// own threads.
/// </summary>
public sealed class RecordingOrderNotifier : IOrderNotifier
{
    private readonly ConcurrentQueue<Guid> _confirmations = new();

    /// <summary>The orders whose confirmation was sent, in order.</summary>
    public IReadOnlyCollection<Guid> Confirmations => _confirmations;

    public Task SendConfirmationAsync(Guid orderId, CancellationToken ct)
    {
        _confirmations.Enqueue(orderId);
        return Task.CompletedTask;
    }

    public Task SendDailySalesSummaryAsync(DateOnly day, CancellationToken ct) => Task.CompletedTask;
}
