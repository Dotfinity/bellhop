using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Concepts;

/// <summary>Prices the shipping of an order's parcels, as the results snippet's job: its result is the price.</summary>
/// <param name="Parcels">How many parcels the order ships in.</param>
[JobName("quote-shipping")]
public sealed record QuoteShipping(int Parcels) : IJob<decimal>;
