using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests;

/// <summary>
/// How the store composes its key names (prefix, the namespace's hash tag, the rest), which prefixes it accepts, and
/// that a namespace's keys all hash to one Cluster slot while two namespaces have different tags.
/// </summary>
public sealed class RedisKeysTests
{
    [Fact]
    [Trait("Req", "TECH-68")]
    public void DefaultPrefixAndNamespace_GiveBellhopKeys_WithTheNamespaceAsTheHashTag()
    {
        var keys = new RedisKeys(RedisKeyPrefix.Default, "default");

        ((string?)keys.Namespace("job:42")).Should().Be("bellhop:{default}:job:42");
        ((string?)keys.Namespace("queue:emails:ready")).Should().Be("bellhop:{default}:queue:emails:ready");
        ((string?)keys.Store).Should().Be("bellhop:{_shared}:store");
        ((string?)keys.MigrationLock).Should().Be("bellhop:{_shared}:migration-lock");
        ((string?)keys.Shared("concurrency:imports")).Should().Be("bellhop:{_shared}:concurrency:imports");
        ((string?)keys.NamespaceRoute).Should().Be("bellhop:{default}:");
        new RedisStoreOptions().KeyPrefix.Should().Be("bellhop:");
    }

    [Fact]
    [Trait("Req", "TECH-68")]
    public void ConfiguredPrefix_StartsEveryKey_AndNoneStartsWithBellhop()
    {
        var keys = new RedisKeys("orders-app:", "billing");

        string?[] names = [keys.Namespace("job:1"), keys.Namespace("nodes"), keys.Store, keys.MigrationLock, keys.Shared("concurrency:k"), keys.NamespaceRoute];

        names.Should().OnlyContain(k => k!.StartsWith("orders-app:{", StringComparison.Ordinal) && !k.StartsWith("bellhop:", StringComparison.Ordinal));
        ((string?)keys.Namespace("job:1")).Should().Be("orders-app:{billing}:job:1");
    }

    [Fact]
    [Trait("Req", "TECH-68")]
    [Trait("Req", "TECH-58")]
    public void TwoNamespaces_HaveDisjointKeys_DistinctPrefixesAndDistinctHashTags_AndShareOnlyTheStoreWideKeys()
    {
        var a = new RedisKeys("bellhop:", "orders");
        var b = new RedisKeys("bellhop:", "billing");
        string[] rests = ["job:1", "queue:default:ready", "scheduled", "nodes", "unique:order-7", "generation"];

        var aKeys = rests.Select(r => a.Namespace(r).ToString()).ToList();
        var bKeys = rests.Select(r => b.Namespace(r).ToString()).ToList();

        aKeys.Should().NotIntersectWith(bKeys);
        aKeys.Should().OnlyContain(k => k.StartsWith("bellhop:{orders}:", StringComparison.Ordinal));
        bKeys.Should().OnlyContain(k => k.StartsWith("bellhop:{billing}:", StringComparison.Ordinal));
        aKeys.Select(RedisKeys.HashTag).Distinct().Should().Equal("orders");
        bKeys.Select(RedisKeys.HashTag).Distinct().Should().Equal("billing");
        (a.Store.ToString(), a.MigrationLock.ToString()).Should().Be((b.Store.ToString(), b.MigrationLock.ToString()), "the layout version is store-wide");
    }

    [Fact]
    [Trait("Req", "TECH-58")]
    public void KeysOfOneNamespace_HashToOneClusterSlot_AndTheStoreWideKeysToTheSharedTagsSlot()
    {
        string[] rests = ["job:1", "job:99999", "queue:emails:ready", "queue:emails:working:node-7", "leases", "state:3", "tag:vip", "recurring:nightly", "unique:k", "reset"];
        foreach (var name in new[] { "default", "orders", "billing", "a", "tenant_42" })
        {
            var keys = new RedisKeys("bellhop:", name);
            var slots = rests
                .Select(r => HashSlots.Slot(keys.Namespace(r).ToString()))
                .Append(HashSlots.Slot(keys.NamespaceRoute.ToString()))
                .Distinct()
                .ToList();

            slots.Should().Equal([HashSlots.Slot("{" + name + "}")], $"every key of {name} hashes by its tag alone");
        }

        var shared = new RedisKeys("x:", "default");
        new[] { shared.Store, shared.MigrationLock, shared.Shared("concurrency:a") }.Select(k => HashSlots.Slot(k.ToString())).Distinct()
            .Should().Equal(HashSlots.Slot("{_shared}"));
    }

    [Fact]
    [Trait("Req", "TECH-58")]
    public void HashSlots_FollowTheClusterSpecification()
    {
        HashSlots.Crc16("123456789"u8.ToArray()).Should().Be(0x31C3, "the specification's check value of CRC16-XMODEM");
        HashSlots.Slot("foo").Should().Be(12182);
        HashSlots.Slot("{user1000}.following").Should().Be(HashSlots.Slot("{user1000}.followers"));
        HashSlots.Slot("{user1000}.following").Should().Be(HashSlots.Slot("user1000"));
    }

