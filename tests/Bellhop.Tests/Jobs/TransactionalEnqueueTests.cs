using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Jobs;

public sealed class TransactionalEnqueueTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-33")]
    public async Task InMemoryStore_ReportsNoOptionalCapability()
    {
        IJobStore store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));

        var capabilities = await store.GetCapabilitiesAsync(Ct);

        capabilities.HasFlag(StoreCapabilities.TransactionalEnqueue).Should().BeFalse();
        capabilities.Should().Be(StoreCapabilities.None);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.GetCapabilitiesAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    [Trait("Req", "TECH-33")]
    public void CapabilitySet_CoversTransactionalEnqueuePushNotificationsAndResultStorage() =>
        Enum.GetNames<StoreCapabilities>().Should().BeEquivalentTo("None", "TransactionalEnqueue", "PushNotifications", "ResultStorage");

    [Fact]
    [Trait("Req", "REQ-153")]
    [Trait("Req", "TECH-20")]
    [Trait("Req", "TECH-33")]
    public async Task TransactionOnTheInMemoryStore_IsRejected_NamingTheCapabilityAndTheStore_AndNothingIsStored()
    {
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UseInMemoryStore().AddClient().AddJob<PlainJob, PlainJobHandler>());
        using var host = builder.Build();
        await host.StartAsync(Ct);
        var client = host.Services.GetRequiredService<IJobClient>();
        using var transaction = new UnusedTransaction();

        foreach (var call in EnqueueTests.CreatingCalls(client, new EnqueueOptions { Transaction = transaction }))
        {
            await FluentActions.Awaiting(call).Should().ThrowAsync<NotSupportedException>()
                .WithMessage("The store Bellhop.Storage.InMemoryJobStore does not support transactional enqueue (StoreCapabilities.TransactionalEnqueue)*nothing was stored*");
        }

        (await host.Services.GetRequiredService<IJobStore>().GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
        logs.Entries.Should().NotContain(e => e.EventId.Name == "JobCreationFailed", "the caller's mistake is thrown, not logged as a failure");
        await host.StopAsync(Ct);
    }

    [Fact]
    [Trait("Req", "REQ-153")]
    public async Task SameCallWithoutATransaction_Succeeds()
    {
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));

        foreach (var call in EnqueueTests.CreatingCalls(node.Client, new EnqueueOptions { Transaction = null }))
        {
            (await node.Client.GetAsync((await call()).JobId, Ct)).Should().NotBeNull();
        }
    }

    [Fact]
    [Trait("Req", "REQ-153")]
    [Trait("Req", "TECH-33")]
    public async Task TheCheck_ReadsTheCapabilitySet_NotTheStoresType()
    {
        using var transaction = new UnusedTransaction();
        var options = new EnqueueOptions { Transaction = transaction };

        // The same in-memory store underneath: only the reported capabilities differ.
        var missing = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start))) { Capabilities = StoreCapabilities.PushNotifications };
        await using (var node = await JobNode.StartAsync(missing))
        {
            await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), options, Ct))
                .Should().ThrowAsync<NotSupportedException>()
                .WithMessage("The store Bellhop.Tests.TestSupport.ObservedStore does not support transactional enqueue*");
            missing.CapabilityReads.Should().Be(1);
        }

        var reported = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start))) { Capabilities = StoreCapabilities.TransactionalEnqueue };
        await using (var node = await JobNode.StartAsync(reported))
        {
            var rejection = await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), options, Ct))
                .Should().ThrowAsync<NotSupportedException>();
            rejection.Which.Message.Should().StartWith("The store Bellhop.Tests.TestSupport.ObservedStore supports transactional enqueue, but this version of Bellhop cannot pass a transaction")
                .And.NotContain("does not support transactional enqueue");
            reported.CapabilityReads.Should().Be(1);
            (await reported.Inner.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
        }
    }

    [Fact]
    [Trait("Req", "TECH-33")]
    public async Task WithoutATransaction_TheCapabilitiesAreNotRead()
    {
        var store = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)));
        await using var node = await JobNode.StartAsync(store);

        await node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct);

        store.CapabilityReads.Should().Be(0);
    }
}
