using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>Prices shipping at a flat rate per parcel; the snippet's application would ask its carrier here.</summary>
public sealed class QuoteShippingHandler : IJobHandler<QuoteShipping, decimal>
{
    /// <summary>The price of one parcel.</summary>
    public const decimal PerParcel = 4.5m;

    /// <inheritdoc/>
    public Task<decimal> HandleAsync(QuoteShipping job, JobContext ctx, CancellationToken ct) => Task.FromResult(job.Parcels * PerParcel);
}
