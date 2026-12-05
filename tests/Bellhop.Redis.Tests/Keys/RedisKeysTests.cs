using System.Reflection;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Scripts;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Keys;

/// <summary>
/// How the store composes its key names (prefix, the shared hash tag, the namespace, the rest), which prefixes it
/// accepts, that every key of a store hashes to the one Cluster slot of the shared tag, and how a script call's keys are
/// checked: one hash tag, one namespace at most, and store-wide keys beside a namespace's only for a spanning script.
/// </summary>
public sealed class RedisKeysTests
{
    [Fact]
    [Trait("Req", "TECH-68")]
    public void DefaultPrefixAndNamespace_GiveBellhopKeys_WithTheSharedHashTagThenTheNamespace()
    {
        var keys = new RedisKeys(RedisKeyPrefix.Default, "default");

        ((string?)keys.Namespace("job:42")).Should().Be("bellhop:{_shared}{default}:job:42");
        ((string?)keys.Namespace("queue:emails:ready")).Should().Be("bellhop:{_shared}{default}:queue:emails:ready");
        ((string?)keys.Store).Should().Be("bellhop:{_shared}:store");
        ((string?)keys.MigrationLock).Should().Be("bellhop:{_shared}:migration-lock");
        ((string?)keys.Shared("concurrency:imports")).Should().Be("bellhop:{_shared}:concurrency:imports");
        ((string?)keys.StoreRoute).Should().Be("bellhop:{_shared}{default}:");
        new RedisStoreOptions().KeyPrefix.Should().Be("bellhop:");
    }

    [Fact]
    [Trait("Req", "TECH-68")]
    public void ConfiguredPrefix_StartsEveryKey_AndNoneStartsWithBellhop()
    {
        var keys = new RedisKeys("orders-app:", "billing");

        string?[] names = [keys.Namespace("job:1"), keys.Namespace("nodes"), keys.Store, keys.MigrationLock, keys.Shared("concurrency:k"), keys.StoreRoute];

        names.Should().OnlyContain(k => k!.StartsWith("orders-app:{", StringComparison.Ordinal) && !k.StartsWith("bellhop:", StringComparison.Ordinal));
        ((string?)keys.Namespace("job:1")).Should().Be("orders-app:{_shared}{billing}:job:1");
    }

    [Fact]
    [Trait("Req", "TECH-68")]
    [Trait("Req", "TECH-58")]
    public void TwoNamespaces_HaveDisjointKeys_EachNamingItsNamespace_AndShareTheHashTagAndTheStoreWideKeys()
    {
        var a = new RedisKeys("bellhop:", "orders");
        var b = new RedisKeys("bellhop:", "billing");
        string[] rests = ["job:1", "queue:default:ready", "scheduled", "nodes", "unique:order-7", "generation"];

        var aKeys = rests.Select(r => a.Namespace(r).ToString()).ToList();
        var bKeys = rests.Select(r => b.Namespace(r).ToString()).ToList();

        aKeys.Should().NotIntersectWith(bKeys);
        aKeys.Should().OnlyContain(k => k.StartsWith("bellhop:{_shared}{orders}:", StringComparison.Ordinal));
        bKeys.Should().OnlyContain(k => k.StartsWith("bellhop:{_shared}{billing}:", StringComparison.Ordinal));
        aKeys.Concat(bKeys).Select(RedisKeys.HashTag).Distinct().Should().Equal("_shared");
        aKeys.Select(k => RedisKeys.NamespaceOf(k).ToString()).Distinct().Should().Equal("orders");
        bKeys.Select(k => RedisKeys.NamespaceOf(k).ToString()).Distinct().Should().Equal("billing");
        (a.Store.ToString(), a.MigrationLock.ToString()).Should().Be((b.Store.ToString(), b.MigrationLock.ToString()), "the layout version is store-wide");
    }

    [Fact]
    [Trait("Req", "TECH-58")]
    public void KeysOfEveryNamespace_AndTheStoreWideKeys_HashToTheSharedTagsSlot()
    {
        string[] rests = ["job:1", "job:99999", "queue:emails:ready", "queue:emails:working:node-7", "leases", "state:3", "tag:vip", "recurring:nightly", "unique:k", "reset"];
        var slot = HashSlots.Slot("{_shared}");
        foreach (var name in new[] { "default", "orders", "billing", "a", "tenant_42" })
        {
            var keys = new RedisKeys("bellhop:", name);
            rests
                .Select(r => HashSlots.Slot(keys.Namespace(r).ToString()))
                .Append(HashSlots.Slot(keys.StoreRoute.ToString()))
                .Distinct()
                .Should().Equal([slot], $"every key of {name} hashes by the shared tag alone");
        }

        var shared = new RedisKeys("x:", "default");
        new[] { shared.Store, shared.MigrationLock, shared.Shared("concurrency:a") }.Select(k => HashSlots.Slot(k.ToString())).Distinct()
            .Should().Equal(slot);
    }

