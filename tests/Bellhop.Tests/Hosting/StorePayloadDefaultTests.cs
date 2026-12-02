using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Hosting;

/// <summary>
/// A store package that keeps payloads in memory registers with a lower default PayloadHardLimit (the Redis store's 256
/// KB): the default applies only while no limit is configured, in configuration or code, whatever the order of the
/// calls; every other store keeps the core's 1 MB.
/// </summary>
public sealed class StorePayloadDefaultTests
{
    private const long Kb = 1024;
    private const long StoreDefault = 256 * Kb;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-513")]
    [Trait("Req", "REQ-147")]
    public async Task StoreWithA256KbDefault_StoresAPayloadOfExactly256Kb_WithTheSoftLimitWarning()
    {
        var store = NewStore();
        await using var host = await StartAsync(b => b.UseStore(_ => store, "a store with a 256 KB default", StoreDefault));

        var id = (await host.Client.EnqueueAsync(Payloads.Blob(StoreDefault), ct: Ct)).JobId;

        (await store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued);
        host.Logged("PayloadAboveSoftLimit").Should().ContainSingle()
            .Which.Message.Should().Contain($"is {StoreDefault} bytes, larger than the payload soft limit of 65536 bytes");
    }

    [Fact]
    [Trait("Req", "REQ-513")]
    [Trait("Req", "REQ-148")]
    public async Task StoreWithA256KbDefault_RejectsAPayloadOneByteOver_NamingTheSizeAndTheLimit_AndStoresNothing()
    {
        var store = NewStore();
        await using var host = await StartAsync(b => b.UseStore(_ => store, "a store with a 256 KB default", StoreDefault));

        var rejected = (await FluentActions.Awaiting(() => host.Client.EnqueueAsync(Payloads.Blob(StoreDefault + 1), ct: Ct))
            .Should().ThrowAsync<JobPayloadTooLargeException>()).Which;

        (rejected.Size, rejected.Limit).Should().Be((StoreDefault + 1, StoreDefault));
        rejected.Message.Should().Contain($"is {StoreDefault + 1} bytes, larger than the payload hard limit of {StoreDefault} bytes")
            .And.Contain("nothing was stored");
        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull("nothing was stored");
    }

    [Theory]
    [Trait("Req", "REQ-513")]
    [Trait("Req", "REQ-105")]
    [MemberData(nameof(ConfiguredLimits))]
    public void ConfiguredLimit_WinsOverTheStoresDefault_InConfigurationOrCode_BeforeOrAfterTheStore(string how, long configured)
    {
        var store = NewStore();
        var configuration = new Dictionary<string, string?>();
        if (how == "configuration")
        {
            configuration["Bellhop:PayloadHardLimit"] = configured.ToString(CultureInfo.InvariantCulture);
        }

        var builder = HostingTesting.Builder(configuration);
        builder.Services.AddBellhop(b =>
        {
            if (how == "code before the store")
            {
                b.Configure(o => o.PayloadHardLimit = configured);
            }

            b.UseStore(_ => store, "a store with a 256 KB default", StoreDefault).AddClient();
            if (how == "code after the store")
            {
                b.Configure(o => o.PayloadHardLimit = configured);
            }
        });
        using var host = builder.Build();

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PayloadHardLimit.Should().Be(configured, how);
    }

    public static TheoryData<string, long> ConfiguredLimits => new()
    {
        { "configuration", 2 * 1024 * Kb },
        { "configuration", 100 * Kb },
        { "code before the store", 2 * 1024 * Kb },
        { "code after the store", 100 * Kb },
        // The core's own default, set on purpose, is a configured value too: it wins over the store's.
        { "code after the store", 1024 * Kb },
    };

