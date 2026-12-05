using Bellhop.Redis.Storage;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The store on Valkey, whatever server the suite runs on: the startup summary names Valkey and its own version, not the
/// redis_version 7.2.4 its INFO reports.
/// </summary>
public sealed class ValkeyDetectionTests(ValkeyServer valkey) : IClassFixture<ValkeyServer>
{
    [Fact]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "REQ-501")]
    [Trait("Req", "NFR-41")]
    public async Task HostOnValkey_SummaryNamesValkeyAndItsOwnVersion_NotTheRedisVersionItsInfoReports()
    {
        await using var scope = await RedisTestScope.CreateAsync(valkey);
        valkey.Software.Should().StartWith("valkey ", "the fixture runs Valkey");
        var version = valkey.Software["valkey ".Length..];
        await using var host = RedisHost.Create(b => b.UseRedis(scope.ConnectionString(), o => o.KeyPrefix = scope.Prefix).AddClient());

        await host.StartAsync();

        var summary = host.Logged("NodeRunning").Should().ContainSingle().Subject.Message;
        summary.Should().Contain($"  Store: RedisJobStore on Valkey {version}, namespace default,").And.NotContain("7.2.4");
        SecretScan.Find(summary).Should().BeEmpty();
        host.Logged("ServerFamilyNotRecognised").Should().BeEmpty();
        ((RedisJobStore)host.Store).Readiness.Server!.Family!.Name.Should().Be("Valkey");
        await host.DisposeAsync();
        (await scope.ViolationsAsync()).Should().BeEmpty();
    }
}
