using Bellhop.Benchmarks.Tests.Harness;

namespace Bellhop.Benchmarks.Tests.HarnessTests;

public sealed class RedisScopeTests
{
    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-9")]
    public void ReadVersion_RedisServer_IsRedisWithItsVersion()
    {
        var info = Info(("redis_version", "7.4.1"), ("redis_mode", "standalone"), ("os", "Linux 6.8.0 x86_64"));

        RedisScope.ReadVersion(info).Should().Be(new ServerVersion("Redis", "7.4.1"));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    [Trait("Req", "NFR-9")]
    public void ReadVersion_ValkeyServer_IsValkeyWithItsVersionAndTheRedisVersionItReports()
    {
        var info = Info(("redis_version", "7.2.4"), ("server_name", "valkey"), ("valkey_version", "8.0.1"));

        RedisScope.ReadVersion(info).Should().Be(new ServerVersion("Valkey", "8.0.1 (redis_version 7.2.4)"));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ReadVersion_NoVersionField_IsRedisOfUnknownVersion()
    {
        RedisScope.ReadVersion(Info(("redis_mode", "standalone"))).Should().Be(new ServerVersion("Redis", "unknown"));
        RedisScope.ReadVersion(Info()).Should().Be(new ServerVersion("Redis", "unknown"));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ReadVersion_ValkeyVersionWithoutRedisVersion_SaysTheRedisVersionIsUnknown()
    {
        RedisScope.ReadVersion(Info(("valkey_version", "8.1.0"))).Should().Be(new ServerVersion("Valkey", "8.1.0 (redis_version unknown)"));
    }

    [Fact]
    [Trait("Req", "TECH-123")]
    public void ReadVersion_NoInfo_IsRejected()
    {
        var act = () => RedisScope.ReadVersion(null!);

        act.Should().ThrowExactly<ArgumentNullException>().WithParameterName("info");
    }

    private static Dictionary<string, string> Info(params (string Key, string Value)[] fields) =>
        fields.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
}
