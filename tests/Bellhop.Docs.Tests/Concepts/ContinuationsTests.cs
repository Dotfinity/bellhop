using Bellhop.Docs.Snippets.Concepts;
using Bellhop.Jobs;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Tests.Concepts;

/// <summary>
/// The concepts page's continuation snippet: the receipt awaits the charge, runs once the charge has succeeded, and is
/// cancelled with it.
/// </summary>
public sealed class ContinuationsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<BellhopTestHarness> StartAsync(RecordingPayments payments) =>
        BellhopTestHarness.StartAsync(
            bellhop => bellhop.AddJob<ChargeOrder, ChargeOrderHandler>().AddJob<SendReceipt, SendReceiptHandler>(),
            services => services.AddSingleton<IPayments>(payments),
            ct: Ct);

    [Fact]
    [Trait("Req", "NFR-25")]
    [Trait("Req", "REQ-171")]
    public async Task TheReceipt_AwaitsTheCharge_AndRunsOnceTheChargeHasSucceeded()
    {
        var payments = new RecordingPayments();
        await using var harness = await StartAsync(payments);
        var order = Guid.NewGuid();

        var (charge, receipt) = await Continuations.ChargeThenSendReceiptAsync(harness.Client, order, Ct);

        var waiting = harness.Jobs<SendReceipt>().Should().ContainSingle().Subject;
        (waiting.Id, waiting.State, waiting.ParentId).Should().Be((receipt.JobId, JobState.Awaiting, (JobId?)charge.JobId));

        await harness.RunPendingAsync(Ct);

        payments.Charges.Should().ContainSingle().Which.OrderId.Should().Be(order);
        harness.Jobs<SendReceipt>().Should().ContainSingle().Which.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "NFR-25")]
    [Trait("Req", "REQ-173")]
    public async Task CancellingTheCharge_CancelsItsReceipt()
    {
        var payments = new RecordingPayments();
        await using var harness = await StartAsync(payments);
        var (charge, receipt) = await Continuations.ChargeThenSendReceiptAsync(harness.Client, Guid.NewGuid(), Ct);

        (await harness.Client.CancelAsync(charge.JobId, Ct)).Should().Be(JobState.Cancelled);
        await harness.RunPendingAsync(Ct);

        (await harness.Client.GetAsync(receipt.JobId, Ct))!.State.Should().Be(JobState.Cancelled);
        payments.Charges.Should().BeEmpty();
    }
}
