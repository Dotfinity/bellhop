using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Notifications;

/// <summary>
/// How UseRedisNotifications is registered: it wraps whichever store is configured, in either order of the calls, with
/// a multiplexer of its own from a connection string, the application's, or the one in DI; it disposes a store Bellhop
/// created and never one the application gave; and a bad prefix, a missing multiplexer, a second call or UseRedis fail
/// at registration or at the host's start, naming what to change. Registering and starting need no Redis.
/// </summary>
public sealed class NotificationRegistrationTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task WithAConnectionString_WrapsTheInMemoryDefault_WithAMultiplexerOfItsOwn_UnderTheConfiguredPrefix()
    {
        await using var host = RedisHost.Create(b => b.UseRedisNotifications(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());

        var store = host.Store.Should().BeOfType<RedisNotifyingJobStore>().Subject;

        store.Connection.OwnsMultiplexer.Should().BeTrue();
        store.Inner.Should().BeOfType<InMemoryJobStore>();
        store.Keys.NamespaceChannelName.Should().Be(NotificationCommands.WakeChannel(Scope.Prefix));
        store.Keys.ControlsChannelName.Should().Be(NotificationCommands.ControlsChannel(Scope.Prefix));
        host.Host.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(store, "the index is the store, so the dashboard reads through it");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task WithoutOptions_UsesTheDefaultPrefix_AndTheNodesNamespace()
    {
        await using var host = RedisHost.Create(
            b => b.UseRedisNotifications(Scope.ConnectionString()).AddClient(),
            new Dictionary<string, string?> { ["Bellhop:Namespace"] = "orders" });

        var store = (RedisNotifyingJobStore)host.Store;

        store.Keys.NamespaceChannelName.Should().Be(NotificationCommands.WakeChannel(RedisKeyPrefix.Default, "orders"));
        store.Keys.ControlsChannelName.Should().Be(NotificationCommands.ControlsChannel(RedisKeyPrefix.Default));
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [InlineData("store first")]
    [InlineData("notifications first")]
    public async Task WrapsAStoreFromAFactory_InEitherOrder_AndDisposesItWithTheHost(string order)
    {
        DisposalCountingStore? created = null;
        var host = RedisHost.Create(b =>
        {
            if (order == "store first")
            {
                b.UseStore(_ => created = new DisposalCountingStore(new InMemoryJobStore(new FakeTimeProvider())));
            }

            b.UseRedisNotifications(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddWorker();
            if (order != "store first")
            {
                b.UseStore(_ => created = new DisposalCountingStore(new InMemoryJobStore(new FakeTimeProvider())));
            }
        });
        await host.StartAsync();
        var store = (RedisNotifyingJobStore)host.Store;
        var multiplexer = await store.Connection.GetMultiplexerAsync(Ct);

        store.Inner.Should().BeSameAs(created);
        await host.DisposeAsync();

        created!.Disposals.Should().Be(1, "Bellhop created the store, so the wrapper owns it");
        multiplexer.IsConnected.Should().BeFalse("the multiplexer it opened is disposed with it");
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [InlineData("store first")]
    [InlineData("notifications first")]
    public async Task WrapsAStoreInstance_InEitherOrder_AndNeverDisposesIt(string order)
    {
        var given = new DisposalCountingStore(new InMemoryJobStore(new FakeTimeProvider()));
        var host = RedisHost.Create(b =>
        {
            if (order == "store first")
            {
                b.UseStore(given);
            }

            b.UseRedisNotifications(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddWorker();
            if (order != "store first")
            {
                b.UseStore(given);
            }
        });
        await host.StartAsync();

        var store = host.Store.Should().BeOfType<RedisNotifyingJobStore>().Subject;
        store.Inner.Should().BeSameAs(given);
        host.Host.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(store);
        await host.DisposeAsync();

        given.Disposals.Should().Be(0, "the application owns a store it gave to UseStore");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task WithAMultiplexer_UsesThatInstance_AndLeavesItConnected()
    {
        var application = await Scope.ConnectAsync();
        var host = RedisHost.Create(b => b.UseRedisNotifications(application, o => o.KeyPrefix = Scope.Prefix).AddWorker());
        await host.StartAsync();

        var store = (RedisNotifyingJobStore)host.Store;
        store.Connection.OwnsMultiplexer.Should().BeFalse();
        (await store.Connection.GetMultiplexerAsync(Ct)).Should().BeSameAs(application);
        await host.DisposeAsync();

        application.IsConnected.Should().BeTrue("the application's multiplexer is the application's");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task WithoutArguments_UsesTheMultiplexerInDi_AndAnArgumentWinsOverIt()
    {
        var registered = await Scope.ConnectAsync();
        var passed = await Scope.ConnectAsync();
        await using var fromDi = RedisHost.Create(
            b => b.UseRedisNotifications(o => o.KeyPrefix = Scope.Prefix).AddClient(), services: s => s.AddSingleton<IConnectionMultiplexer>(registered));
        await using var withMultiplexer = RedisHost.Create(
            b => b.UseRedisNotifications(passed, o => o.KeyPrefix = Scope.Prefix).AddClient(), services: s => s.AddSingleton<IConnectionMultiplexer>(registered));
        await using var withConnectionString = RedisHost.Create(
            b => b.UseRedisNotifications(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient(),
            services: s => s.AddSingleton<IConnectionMultiplexer>(registered));

        (await ((RedisNotifyingJobStore)fromDi.Store).Connection.GetMultiplexerAsync(Ct)).Should().BeSameAs(registered);
        ((RedisNotifyingJobStore)fromDi.Store).Connection.OwnsMultiplexer.Should().BeFalse();
        (await ((RedisNotifyingJobStore)withMultiplexer.Store).Connection.GetMultiplexerAsync(Ct)).Should().BeSameAs(passed);
        ((RedisNotifyingJobStore)withConnectionString.Store).Connection.OwnsMultiplexer.Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task WithoutArguments_AndNoMultiplexerInDi_FailsTheStart_SayingSo()
    {
        await using var host = RedisHost.Create(b => b.UseRedisNotifications().AddClient());

        var failure = await host.TryStartAsync();

        failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be(
            "UseRedisNotifications was called without a connection string or a multiplexer, so Bellhop's Redis " +
            "notifications use the IConnectionMultiplexer registered in the application's services, but none is " +
            "registered. Register one, or pass a connection string or a multiplexer to UseRedisNotifications.");
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [InlineData("")]
    [InlineData("has space:")]
    [InlineData("{tag}:")]
    [InlineData("tab\t:")]
    [InlineData(null)]
    public async Task AnInvalidPrefix_FailsTheStart_NamingTheOption_AndDisposesTheStoreItWouldHaveWrapped(string? prefix)
    {
        DisposalCountingStore? created = null;
        await using var host = RedisHost.Create(b => b
            .UseStore(_ => created = new DisposalCountingStore(new InMemoryJobStore(new FakeTimeProvider())))
            .UseRedisNotifications(Scope.ConnectionString(), o => o.KeyPrefix = prefix!)
            .AddClient());

        var failure = await host.TryStartAsync();

        failure.Should().BeOfType<OptionsValidationException>()
            .Which.Failures.Should().ContainSingle().Which.Should().StartWith("RedisNotificationOptions.KeyPrefix is ");
        created!.Disposals.Should().Be(1, "the store was Bellhop's, and nothing else would dispose it");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task APrefixOf65Characters_FailsTheStart()
    {
        await using var host = RedisHost.Create(b => b.UseRedisNotifications(Scope.ConnectionString(), o => o.KeyPrefix = new string('p', 65)).AddClient());

        (await host.TryStartAsync()).Should().BeOfType<OptionsValidationException>();
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public void ASecondCall_IsRefusedWhenRegistering()
    {
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(b => b.UseRedisNotifications(Scope.ConnectionString()).UseRedisNotifications(Scope.ConnectionString())))
            .Should().Throw<InvalidOperationException>().WithMessage(
                "Bellhop already wraps its store with the Redis notifications of UseRedisNotifications; it cannot also wrap it with " +
                "the Redis notifications of UseRedisNotifications. Configure one.");
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [InlineData("UseRedis first")]
    [InlineData("notifications first")]
    public async Task WithUseRedis_FailsTheStart_InEitherOrder(string order)
    {
        await using var host = RedisHost.Create(b =>
        {
            _ = order == "UseRedis first"
                ? b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).UseRedisNotifications(Scope.ConnectionString())
                : b.UseRedisNotifications(Scope.ConnectionString()).UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix);
            b.AddClient();
        });

        var failure = await host.TryStartAsync();

        failure.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().StartWith("UseRedisNotifications was combined with UseRedis, but the Redis store already wakes its nodes");
    }

    [Theory]
    [Trait("Req", "REQ-516")]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankConnectionStringOrNoMultiplexer_IsRefusedWhenRegistering(string connectionString)
    {
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(b => b.UseRedisNotifications(connectionString)))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(connectionString));
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(b => b.UseRedisNotifications((IConnectionMultiplexer)null!)))
            .Should().Throw<ArgumentNullException>().WithParameterName("multiplexer");
    }

    [Fact]
    [Trait("Req", "REQ-516")]
    public async Task AConnectionStringThatCannotBeRead_IsRefusedAtTheStart_NamingUseRedisNotifications_AndNotTheString()
    {
        var connectionString = $"127.0.0.1:6379,password={SecretScan.CanaryPassword},connectTimeout=soon";
        await using var host = RedisHost.Create(b => b
            .UseStore(new InMemoryJobStore(new FakeTimeProvider(JobNode.Start)))
            .UseRedisNotifications(connectionString)
            .AddWorker());

        var thrown = await host.TryStartAsync();

        thrown.Should().BeOfType<ArgumentException>()
            .Which.Message.Should().StartWith("The Redis connection string given to UseRedisNotifications cannot be read");
        thrown!.ToString().Should().NotContain(SecretScan.CanaryPassword);
    }

    [Fact]
    [Trait("Req", "REQ-517")]
    [Trait("Req", "REQ-103")]
    public async Task WithRedisUnreachable_TheNodeStarts_AndProcessesAJob_AtItsNextPoll()
    {
        using var closed = ClosedPort.Reserve();
        var inner = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        await using var host = RedisHost.Create(b => b
            .UseStore(inner)
            .UseRedisNotifications($"127.0.0.1:{closed.Port},connectTimeout=500,password={SecretScan.CanaryPassword}", o => o.KeyPrefix = Scope.Prefix)
            .AddWorker());

        (await host.TryStartAsync()).Should().BeNull("nothing checks Redis when the host starts");

        // Logged by the worker's first wait for work, which starts after its poll's timer: the worker is idle.
        await Polling.UntilAsync(
            () => Task.FromResult(host.Logged("WakeupsNotSubscribed").Count > 0), "the worker's wait failed to subscribe", TimeSpan.FromSeconds(15));
        var id = (await host.Client.EnqueueAsync(new PlainJob("ada@example.com", 1), ct: Ct)).JobId;
        await Polling.UntilAsync(
            () => Task.FromResult(host.Logged("WakeupNotPublished").Count == 1), "the enqueue's PUBLISH failed", TimeSpan.FromSeconds(15));
        (await inner.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued, "no wake-up came, and the 1 s poll is not due");

        host.Clock.Advance(TimeSpan.FromSeconds(1));

        await Polling.UntilAsync(async () => (await inner.GetJobAsync(id, Ct))!.State == JobState.Succeeded, "the poll found the job", TimeSpan.FromSeconds(15));
    }
}
