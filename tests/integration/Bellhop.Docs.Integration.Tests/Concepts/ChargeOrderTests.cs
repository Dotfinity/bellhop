using Bellhop.Docs.Snippets.Concepts;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Tests.Concepts;

/// <summary>
/// The concepts page's idempotent handler gives its side effect a key derived from the job, the same on every run, so
/// the system it calls can refuse a second charge.
/// </summary>
public sealed class ChargeOrderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-25")]
    public async Task TheHandler_ChargesTheOrderWithAKeyDerivedFromTheJob_TheSameOnEveryRun()
    {
        var payments = new RecordingPayments();
        await using var harness = await BellhopTestHarness.StartAsync(
            bellhop => bellhop.AddJob<ChargeOrder, ChargeOrderHandler>(),
            services => services.AddSingleton<IPayments>(payments),
            ct: Ct);
        var order = Guid.NewGuid();

        await harness.Client.EnqueueAsync(new ChargeOrder(order), ct: Ct);
        await harness.Client.EnqueueAsync(new ChargeOrder(order), ct: Ct);
        await harness.RunPendingAsync(Ct);

        payments.Charges.Should().Equal((order, $"charge-order:{order}"), (order, $"charge-order:{order}"));
    }
}

/// <summary>Records each charge with its idempotency key.</summary>
public sealed class RecordingPayments : IPayments
{
    private readonly List<(Guid OrderId, string IdempotencyKey)> _charges = [];

    public IReadOnlyList<(Guid OrderId, string IdempotencyKey)> Charges => _charges;

    public Task ChargeOnceAsync(Guid orderId, string idempotencyKey, CancellationToken ct)
    {
        _charges.Add((orderId, idempotencyKey));
        return Task.CompletedTask;
    }
}