    [Fact]
    [Trait("Req", "TECH-64")]
    [Trait("Req", "TECH-58")]
    public void EveryKeyAndChannelTheStoreComposes_HasTheSharedHashTag_SoAStoreIsOneClusterSlot()
    {
        var names = ComposedNames(new RedisKeys("bellhop:", "orders"));

        names.Should().HaveCountGreaterThan(80, "every key and channel property and method of RedisKeys is read");
        names.Should().OnlyContain(n => RedisKeys.HashTag(n) == "_shared" && HashSlots.Tag(n) == "_shared");
        names.Select(HashSlots.Slot).Distinct().Should().Equal(HashSlots.Slot("{_shared}"));
        names.Select(n => RedisKeys.NamespaceOf(n).ToString()).Distinct().Should().BeEquivalentTo(["orders", ""], "a name is the namespace's or store-wide");
    }

    [Theory]
    [Trait("Req", "TECH-58")]
    [InlineData("bellhop:{_shared}{orders}:job:1", "orders")]
    [InlineData("bellhop:{_shared}{orders}:", "orders")]
    [InlineData("bellhop:{_shared}{tenant_42}:queue:a%7Bb%7D:ready:0", "tenant_42")]
    [InlineData("bellhop:{_shared}:store", "")]
    [InlineData("bellhop:{_shared}:controls", "")]
    [InlineData("plain", "")]
    public void NamespaceOf_IsTheTextOfTheBracesRightAfterTheHashTag_OrEmptyForAStoreWideKey(string key, string namespaceName)
    {
        RedisKeys.NamespaceOf(key).ToString().Should().Be(namespaceName);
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
    [InlineData("bellhop:{_shared}{default}:job:1", "_shared")]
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
    public async Task ScriptCall_WithAKeyOutsideTheSharedHashTagOrNoKey_IsRefusedBeforeAnythingIsSent()
    {
        // No database: a call that got past the check would fail on it, not with the check's message.
        IDatabaseAsync database = null!;

        await FluentActions.Awaiting(() => RedisScripts.MigrateLayout.EvaluateAsync(database, ["p:{_shared}:store", "p:{default}:x"], 1))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The script migrate-layout is called with a key whose hash tag is not the store's {_shared} (p:{default}:x)*");
        await FluentActions.Awaiting(() => RedisScripts.ClaimJob.EvaluateAsync(database, ["p:{_shared}{default}:leases", "p:{_shared}:running", "q:{other}:x"], 1))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The script claim-job is called with a key whose hash tag is not the store's {_shared} (q:{other}:x)*", "a spanning script takes no foreign key either");
        await FluentActions.Awaiting(() => RedisScripts.ReleaseMigrationLock.EvaluateAsync(database, [], 1))
            .Should().ThrowAsync<ArgumentException>().WithMessage("The script release-migration-lock is called with no key*");
        await FluentActions.Awaiting(() => RedisScripts.MigrateLayout.EvaluateAsync(database, ["a{x}:1", "b{y}:2", "a{x}:3"], 1))
            .Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => RedisScripts.MigrateLayout.EvaluateAsync(database, ["a{x}:1", "a{x}:2"], 1))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*(a{x}:1)*", "keys that share a tag other than the store's are in a slot the store did not check");
    }

