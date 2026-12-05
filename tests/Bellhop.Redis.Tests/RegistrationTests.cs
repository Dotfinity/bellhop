using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests;

/// <summary>
/// Which multiplexer the store uses, with an application's DI container: a connection string gives the store one of its
/// own, which it disposes; a multiplexer passed to UseRedis, or else the one registered in DI, is the application's,
/// which the store uses and never disposes; an argument wins over a registration; and none at all fails the start.
/// </summary>
public sealed class RegistrationTests(RedisServer server) : RedisTest(server)
{
    [Fact]
    [Trait("Req", "TECH-53")]
    public async Task UseRedisWithAConnectionString_GivesTheStoreAMultiplexerOfItsOwn()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());

        var store = host.Store.Should().BeOfType<RedisJobStore>().Subject;

        store.Connection.OwnsMultiplexer.Should().BeTrue();
        store.Keys.Store.ToString().Should().Be(Scope.Prefix + "{_shared}:store", "the prefix is the configured one");
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    public async Task UseRedisWithAMultiplexer_UsesThatInstance_AndDoesNotOwnIt()
    {
        var application = await Scope.ConnectAsync();
        await using var host = RedisHost.Create(b => b.UseRedis(application, o => o.KeyPrefix = Scope.Prefix).AddClient());

        var store = (RedisJobStore)host.Store;

        store.Connection.OwnsMultiplexer.Should().BeFalse();
        (await store.Connection.GetMultiplexerAsync(Ct)).Should().BeSameAs(application);
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    public async Task UseRedisWithoutArguments_UsesTheMultiplexerRegisteredInDi_AndDoesNotOwnIt()
    {
        var application = await Scope.ConnectAsync();
        await using var host = RedisHost.Create(
            b => b.UseRedis(o => o.KeyPrefix = Scope.Prefix).AddClient(),
            services: s => s.AddSingleton<IConnectionMultiplexer>(application));

        var store = (RedisJobStore)host.Store;

        store.Connection.OwnsMultiplexer.Should().BeFalse();
        (await store.Connection.GetMultiplexerAsync(Ct)).Should().BeSameAs(application);
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    public async Task ArgumentToUseRedis_WinsOverTheMultiplexerRegisteredInDi()
    {
        var registered = await Scope.ConnectAsync();
        var passed = await Scope.ConnectAsync();
        await using var withMultiplexer = RedisHost.Create(
            b => b.UseRedis(passed, o => o.KeyPrefix = Scope.Prefix).AddClient(),
            services: s => s.AddSingleton<IConnectionMultiplexer>(registered));
        await using var withConnectionString = RedisHost.Create(
            b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient(),
            services: s => s.AddSingleton<IConnectionMultiplexer>(registered));

        (await ((RedisJobStore)withMultiplexer.Store).Connection.GetMultiplexerAsync(Ct)).Should().BeSameAs(passed);
        ((RedisJobStore)withConnectionString.Store).Connection.OwnsMultiplexer.Should().BeTrue("the store opens its own from the connection string");
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    public async Task UseRedisWithoutArguments_AndNoMultiplexerRegistered_FailsTheStart_SayingSo()
    {
        await using var host = RedisHost.Create(b => b.UseRedis().AddClient());

        var failure = await host.TryStartAsync();

        failure.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be(
            "UseRedis was called without a connection string or a multiplexer, so the Bellhop Redis store uses the " +
            "IConnectionMultiplexer registered in the application's services, but none is registered. Register one, " +
            "or pass a connection string or a multiplexer to UseRedis.");
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    public async Task DisposingTheStore_LeavesABorrowedMultiplexerConnected_AndUsable()
    {
        var application = await Scope.ConnectAsync();
        var store = new RedisJobStore(new RedisConnection(application), Scope.Options(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        await store.MigrateAsync(Ct);

        await store.DisposeAsync();
        store.Dispose();

        application.IsConnected.Should().BeTrue();
        (await application.GetDatabase(0).HashGetAsync(Scope.Prefix + "{_shared}:store", "layout")).ToString().Should().Be("1");
        await FluentActions.Awaiting(() => store.GetSchemaAsync(Ct)).Should().ThrowAsync<ObjectDisposedException>("the store is done with it");
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    public async Task DisposingTheStore_DisposesTheMultiplexerItOpened_AndAStoreThatNeverConnectedOpensNone()
    {
        var store = Scope.CreateStore();
        var neverUsed = Scope.CreateStore();
        await store.MigrateAsync(Ct);
        var multiplexer = await store.Connection.GetMultiplexerAsync(Ct);

        await store.DisposeAsync();
        await neverUsed.DisposeAsync();

        multiplexer.IsConnected.Should().BeFalse("the store disposed the multiplexer it opened");
        await FluentActions.Awaiting(() => store.GetSchemaAsync(Ct)).Should().ThrowAsync<ObjectDisposedException>();
        await FluentActions.Awaiting(() => neverUsed.Connection.GetMultiplexerAsync(Ct)).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Theory]
    [Trait("Req", "TECH-53")]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankConnectionString_ThrowsWhenRegistering(string connectionString)
    {
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(b => b.UseRedis(connectionString)))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(connectionString));
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(b => b.UseRedis((IConnectionMultiplexer)null!)))
            .Should().Throw<ArgumentNullException>().WithParameterName("multiplexer");
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    public void SecondStore_IsRefusedWhenRegistering_NamingBoth()
    {
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(b => b.UseInMemoryStore().UseRedis(Scope.ConnectionString())))
            .Should().Throw<InvalidOperationException>().WithMessage("Bellhop already uses * it cannot also use the Redis store. Configure one store.");
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(b => b.UseRedis(Scope.ConnectionString()).UseInMemoryStore()))
            .Should().Throw<InvalidOperationException>().WithMessage("Bellhop already uses the Redis store; *");
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    public async Task UseRedis_WithAnUnreachableServer_RegistersAndBuildsWithoutConnecting()
    {
        await using var host = RedisHost.Create(b => b.UseRedis("nowhere.invalid:6379,password=" + SecretScan.CanaryPassword).AddClient());

        var store = (RedisJobStore)host.Store;

        store.Connection.OwnsMultiplexer.Should().BeTrue("the store connects on its first call, when the host starts, not before");
        (await Scope.RecordedAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-53")]
    [Trait("Req", "TECH-70")]
    public async Task ResolvedStore_IsTheIndexToo()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());

        host.Host.Services.GetRequiredService<IJobIndex>().Should().BeSameAs(host.Store);
    }
}
