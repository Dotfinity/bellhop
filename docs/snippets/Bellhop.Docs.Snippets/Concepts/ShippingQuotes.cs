using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>The bulk enqueue and results snippets, wrapped in methods that give them their variables.</summary>
public static class ShippingQuotes
{
    /// <summary>Enqueues one quote for each order, all in one call.</summary>
    /// <param name="jobs">The job client.</param>
    /// <param name="parcelsPerOrder">How many parcels each order ships in.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>One result per order, in the same order.</returns>
    public static async Task<IReadOnlyList<EnqueueResult>> EnqueueAsync(IJobClient jobs, IReadOnlyList<int> parcelsPerOrder, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        #region bulk-enqueue
        // One round-trip: every quote is stored, or none is.
        var quotes = await jobs.EnqueueManyAsync(parcelsPerOrder.Select(parcels => new QuoteShipping(parcels)), ct: ct);
        #endregion

        return quotes;
    }

    /// <summary>Waits for each quote and reads its price; null for a quote that did not succeed within a minute.</summary>
    /// <param name="jobs">The job client.</param>
    /// <param name="quotes">The quotes, as <see cref="EnqueueAsync"/> returned them.</param>
    /// <param name="ct">Cancels the calls.</param>
    /// <returns>Each quote's price, in the quotes' order.</returns>
    public static async Task<IReadOnlyList<decimal?>> PricesAsync(IJobClient jobs, IReadOnlyList<EnqueueResult> quotes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(quotes);

        var prices = new List<decimal?>();
        foreach (var quote in quotes)
        {
            #region wait-and-read
            // Returns as soon as the quote has finished, on this node or another, or once a minute has passed.
            var job = await jobs.WaitForCompletionAsync(quote.JobId, TimeSpan.FromMinutes(1), ct);
            decimal? price = job?.State == JobState.Succeeded ? await jobs.GetResultAsync<decimal>(quote.JobId, ct) : null;
            #endregion

            prices.Add(price);
        }

        return prices;
    }
}
