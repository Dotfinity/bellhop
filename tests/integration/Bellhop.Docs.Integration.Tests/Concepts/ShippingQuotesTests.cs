using Bellhop.Docs.Snippets.Concepts;
using Bellhop.Jobs;
using Bellhop.Testing;

namespace Bellhop.Docs.Tests.Concepts;

/// <summary>
/// The concepts page's bulk enqueue and results snippets: the quotes are enqueued in one call, in the orders' order, and
/// once they have run each one's price is read back after a wait that returns at once.
/// </summary>
public sealed class ShippingQuotesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-25")]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-155")]
    public async Task TheQuotes_AreEnqueuedInOneCall_AndEachPriceIsReadOnceItsQuoteHasSucceeded()
    {
        await using var harness = await BellhopTestHarness.StartAsync(bellhop => bellhop.AddJob<QuoteShipping, QuoteShippingHandler>(), ct: Ct);

        var quotes = await ShippingQuotes.EnqueueAsync(harness.Client, [1, 3, 2], Ct);

        quotes.Should().HaveCount(3).And.OnlyContain(q => !q.WasDuplicate);
        harness.Jobs<QuoteShipping>().Select(j => j.Id).Should().Equal(quotes.Select(q => q.JobId), "every quote is stored, in the orders' order");

        await harness.RunPendingAsync(Ct);

        (await ShippingQuotes.PricesAsync(harness.Client, quotes, Ct)).Should().Equal(4.5m, 13.5m, 9m);
    }
}
