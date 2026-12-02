using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using static Bellhop.Storage.Conformance.Checks.NamespaceStoreChecks;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps jobs and what belongs to them per namespace, and shares the rest by name: it runs the
/// conformance suite's <see cref="NamespaceConformance"/>. The cases after it are about ForNamespace itself.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class NamespaceStoreTests : NamespaceConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());

    [Fact]
    [Trait("Req", "TECH-31")]
    public void ForNamespace_GivesOneViewPerName_TheConstructedStoreForTheDefault_AndTheSameFamilyFromAnyView()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));

        var orders = root.ForNamespace("orders");
        var billing = root.ForNamespace("billing");

        orders.Should().NotBeSameAs(root);
        billing.Should().NotBeSameAs(orders);
        root.ForNamespace("orders").Should().BeSameAs(orders, "a namespace has one view");
        root.ForNamespace(StoreNamespace.Default).Should().BeSameAs(root, "the constructed store is the default namespace's");
        orders.ForNamespace("orders").Should().BeSameAs(orders, "a view is its own namespace's store");
        orders.ForNamespace(StoreNamespace.Default).Should().BeSameAs(root, "every view is over the same contents");
        orders.ForNamespace("billing").Should().BeSameAs(billing);
        var late = billing.ForNamespace("audit");
        root.ForNamespace("audit").Should().BeSameAs(late, "a namespace first used from any view is the family's");
        new InMemoryJobStore(new ManualClock(JobNode.Start)).ForNamespace("orders").Should().NotBeSameAs(orders, "another store is other contents");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "INV-125")]
    public async Task Views_ShareTheClockTheIdCounterAndTheCapabilities_ButEachReadsOnlyItsOwnJobs()
    {
        var clock = new ManualClock(JobNode.Start);
        var root = new InMemoryJobStore(clock);
        var orders = root.ForNamespace("orders");

        var inDefault = (await root.CreateJobAsync(new NewJob("PlainJob", Payload("default", 1), "q"), "client", Ct)).JobId;
        var inOrders = (await orders.CreateJobAsync(new NewJob("Other", Payload("orders", 1), "r"), "client", Ct)).JobId;

        (inDefault, inOrders).Should().Be((Payloads.NthId(1), Payloads.NthId(2)), "the views count ids together, so an id never repeats");
        (await root.GetJobAsync(inOrders, Ct)).Should().BeNull();
        (await orders.GetJobAsync(inDefault, Ct)).Should().BeNull();
        root.ListJobs().Should().ContainSingle().Which.Name.Should().Be("PlainJob");
        orders.ListJobs().Should().ContainSingle().Which.Name.Should().Be("Other");
        (await orders.GetUtcNowAsync(Ct)).Should().Be(clock.Now, "a view keeps the store's clock");
        clock.Now += TimeSpan.FromHours(1);
        (await orders.GetUtcNowAsync(Ct)).Should().Be(clock.Now);
        (await orders.GetCapabilitiesAsync(Ct)).Should().HaveFlag(StoreCapabilities.Namespaces);
        (await root.GetCapabilitiesAsync(Ct)).Should().HaveFlag(StoreCapabilities.Namespaces);
    }

    [Theory]
    [Trait("Req", "TECH-31")]
    [InlineData("")]
    [InlineData("Orders")]
    [InlineData("1orders")]
    [InlineData("_orders")]
    [InlineData("orders-eu")]
    [InlineData("orders eu")]
    [InlineData("orders\n")]
    [InlineData("ordérs")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")]
    public void ForNamespace_OfAnInvalidName_ThrowsArgumentException_AndBindsNothing(string name)
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));

        var thrown = FluentActions.Invoking(() => root.ForNamespace(name)).Should().Throw<ArgumentException>();

        thrown.Which.ParamName.Should().Be("namespaceName");
        thrown.Which.Message.Should().Contain("1 to 32 lowercase letters a-z, digits 0-9 or underscores, starting with a letter");
        StoreNamespace.IsValid(name).Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "TECH-31")]
    [InlineData("a")]
    [InlineData("orders_2")]
    [InlineData("abcdefghijklmnopqrstuvwxyz012345")]
    public void ForNamespace_OfAValidName_UpToTheLongest_BindsIt(string name)
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));

        root.ForNamespace(name).Should().NotBeSameAs(root);
        name.Length.Should().BeLessThanOrEqualTo(StoreNamespace.MaxLength);
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public void ForNamespace_OfNull_ThrowsArgumentNullException()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));

        FluentActions.Invoking(() => root.ForNamespace(null!)).Should().Throw<ArgumentNullException>().Which.ParamName.Should().Be("namespaceName");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public async Task NamespacesBoundFromSeveralThreadsAtOnce_AreOneViewPerName()
    {
        var root = new InMemoryJobStore(new ManualClock(JobNode.Start));
        string[] names = ["n0", "n1", "n2", "n3"];
        using var start = new Barrier(16);

        var bound = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(
            () =>
            {
                start.SignalAndWait(Ct);
                var source = i % 2 == 0 ? root : root.ForNamespace("n0");
                return (Name: names[i % names.Length], Store: source.ForNamespace(names[i % names.Length]));
            },
            Ct)));

        foreach (var group in bound.GroupBy(o => o.Name))
        {
            group.Select(o => o.Store).Distinct().Should().ContainSingle("namespace {0} has one view", group.Key);
        }

        bound.Select(o => o.Store).Distinct().Should().HaveCount(names.Length);
    }
}
