using System.Globalization;
using System.Text;
using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop.Redis.Tests.Storage;

/// <summary>
/// The Redis store lowers the default payload hard limit to 256 KB: a payload just over it is refused naming
/// the size and the limit, with nothing sent and no key written, while a configured limit, in configuration or code and
/// whatever the order of the calls, applies in its place.
/// </summary>
public sealed class PayloadLimitTests(RedisServer server) : RedisTest(server)
{
    private const long _limit = 256 * 1024;

    [Theory]
    [Trait("Req", "REQ-513")]
    [InlineData("a connection string")]
    [InlineData("a multiplexer")]
    [InlineData("the registered multiplexer")]
    public async Task UseRedis_WithNoLimitConfigured_Sets256KbAsTheHardLimit(string how)
    {
        var application = await Scope.ConnectAsync();
        await using var host = RedisHost.Create(
            b => (how switch
            {
                "a connection string" => b.UseRedis(Scope.ConnectionString()),
                "a multiplexer" => b.UseRedis(application),
                _ => b.UseRedis(),
            }).AddClient(),
            services: s => s.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(application));

        var options = host.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;

        (options.PayloadHardLimit, options.PayloadSoftLimit).Should().Be((262_144L, 65_536L), "only the hard limit is the store's");
        RedisJobStore.DefaultPayloadHardLimit.Should().Be(262_144);
    }

    [Theory]
    [Trait("Req", "REQ-513")]
    [InlineData("configuration")]
    [InlineData("code before UseRedis")]
    [InlineData("code after UseRedis")]
    public async Task ConfiguredLimit_AppliesInPlaceOf256Kb(string how)
    {
        const long configured = 512 * 1024;
        await using var host = RedisHost.Create(
            b =>
            {
                if (how == "code before UseRedis")
                {
                    b.Configure(o => o.PayloadHardLimit = configured);
                }

                b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient();
                if (how == "code after UseRedis")
                {
                    b.Configure(o => o.PayloadHardLimit = configured);
                }
            },
            how == "configuration" ? new Dictionary<string, string?> { ["Bellhop:PayloadHardLimit"] = configured.ToString(CultureInfo.InvariantCulture) } : null);

        host.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PayloadHardLimit.Should().Be(configured);
        await host.StartAsync();
        await FluentActions.Awaiting(() => host.Client.EnqueueAsync(Payloads.Blob(configured + 1), ct: Ct))
            .Should().ThrowAsync<JobPayloadTooLargeException>().WithMessage($"*{configured + 1} bytes*{configured} bytes*");
    }

    [Fact]
    [Trait("Req", "REQ-513")]
    [Trait("Req", "REQ-148")]
    public async Task PayloadJustOver256Kb_IsRefused_NamingTheSizeAndTheLimit_AndNoKeyIsWritten()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());
        await host.StartAsync();
        var keys = await Scope.KeysAsync();
        var sent = (await Scope.RecordedAsync()).Count;

        var refusal = (await FluentActions.Awaiting(() => host.Client.EnqueueAsync(Payloads.Blob(_limit + 1), ct: Ct))
            .Should().ThrowAsync<JobPayloadTooLargeException>()).Which;

        (refusal.Size, refusal.Limit).Should().Be((_limit + 1, _limit));
        refusal.Message.Should().Be(
            "The payload of job \"BlobJob\" is 262145 bytes, larger than the payload hard limit of 262144 bytes " +
            "(Bellhop:PayloadHardLimit), so nothing was stored. Keep large data elsewhere and put a reference to it in the job.");
        (await Scope.KeysAsync()).Should().Equal(keys, "no key is written");
        (await Scope.RecordedAsync()).Should().HaveCount(sent, "nothing is sent to the server");
    }

    [Fact]
    [Trait("Req", "REQ-513")]
    public async Task PayloadOfExactly256Kb_PassesTheLimit_AndIsStored()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(Scope.ConnectionString(), o => o.KeyPrefix = Scope.Prefix).AddClient());
        await host.StartAsync();

        var id = (await host.Client.EnqueueAsync(Payloads.Blob(_limit), ct: Ct)).JobId;

        var job = await host.Store.GetJobAsync(id, Ct);
        job!.State.Should().Be(JobState.Enqueued);
        ((long)Encoding.UTF8.GetByteCount(job.Payload)).Should().Be(_limit, "the job is stored with its whole payload");
    }
}