    [Fact]
    [Trait("Req", "TECH-58")]
    public async Task ScriptCall_MixingANamespaceWithStoreWideKeysOrTwoNamespaces_IsRefusedUnlessTheScriptSpansStoreWideKeys()
    {
        IDatabaseAsync database = null!;

        RedisScripts.MigrateLayout.SpansStoreWideKeys.Should().BeFalse();
        await FluentActions.Awaiting(() => RedisScripts.MigrateLayout.EvaluateAsync(database, ["p:{_shared}:store", "p:{_shared}{default}:x"], 1))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The script migrate-layout is called with a namespace's key (p:{_shared}{default}:x) and a store-wide key (p:{_shared}:store)*");
        await FluentActions.Awaiting(() => RedisScripts.RenewLease.EvaluateAsync(database, ["p:{_shared}{default}:leases", "p:{_shared}:running"], 1))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The script renew-lease is called with a namespace's key*");

        RedisScripts.ClaimJob.SpansStoreWideKeys.Should().BeTrue();
        await FluentActions.Awaiting(() => RedisScripts.ClaimJob.EvaluateAsync(database, ["p:{_shared}{default}:leases", "p:{_shared}:running", "p:{_shared}{billing}:leases"], 1))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The script claim-job is called with keys of two namespaces (p:{_shared}{default}:leases and p:{_shared}{billing}:leases)*");
        await FluentActions.Awaiting(() => RedisScripts.RemoveJobs.EvaluateAsync(database, ["p:{_shared}{default}:jobs", "p:{_shared}{billing}:jobs"], 1))
            .Should().ThrowAsync<ArgumentException>()
            .WithMessage("The script remove-jobs is called with keys of two namespaces*");
    }

    [Fact]
    [Trait("Req", "TECH-58")]
    public void SpanningDeclarations_NameTheScriptsThatMixANamespaceWithStoreWideState()
    {
        RedisScripts.All.Where(s => s.SpansStoreWideKeys).Select(s => s.Name).Should().BeEquivalentTo(
            ["create-jobs", "claim-job", "end-runs", "record-heartbeat", "write-recurring", "decide-occurrences", "recreate-run"]);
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

    // Every name the instance members of RedisKeys compose, each method called with a sample of each parameter.
    private static List<string> ComposedNames(RedisKeys keys)
    {
        var names = new List<string>();
        foreach (var member in typeof(RedisKeys).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            var value = member switch
            {
                PropertyInfo property => property.GetValue(keys),
                MethodInfo { IsSpecialName: false } method => method.Invoke(keys, [.. method.GetParameters().Select(p => Sample(p.ParameterType))]),
                _ => null,
            };
            switch (value)
            {
                case RedisKey key:
                    names.Add(key.ToString());
                    break;
                case RedisKey[] array:
                    names.AddRange(array.Select(k => k.ToString()));
                    break;
                case RedisChannel channel:
                    names.Add(channel.ToString());
                    break;
                case string text:
                    names.Add(text);
                    break;
            }
        }

        return names;
    }

    [Theory]
    [Trait("Req", "TECH-56")]
    [InlineData("billing")]
    [InlineData("team:ops")]
    [InlineData("odd:{tag}%")]
    [InlineData("%3A")]
    [InlineData("index:tag:x")]
    [InlineData("tag")]
    public void TagOfEntry_OfATagIndexEntry_IsTheTagItFilesTheJobUnder(string tag)
    {
        RedisKeys.TagOfEntry(RedisKeys.IndexEntry(Bellhop.Storage.IJobIndex.TagIndex, tag)).Should().Be(tag);
    }

    [Fact]
    [Trait("Req", "TECH-56")]
    public void TagOfEntry_OfAnEntryOfAnyOtherIndex_IsNull_HoweverItsNameOrValueLooksLikeATag()
    {
        string[] entries =
        [
            RedisKeys.IndexEntry(Bellhop.Storage.IJobIndex.CorrelationIdIndex, "tag"),
            RedisKeys.IndexEntry("tags", "billing"),
            RedisKeys.IndexEntry("Tag", "billing"),
            RedisKeys.IndexEntry("tag:x", "billing"),
            RedisKeys.IndexEntry("x", "index:tag:billing"),
            RedisKeys.QueueJobsEntry("index:tag:billing"),
            RedisKeys.NameJobsEntry("tag"),
            "jobs",
            "index:tag",
        ];

        entries.Select(RedisKeys.TagOfEntry).Should().AllSatisfy(tag => tag.Should().BeNull(), "only an entry of the index 'tag' names a tag");
    }

    private static object Sample(Type type) =>
        type == typeof(string) ? "mail"
        : type == typeof(int) ? 3
        : type == typeof(JobId) ? new JobId("0000000000000000001")
        : type.IsEnum ? Enum.GetValues(type).GetValue(0)!
        : throw new NotSupportedException($"RedisKeys takes a {type}; give the test a sample of it.");

    private static RedisJobStore CreateStore(string? prefix) =>
        new(new RedisConnection("127.0.0.1:1"), new RedisStoreOptions { KeyPrefix = prefix! }, new FakeTimeProvider(), NullLoggerFactory.Instance);
}