    [Fact]
    [Trait("Req", "REQ-513")]
    [Trait("Req", "REQ-148")]
    public async Task ConfiguredLimitAboveTheStoresDefault_StoresWhatTheDefaultWouldReject()
    {
        var store = NewStore();
        await using var host = await StartAsync(
            b => b.UseStore(_ => store, "a store with a 256 KB default", StoreDefault),
            new Dictionary<string, string?> { ["Bellhop:PayloadHardLimit"] = (512 * Kb).ToString(CultureInfo.InvariantCulture) });

        var id = (await host.Client.EnqueueAsync(Payloads.Blob(StoreDefault + 1), ct: Ct)).JobId;

        (await store.GetJobAsync(id, Ct)).Should().NotBeNull();
        await FluentActions.Awaiting(() => host.Client.EnqueueAsync(Payloads.Blob((512 * Kb) + 1), ct: Ct))
            .Should().ThrowAsync<JobPayloadTooLargeException>().WithMessage("*524289 bytes*524288 bytes*");
    }

    [Theory]
    [Trait("Req", "REQ-105")]
    [Trait("Req", "REQ-513")]
    [InlineData("UseStore with an instance")]
    [InlineData("UseStore with a factory")]
    [InlineData("UseInMemoryStore")]
    [InlineData("no store")]
    public void StoreWithoutADefaultOfItsOwn_KeepsThe1MbDefault(string how)
    {
        var builder = HostingTesting.Builder();
        builder.Services.AddBellhop(b =>
        {
            _ = how switch
            {
                "UseStore with an instance" => b.UseStore(NewStore()),
                "UseStore with a factory" => b.UseStore(_ => NewStore()),
                "UseInMemoryStore" => b.UseInMemoryStore(),
                _ => b,
            };
            b.AddClient();
        });
        using var host = builder.Build();

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PayloadHardLimit.Should().Be(1024 * Kb);
    }

    [Fact]
    [Trait("Req", "REQ-105")]
    [Trait("Req", "REQ-148")]
    public async Task StoreWithoutADefaultOfItsOwn_StoresAPayloadOver256Kb()
    {
        var store = NewStore();
        await using var host = await StartAsync(b => b.UseStore(_ => store));

        var id = (await host.Client.EnqueueAsync(Payloads.Blob(StoreDefault + 1), ct: Ct)).JobId;

        (await store.GetJobAsync(id, Ct)).Should().NotBeNull("the 1 MB default applies");
    }

    [Theory]
    [Trait("Req", "REQ-513")]
    [InlineData(0)]
    [InlineData(-1)]
    public void StoreDefaultBelowOneByte_IsRefusedWhenRegistering(long limit)
    {
        var services = new ServiceCollection();

        FluentActions.Invoking(() => services.AddBellhop(b => b.UseStore(_ => NewStore(), "a store", limit)))
            .Should().Throw<ArgumentOutOfRangeException>().WithParameterName("defaultPayloadHardLimit");
    }

    [Fact]
    [Trait("Req", "REQ-513")]
    public void SecondStore_IsRefused_AlsoWhenEitherCarriesADefault()
    {
        var services = new ServiceCollection();

        FluentActions.Invoking(() => services.AddBellhop(b => b.UseStore(_ => NewStore(), "the first store", StoreDefault).UseStore(NewStore())))
            .Should().Throw<InvalidOperationException>().WithMessage("Bellhop already uses the first store*");
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(b => b.UseInMemoryStore().UseStore(_ => NewStore(), "the second store", StoreDefault)))
            .Should().Throw<InvalidOperationException>().WithMessage("*cannot also use the second store*");
    }

    private static InMemoryJobStore NewStore() => new(new FakeTimeProvider(JobNode.Start));

    private static async Task<ClientHost> StartAsync(Action<BellhopBuilder> useStore, IDictionary<string, string?>? configuration = null)
    {
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder(configuration);
        builder.Logging.AddProvider(logs);
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(JobNode.Start));
        builder.Services.AddBellhop(b =>
        {
            useStore(b);
            b.AddClient().AddJob<BlobJob, NoopHandler<BlobJob>>();
        });
        var host = builder.Build();
        await host.StartAsync(Ct);
        return new ClientHost(host, logs);
    }

    private sealed class ClientHost(IHost host, CapturingLoggerProvider logs) : IAsyncDisposable
    {
        public IJobClient Client => host.Services.GetRequiredService<IJobClient>();

        public IReadOnlyList<LogEntry> Logged(string eventName) => [.. logs.Entries.Where(e => e.EventId.Name == eventName)];

        public async ValueTask DisposeAsync()
        {
            await host.StopAsync(Ct);
            host.Dispose();
        }
    }
}
