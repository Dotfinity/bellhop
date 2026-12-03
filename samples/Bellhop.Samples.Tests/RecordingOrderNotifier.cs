using Bellhop.Samples.Jobs;

namespace Bellhop.Samples.Tests;

/// <summary>The tests' notifier: it records what the handlers sent, and can fail the next confirmations.</summary>
public sealed class RecordingOrderNotifier : IOrderNotifier
{
    private readonly List<Guid> _confirmations = [];
    private readonly List<DateOnly> _salesSummaries = [];
    private int _confirmationsToFail;

    /// <summary>The orders whose confirmation was sent, in order.</summary>
    public IReadOnlyList<Guid> Confirmations => _confirmations;

    /// <summary>The days whose sales summary was sent, in order.</summary>
    public IReadOnlyList<DateOnly> SalesSummaries => _salesSummaries;

    /// <summary>Makes the next <paramref name="count"/> confirmations throw, as a mail server that is down would.</summary>
    public void FailNextConfirmations(int count) => _confirmationsToFail = count;

    public Task SendConfirmationAsync(Guid orderId, CancellationToken ct)
    {
        if (_confirmationsToFail > 0)
        {
            _confirmationsToFail--;
            throw new HttpRequestException("The mail server did not answer.");
        }

        _confirmations.Add(orderId);
        return Task.CompletedTask;
    }

    public Task SendDailySalesSummaryAsync(DateOnly day, CancellationToken ct)
    {
        _salesSummaries.Add(day);
        return Task.CompletedTask;
    }
}