    [Theory]
    [Trait("Req", "TECH-58")]
    [InlineData("bellhop:{default}:job:1", "default")]
    [InlineData("p:{_shared}:store", "_shared")]
    [InlineData("a{b}c{d}", "b")]
    [InlineData("}{x}", "x")]
    [InlineData("a{}c{d}", "a{}c{d}")]
    [InlineData("a{b", "a{b")]
    [InlineData("plain", "plain")]
    public void HashTag_IsTheTextOfTheFirstBraces_OrTheWholeKeyWhenThoseAreEmptyOrMissing(string key, string tag)
    {
        RedisKeys.HashTag(key).Should().Be(tag);
        HashSlots.Tag(key).Should().Be(tag, "the store's reading agrees with the specification's");
    }

    [Theory]
    [Trait("Req", "TECH-68")]
    [InlineData("bellhop:")]
    [InlineData("a")]
    [InlineData("orders-app:jobs:")]
    [InlineData("!~#$%&'()*+,-./0123456789;<=>?@[\\]^_`|")]
    public void Prefix_OfOneTo64PrintableAsciiCharactersWithoutBraces_IsAccepted(string prefix)
    {
        RedisKeyPrefix.IsValid(prefix).Should().BeTrue();
        RedisKeyPrefix.IsValid(new string('p', 64)).Should().BeTrue("64 characters is the longest");
        FluentActions.Invoking(() => CreateStore(prefix).Dispose()).Should().NotThrow();
    }

    [Theory]
    [Trait("Req", "TECH-68")]
    [MemberData(nameof(InvalidPrefixes))]
    public void InvalidPrefix_IsRefusedWhenTheStoreIsCreated_NamingTheOption(string? prefix, string shown)
    {
        RedisKeyPrefix.IsValid(prefix).Should().BeFalse();

        var refusal = FluentActions.Invoking(() => CreateStore(prefix)).Should().Throw<OptionsValidationException>().Which;

        (refusal.OptionsName, refusal.OptionsType).Should().Be((nameof(RedisStoreOptions), typeof(RedisStoreOptions)));
        refusal.Message.Should().StartWith($"RedisStoreOptions.KeyPrefix is {shown}; it must be 1 to 64 printable ASCII characters")
            .And.Contain("neither { nor }").And.Contain("Set it in UseRedis");
    }

    public static TheoryData<string?, string> InvalidPrefixes => new()
    {
        { null, "null" },
        { "", "\"\"" },
        { new string('p', 65), $"\"{new string('p', 65)}\"" },
        { "a{b}:", "\"a{b}:\"" },
        { "{", "\"{\"" },
        { "}", "\"}\"" },
        { "my app:", "\"my app:\"" },
        { "tab\t:", "\"tab\t:\"" },
        { "nl\n:", "\"nl\n:\"" },
        { "caf" + (char)0xE9 + ":", "\"caf" + (char)0xE9 + ":\"" },
        { "del" + (char)0x7F, "\"del" + (char)0x7F + "\"" },
    };

    [Fact]
    [Trait("Req", "TECH-58")]
    public async Task ScriptCall_WithKeysOfTwoHashTagsOrNoKey_IsRefusedBeforeAnythingIsSent()
    {
        // No database: a call that got past the check would fail on it, not with the check's message.
        IDatabaseAsync database = null!;

        await FluentActions.Awaiting(() => RedisScripts.MigrateLayout.EvaluateAsync(database, ["p:{_shared}:store", "p:{default}:x"], 1))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The script migrate-layout is called with keys of different hash tags (p:{_shared}:store and p:{default}:x)*");
        await FluentActions.Awaiting(() => RedisScripts.ReleaseMigrationLock.EvaluateAsync(database, [], 1))
            .Should().ThrowAsync<ArgumentException>().WithMessage("The script release-migration-lock is called with no key*");
        await FluentActions.Awaiting(() => RedisScripts.MigrateLayout.EvaluateAsync(database, ["a{x}:1", "b{y}:2", "a{x}:3"], 1))
            .Should().ThrowAsync<ArgumentException>();
    }

    [Theory]
    [Trait("Req", "TECH-68")]
    [InlineData("")]
    [InlineData("Default")]
    [InlineData("_shared")]
    [InlineData("1st")]
    public void InvalidNamespace_IsRefusedWhenTheStoreIsCreated_SoNoKeyCanTakeTheSharedTag(string namespaceName)
    {
        FluentActions.Invoking(() => new RedisJobStore(
                new RedisConnection("127.0.0.1:1"), new RedisStoreOptions(), new FakeTimeProvider(), NullLoggerFactory.Instance, namespaceName))
            .Should().Throw<ArgumentException>().WithParameterName(nameof(namespaceName));
    }

    private static RedisJobStore CreateStore(string? prefix) =>
        new(new RedisConnection("127.0.0.1:1"), new RedisStoreOptions { KeyPrefix = prefix! }, new FakeTimeProvider(), NullLoggerFactory.Instance);
}
