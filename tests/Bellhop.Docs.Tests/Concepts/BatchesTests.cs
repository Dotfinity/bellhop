using Bellhop.Docs.Snippets.Concepts;
using Bellhop.Jobs;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Tests.Concepts;

/// <summary>The concepts page's batch snippet: the charge awaits every quote, and runs once all of them have succeeded.</summary>
public sealed class BatchesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-25")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-181")]
    public async Task TheCharge_AwaitsEveryQuote_AndRunsOnceAllOfThemHaveSucceeded()
    {
        var payments = new RecordingPayments();
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop => bellhop.AddJob<QuoteShipping, QuoteShippingHandler>().AddJob<ChargeOrder, ChargeOrderHandler>(),
            services => services.AddSingleton<IPayments>(payments),
            ct: Ct);
        var order = Guid.NewGuid();

        var batch = await Batches.QuoteThenChargeAsync(harness.Client, order, [1, 3], Ct);

        (await harness.Client.GetBatchAsync(batch.BatchId, Ct))!.State.Should().Be(BatchState.Open);
        var charge = await harness.Client.GetAsync(batch.Continuations.Should().ContainSingle().Subject.JobId, Ct);
        (charge!.State, charge.BatchId).Should().Be((JobState.Awaiting, batch.BatchId));

        await harness.RunPendingAsync(Ct);

        (await harness.Client.GetBatchAsync(batch.BatchId, Ct))!.State.Should().Be(BatchState.Succeeded);
        payments.Charges.Should().ContainSingle().Which.OrderId.Should().Be(order);
    }
}
