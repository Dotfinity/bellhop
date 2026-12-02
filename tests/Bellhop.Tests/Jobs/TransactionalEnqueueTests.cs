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
    public async Task InMemoryStore_ReportsResultStorageAndNamespaces_AndNoOtherOptionalCapability()
    {
        IJobStore store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));

        var capabilities = await store.GetCapabilitiesAsync(Ct);

        capabilities.HasFlag(StoreCapabilities.TransactionalEnqueue).Should().BeFalse();
        capabilities.Should().Be(
            StoreCapabilities.ResultStorage | StoreCapabilities.Namespaces, "it keeps results and namespaces, and nothing else optional");

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.GetCapabilitiesAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    [Trait("Req", "TECH-33")]
    public void CapabilitySet_CoversTransactionalEnqueuePushNotificationsResultStorageAndNamespaces() =>
        Enum.GetNames<StoreCapabilities>().Should().BeEquivalentTo("None", "TransactionalEnqueue", "PushNotifications", "ResultStorage", "Namespaces");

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
        using var transaction = new ForeignTransaction();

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
        using var transaction = new ForeignTransaction();
        var options = new EnqueueOptions { Transaction = transaction };

        // The same in-memory store underneath: only the reported capabilities differ.
        var missing = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)))
        {
            Capabilities = StoreCapabilities.PushNotifications,
            CreatesInTransactionThroughInner = true,
        };
        await using (var node = await JobNode.StartAsync(missing))
        {
            await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), options, Ct))
                .Should().ThrowAsync<NotSupportedException>()
                .WithMessage("The store Bellhop.Tests.TestSupport.ObservedStore does not support transactional enqueue*");
            missing.CapabilityReads.Should().Be(1);
            missing.TransactionalCreates.Should().BeEmpty("the store is not asked to create the job");
            (await missing.Inner.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
        }

        var reported = new ObservedStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)))
        {
            Capabilities = StoreCapabilities.TransactionalEnqueue,
            CreatesInTransactionThroughInner = true,
        };
        await using (var node = await JobNode.StartAsync(reported))
        {
            var id = (await node.Client.EnqueueAsync(new PlainJob("a", 1), options, Ct)).JobId;

            reported.CapabilityReads.Should().Be(1);
            reported.TransactionalCreates.Should().ContainSingle().Which.Transaction.Should().BeSameAs(transaction);
            reported.Creates.Should().BeEmpty();
            (await reported.Inner.GetJobAsync(id, Ct)).Should().NotBeNull();
        }
    }

    [Fact]
    [Trait("Req", "REQ-153")]
    [Trait("Req", "TECH-20")]
    [Trait("Req", "TECH-33")]
    public async Task ContinuationAndChainWithATransaction_OnTheInMemoryStore_AreRejected_NamingTheCapabilityAndTheStore()
    {
        using var transaction = new ForeignTransaction();
        var inTransaction = new EnqueueOptions { Transaction = transaction };
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(logs);
        builder.Services.AddBellhop(bellhop => bellhop.UseInMemoryStore().AddClient().AddJob<PlainJob, PlainJobHandler>());
        using var host = builder.Build();
        await host.StartAsync(Ct);
        var client = host.Services.GetRequiredService<IJobClient>();
        var parent = (await client.EnqueueAsync(new PlainJob("parent", 0), ct: Ct)).JobId;

        Func<Task>[] calls =
        [
            () => client.ContinueWithAsync(parent, new PlainJob("c", 1), ContinuationCondition.OnSuccess, inTransaction, Ct),
            () => client.ChainAsync([new ChainStep(new PlainJob("a", 1), inTransaction), new ChainStep(new PlainJob("b", 2))], Ct),
        ];
        foreach (var call in calls)
        {
            await FluentActions.Awaiting(call).Should().ThrowAsync<NotSupportedException>()
                .WithMessage("The store Bellhop.Storage.InMemoryJobStore does not support transactional enqueue (StoreCapabilities.TransactionalEnqueue)*nothing was stored*");
        }

        (await host.Services.GetRequiredService<IJobStore>().GetJobAsync(Payloads.NthId(2), Ct)).Should().BeNull("nothing but the parent is stored");
        logs.Entries.Should().NotContain(e => e.EventId.Name == "JobCreationFailed");
        await host.StopAsync(Ct);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("null job")]
    [InlineData("null transaction")]
    [InlineData("invalid node")]
    [InlineData("cancelled")]
    [Trait("Req", "REQ-153")]
    [Trait("Req", "TECH-33")]
    public async Task InMemoryStore_CreateJobInTransaction_ChecksItsArguments_ThenRefusesNamingTheCapability_AndStoresNothing(string fault)
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        using var transaction = new ForeignTransaction();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var job = fault == "null job" ? null! : new NewJob("PlainJob", "{}", "default");
        var passed = fault == "null transaction" ? null! : transaction;
        var node = fault == "invalid node" ? " " : "node-1";
        var ct = fault == "cancelled" ? cancelled.Token : Ct;

        var call = () => store.CreateJobInTransactionAsync(job, passed, node, ct);

        switch (fault)
        {
            case "null job":
                (await call.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be("job");
                break;
            case "null transaction":
                (await call.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be("transaction");
                break;
            case "invalid node":
                (await call.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("node");
                break;
            case "cancelled":
                await call.Should().ThrowAsync<OperationCanceledException>();
                break;
            default:
                await call.Should().ThrowAsync<NotSupportedException>()
                    .WithMessage("The store Bellhop.Storage.InMemoryJobStore does not support transactional enqueue (StoreCapabilities.TransactionalEnqueue)*nothing was stored*");
                break;
        }

        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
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
