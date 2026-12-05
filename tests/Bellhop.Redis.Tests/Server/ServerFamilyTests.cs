using Bellhop.Redis.Server;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// How the store names the server it checked, from the fields of HELLO and INFO as each family answers them: a family's
/// own version field first, then the name the server gives itself, then Redis by its redis_version; anything else is
/// not recognised, and keeps the name and version it reported.
/// </summary>
public sealed class ServerFamilyTests
{
    [Theory]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "TECH-69")]
    [MemberData(nameof(Families))]
    public void Identify_NamesEachRecognisedFamilyAndItsOwnVersion(string hello, string info, string family, string version)
    {
        var (found, _, detected) = DetectedServer.Identify(Fields(hello), RedisInfo.Parse(info));

        found.Should().NotBeNull();
        (found!.Name, detected).Should().Be((family, version));
    }

    public static TheoryData<string, string, string, string> Families => new()
    {
        { "server=redis,version=7.2.17,proto=3", "# Server\r\nredis_version:7.2.17\r\nredis_mode:standalone\r\n", "Redis", "7.2.17" },
        { "", "# Server\r\nredis_version:6.0.20\r\n", "Redis", "6.0.20" },
        // Valkey reports the Redis version it is compatible with in INFO: only its own version names it.
        { "server=valkey,version=8.1.4", "# Server\r\nredis_version:7.2.4\r\nserver_name:valkey\r\nvalkey_version:8.1.4\r\n", "Valkey", "8.1.4" },
        { "server=redis,version=7.2.4", "# Server\r\nredis_version:7.2.4\r\nvalkey_version:8.0.2\r\n", "Valkey", "8.0.2" },
        // Garnet answers HELLO as redis 7.4.3 and gives its own version beside it.
        { "server=redis,version=7.4.3,garnet_version=2.2.14", "# Server\r\ngarnet_version:2.2.14\r\nserver_name:garnet\r\nredis_version:7.4.3\r\n", "Garnet", "2.2.14" },
        { "", "# Server\r\nredis_version:6.2.0\r\ndragonfly_version:df-v1.34.1\r\n", "Dragonfly", "df-v1.34.1" },
        { "server=dragonfly,version=1.34.1", "# Server\r\nredis_version:7.4.0\r\n", "Dragonfly", "1.34.1" },
        { "", "# Server\r\nredis_version:4.0.0\r\nkvrocks_version:2.12.1\r\n", "Kvrocks", "2.12.1" },
        { "", "# Server\r\nredis_version:6.3.4\r\nkeydb_version:6.3.4\r\n", "KeyDB", "6.3.4" },
        { "server=keydb,version=6.3.4", "", "KeyDB", "6.3.4" },
        { "server=redict,version=7.3.2", "# Server\r\nredict_version:7.3.2\r\nredis_version:7.2.4\r\n", "Redict", "7.3.2" },
    };

    [Theory]
    [Trait("Req", "REQ-501")]
    [InlineData("server=pika,version=3.5.0", "# Server\r\nredis_version:4.0.0\r\n", "pika", "3.5.0")]
    [InlineData("", "# Server\r\nserver_name:tendis\r\nredis_version:4.0.0\r\n", "tendis", "4.0.0")]
    [InlineData("server=pika", "", "pika", "unknown")]
    public void Identify_ServerOfAnotherName_IsNotRecognised_AndKeepsTheNameAndVersionItReported(string hello, string info, string name, string version)
    {
        var (family, detectedName, detectedVersion) = DetectedServer.Identify(Fields(hello), RedisInfo.Parse(info));

        family.Should().BeNull("no family's adjustments apply to it");
        (detectedName, detectedVersion).Should().Be((name, version));
        var detected = new DetectedServer(family, detectedName, detectedVersion, null, true, 0, "noeviction");
        detected.IsIdentified.Should().BeTrue("the server gave its name");
        detected.Describe().Should().Be($"{name} {version} (not a recognised server family)");
    }

    [Fact]
    [Trait("Req", "REQ-501")]
    public void Identify_ServerThatGivesNeitherItsNameNorItsVersion_IsNotIdentified_AndSaysSo()
    {
        var (family, name, version) = DetectedServer.Identify(Fields(""), RedisInfo.Parse("# Server\r\nprocess_id:1\r\n"));
        var detected = new DetectedServer(family, name, version, null, true, 0, "noeviction");

        family.Should().BeNull();
        detected.IsIdentified.Should().BeFalse();
        detected.Describe().Should().Be("a server that gave neither its name nor its version");
    }

    [Fact]
    [Trait("Req", "REQ-500")]
    public void Describe_RecognisedFamily_IsTheFamilyAndItsVersion()
    {
        var valkey = RedisFamily.Compatible.Single(f => f.Name == "Valkey");

        new DetectedServer(valkey, "valkey", "8.1.4", null, false, 0, "noeviction").Describe().Should().Be("Valkey 8.1.4");
        new DetectedServer(RedisFamily.Redis, "redis", "7.2.17", null, null, null, null).Describe().Should().Be("Redis 7.2.17");
    }

    [Fact]
    [Trait("Req", "REQ-500")]
    public void Families_AreTheSevenTheStoreRecognises()
    {
        new[] { RedisFamily.Redis }.Concat(RedisFamily.Compatible).Select(f => f.Name)
            .Should().BeEquivalentTo("Redis", "Valkey", "Garnet", "Dragonfly", "Kvrocks", "KeyDB", "Redict");
    }

    [Theory]
    [Trait("Req", "REQ-505")]
    [InlineData("noeviction", false)]
    [InlineData("NoEviction", false)]
    [InlineData("allkeys-lru", true)]
    [InlineData("volatile-lru", true)]
    [InlineData("allkeys-lfu", true)]
    [InlineData(null, false)]
    public void MayEvict_IsAnyPolicyReadThatIsNotNoeviction(string? policy, bool mayEvict) =>
        new DetectedServer(RedisFamily.Redis, "redis", "7.2.17", null, true, 0, policy).MayEvict.Should().Be(mayEvict);

    [Fact]
    [Trait("Req", "TECH-69")]
    public void InfoReply_IsReadIntoItsFields_SkippingSectionHeadersAndBlankLines()
    {
        var fields = RedisInfo.Parse("# Server\r\nredis_version:7.2.17\r\n\r\n# Memory\r\nused_memory:1024\r\nmaxmemory_policy:noeviction\nrdb_last_save_time:1:2\r\nnot a field\r\n");

        fields.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["redis_version"] = "7.2.17",
            ["used_memory"] = "1024",
            ["maxmemory_policy"] = "noeviction",
            ["rdb_last_save_time"] = "1:2",
        });
        fields["USED_MEMORY"].Should().Be("1024", "field names are matched ignoring case");
        RedisInfo.Parse(null).Should().BeEmpty();
    }

    /// <summary>HELLO's reply as the probe reads it, from "key=value,..." pairs.</summary>
    private static IReadOnlyDictionary<string, string> Fields(string pairs) =>
        pairs.Length == 0
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : pairs.Split(',').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : "", StringComparer.OrdinalIgnoreCase);
}
