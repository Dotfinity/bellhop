using System.Collections.Concurrent;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Hosting;

/// <summary>
/// A package's wrapper around the configured store (BellhopBuilder.DecorateStore): it wraps whichever store is
/// configured, in either order of the calls; the store and the index resolve to it; it owns a store Bellhop created and
/// never one the application gave; a wrapper that cannot be created leaves no store Bellhop created undisposed; a second
/// wrapping is refused; and a wrapped in-memory default still warns outside Development.
/// </summary>
public sealed class StoreDecorationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-516")]
    [Trait("Req", "REQ-15")]
    [InlineData("store first")]
    [InlineData("wrapper first")]
    public async Task AStoreFromAFactory_IsWrapped_InEitherOrder_AndOwnedByTheWrapper(string order)
    {
        DisposableJobStore? created = null;
        var wrappers = new ConcurrentQueue<Wrapper>();
        var host = HostingTesting.Build(bellhop =>
        {
            if (order == "store first")
            {
                bellhop.UseStore(_ => created = new DisposableJobStore());
            }

            bellhop.DecorateStore((_, store, owns) => Enqueued(wrappers, new Wrapper(store, owns)), "the test's wrapper").AddWorker();
            if (order != "store first")
            {
                bellhop.UseStore(_ => created = new DisposableJobStore());
            }
        });
        await host.StartAsync(Ct);

        var wrapper = wrappers.Should().ContainSingle("the store is wrapped once").Subject;
        wrapper.Wrapped.Should().BeSameAs(created);
        wrapper.OwnsStore.Should().BeTrue("Bellhop created the store");
        host.Services.GetRequiredService<IJobStore>().Should().BeSameAs(wrapper);
        host.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(wrapper);
        host.Node().Store.Should().BeSameAs(wrapper);
        await host.StopAsync(Ct);
        host.Dispose();

        wrapper.Disposals.Should().BePositive("the container disposes the wrapper, which disposes what it owns");
        created!.Disposals.Should().Be(1, "the wrapper disposed the store it owns, and the container did not dispose it a second time");
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [Trait("Req", "REQ-15")]
    [InlineData("store first")]
    [InlineData("wrapper first")]
    public async Task AStoreInstance_IsWrapped_InEitherOrder_AndStaysTheApplications(string order)
    {
        var given = new DisposableJobStore();
        var wrappers = new ConcurrentQueue<Wrapper>();
        var host = HostingTesting.Build(bellhop =>
        {
            if (order == "store first")
            {
                bellhop.UseStore(given);
            }

            bellhop.DecorateStore((_, store, owns) => Enqueued(wrappers, new Wrapper(store, owns)), "the test's wrapper").AddWorker();
            if (order != "store first")
            {
                bellhop.UseStore(given);
            }
        });
        var before = host.Services.GetRequiredService<IJobStore>();
        await host.StartAsync(Ct);

        var wrapper = wrappers.Should().ContainSingle().Subject;
        before.Should().BeSameAs(wrapper, "the store resolved before the start is the one after it");
        wrapper.Wrapped.Should().BeSameAs(given);
        wrapper.OwnsStore.Should().BeFalse("the application gave the store to UseStore");
        host.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(wrapper);
        await host.StopAsync(Ct);
        host.Dispose();

        wrapper.Disposals.Should().BePositive("the container disposes the wrapper");
        given.Disposals.Should().Be(0, "the application owns a store it gave to UseStore");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    [Trait("Req", "REQ-15")]
    public async Task TheInMemoryDefault_IsWrapped_BoundToTheNodesNamespace_AndOwnedByTheWrapper()
    {
        var wrappers = new ConcurrentQueue<Wrapper>();
        using var host = HostingTesting.Build(
            bellhop => bellhop.DecorateStore((_, store, owns) => Enqueued(wrappers, new Wrapper(store, owns)), "the test's wrapper").AddWorker(),
            new Dictionary<string, string?> { ["Bellhop:Namespace"] = "orders" });

        await host.StartAsync(Ct);

        var wrapper = wrappers.Should().ContainSingle().Subject;
        var store = wrapper.Wrapped.Should().BeOfType<InMemoryJobStore>().Subject;
        store.ForNamespace("orders").Should().BeSameAs(store, "the default is bound to the node's namespace");
        wrapper.OwnsStore.Should().BeTrue();
        await host.StopAsync(Ct);
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [Trait("Req", "REQ-16")]
    [InlineData("none", "Production", true)]
    [InlineData("none", "Development", false)]
    [InlineData("UseInMemoryStore", "Production", false)]
    [InlineData("UseStore", "Production", false)]
    public async Task AWrappedStore_WarnsAboutTheInMemoryDefault_AsTheDefaultItselfWould(string configured, string environment, bool warns)
    {
        using var node = TestNode.Create(
            bellhop =>
            {
                _ = configured switch
                {
                    "UseInMemoryStore" => bellhop.UseInMemoryStore(),
                    "UseStore" => bellhop.UseStore(new InMemoryJobStore(new FakeTimeProvider())),
                    _ => bellhop,
                };
                bellhop.DecorateStore((_, store, owns) => new Wrapper(store, owns), "the test's wrapper").AddWorker();
            },
            environment: environment);

        await node.StartAsync();

        node.Logged("InMemoryStoreInUse").Should().HaveCount(warns ? 1 : 0);
        node.Node.Store.Should().BeOfType<Wrapper>();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public void ASecondWrapping_IsRefused_NamingBoth()
    {
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(bellhop => bellhop
                .DecorateStore((_, store, owns) => new Wrapper(store, owns), "the first wrapper")
                .DecorateStore((_, store, owns) => new Wrapper(store, owns), "the second wrapper")))
            .Should().Throw<InvalidOperationException>().WithMessage(
                "Bellhop already wraps its store with the first wrapper; it cannot also wrap it with the second wrapper. Configure one.");
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [Trait("Req", "REQ-15")]
    [InlineData("throws")]
    [InlineData("returns null")]
    public async Task AWrapperThatCannotBeCreated_FailsTheStart_AndDisposesTheStoreItWouldHaveOwned(string failure)
    {
        DisposableJobStore? created = null;
        using var host = HostingTesting.Build(bellhop => bellhop
            .UseStore(_ => created = new DisposableJobStore())
            .DecorateStore((_, _, _) => failure == "throws" ? throw new InvalidOperationException("The wrapper failed.") : null!, "the test's wrapper")
            .AddWorker());

        var thrown = await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Message.Should().Be(failure == "throws"
            ? "The wrapper failed."
            : "Bellhop could not wrap its store with the test's wrapper: the wrapper's factory returned null.");
        created!.Disposals.Should().Be(1, "nothing else would dispose the store Bellhop created");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    [Trait("Req", "REQ-15")]
    public async Task AWrapperThatCannotBeCreated_LeavesAStoreInstanceUndisposed()
    {
        var given = new DisposableJobStore();
        using var host = HostingTesting.Build(bellhop => bellhop
            .UseStore(given)
            .DecorateStore((_, _, _) => throw new InvalidOperationException("The wrapper failed."), "the test's wrapper")
            .AddWorker());

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

        given.Disposals.Should().Be(0, "the application owns a store it gave to UseStore");
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [Trait("Req", "REQ-15")]
    [InlineData("before AddBellhop")]
    [InlineData("after AddBellhop")]
    public async Task AStoreTheApplicationRegisteredItself_FailsTheStart_RatherThanGoUnwrapped(string order)
    {
        var registered = new DisposableJobStore();
        var builder = HostingTesting.Builder();
        if (order == "before AddBellhop")
        {
            builder.Services.AddSingleton<IJobStore>(registered);
        }

        builder.Services.AddBellhop(bellhop => bellhop
            .DecorateStore((_, store, owns) => new Wrapper(store, owns), "the test's wrapper")
            .AddWorker());
        if (order != "before AddBellhop")
        {
            builder.Services.AddSingleton<IJobStore>(registered);
        }

        using var host = builder.Build();

        var thrown = await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Message.Should().Be(
            "Bellhop is configured to wrap its store with the test's wrapper, but the IJobStore service is " +
            $"{typeof(DisposableJobStore).FullName}, which the application registered in its services itself, so Bellhop " +
            "never created the store and could not wrap it. Give the store to UseStore instead of registering IJobStore.");
    }

    private static Wrapper Enqueued(ConcurrentQueue<Wrapper> wrappers, Wrapper wrapper)
    {
        wrappers.Enqueue(wrapper);
        return wrapper;
    }

    /// <summary>A wrapper as a package makes one: it passes every call on, and disposes the store when it owns it.</summary>
    private sealed class Wrapper(IJobStore store, bool ownsStore) : ForwardingJobStore(store), IDisposable
    {
        public IJobStore Wrapped => Inner;

        public bool OwnsStore => ownsStore;

        public int Disposals { get; private set; }

        public void Dispose()
        {
            Disposals++;
            if (ownsStore && Inner is IDisposable disposable && Disposals == 1)
            {
                disposable.Dispose();
            }
        }
    }
}
