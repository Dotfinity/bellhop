using Bellhop.Docs.Snippets.Concepts;
using Bellhop.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Tests.Concepts;

/// <summary>
/// The concepts page's unique-key snippet: while the first charge of an order is active, a second call with the same
/// key creates nothing and returns the first job's id; once the first has succeeded the key is free again.
/// </summary>
public sealed class UniqueKeysTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<BellhopTestHarness> StartAsync() =>
        BellhopTestHarness.StartAsync(
            bellhop => bellhop.AddJob<ChargeOrder, ChargeOrderHandler>(),
            services => services.AddSingleton<IPayments>(new RecordingPayments()),
            ct: Ct);

    [Fact]
    [Trait("Req", "NFR-25")]
    public async Task ASecondChargeOfTheSameOrder_WhileTheFirstIsActive_IsADuplicate_WithTheFirstsId()
    {
        await using var harness = await StartAsync();
        var order = Guid.NewGuid();

        var first = await UniqueKeys.EnqueueChargeAsync(harness.Client, order, Ct);
        var second = await UniqueKeys.EnqueueChargeAsync(harness.Client, order, Ct);

        first.WasDuplicate.Should().BeFalse();
        second.WasDuplicate.Should().BeTrue();
        second.JobId.Should().Be(first.JobId);
        harness.Jobs<ChargeOrder>().Should().ContainSingle().Which.UniqueKey.Should().Be($"charge-order:{order}");
    }

    [Fact]
    [Trait("Req", "NFR-25")]
    public async Task AChargeOfAnotherOrder_OrOfTheSameOrderOnceTheFirstHasSucceeded_IsCreated()
    {
        await using var harness = await StartAsync();
        var order = Guid.NewGuid();
        var first = await UniqueKeys.EnqueueChargeAsync(harness.Client, order, Ct);

        var other = await UniqueKeys.EnqueueChargeAsync(harness.Client, Guid.NewGuid(), Ct);
        await harness.RunPendingAsync(Ct);
        var again = await UniqueKeys.EnqueueChargeAsync(harness.Client, order, Ct);

        other.WasDuplicate.Should().BeFalse();
        again.WasDuplicate.Should().BeFalse("the key is free once its job has succeeded");
        new[] { first.JobId, other.JobId, again.JobId }.Should().OnlyHaveUniqueItems();
    }
}
