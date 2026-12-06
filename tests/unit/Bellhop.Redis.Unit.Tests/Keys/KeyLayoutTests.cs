using System.Reflection;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Keys;

/// <summary>
/// The key-layout document, docs/redis-key-layout.md: it carries the layout version the store expects, lays out every
/// structure of the data model with its type and score, and the layout check that every Redis test runs reads it right.
/// </summary>
public sealed class KeyLayoutTests
{
    private static KeyLayout Layout => KeyLayout.Document;

    private static readonly object[] _alertLogs = ["dead-letters", "failures:3", "misses", "starts"];

    [Fact]
    [Trait("Req", "TECH-56")]
    public void Document_CarriesTheLayoutVersionTheStoreExpects()
    {
        Layout.Version.Should().Be(LayoutMigrations.ExpectedVersion);
        RedisJobStore.MigrationScript.Should().StartWith("docs/redis-key-layout.md").And.Contain("Migrating by hand");
        File.ReadAllText(RepositoryFiles.KeyLayoutDocument).Should().Contain("## Migrating by hand")
            .And.Contain($"| {LayoutMigrations.ExpectedVersion} |", "the document gives the command of every layout version");
    }

    [Theory]
    [Trait("Req", "TECH-56")]
    [InlineData("<prefix>{_shared}{<namespace>}:job:<id>", "hash", "one job")]
    [InlineData("<prefix>{_shared}{<namespace>}:queue:<queue>:ready:<priority>", "list", "in the order they entered Enqueued")]
    [InlineData("<prefix>{_shared}{<namespace>}:queue:<queue>:priorities", "sorted set", "score: minus the priority")]
    [InlineData("<prefix>{_shared}{<namespace>}:queue:<queue>:working:<node>", "list", "claimed")]
    [InlineData("<prefix>{_shared}{<namespace>}:scheduled", "sorted set", "score: the job's due time")]
    [InlineData("<prefix>{_shared}{<namespace>}:retry", "sorted set", "score: the time of the job's next attempt")]
    [InlineData("<prefix>{_shared}{<namespace>}:leases", "sorted set", "score: the deadline of the job's lease")]
    [InlineData("<prefix>{_shared}{<namespace>}:state:<state>", "sorted set", "score: the job's sequence number")]
    [InlineData("<prefix>{_shared}{<namespace>}:jobs", "sorted set", "score: the job's sequence number")]
    [InlineData("<prefix>{_shared}{<namespace>}:queues", "set", "queues jobs of the namespace were created in")]
    [InlineData("<prefix>{_shared}{<namespace>}:runs:<outcome>", "sorted set", "score: the time the run ended")]
    [InlineData("<prefix>{_shared}{<namespace>}:queue:<queue>:jobs", "sorted set", "score: the job's sequence number")]
    [InlineData("<prefix>{_shared}{<namespace>}:name:<name>:jobs", "sorted set", "score: the job's sequence number")]
    [InlineData("<prefix>{_shared}{<namespace>}:index:<index>:<value>", "sorted set", "a job's tags under the index `tag`")]
    [InlineData("<prefix>{_shared}{<namespace>}:sequence", "string", "taken only by INCR")]
    [InlineData("<prefix>{_shared}{<namespace>}:job:<id>:history", "list", "transitions")]
    [InlineData("<prefix>{_shared}{<namespace>}:job:<id>:entries", "set", "never expires")]
    [InlineData("<prefix>{_shared}{<namespace>}:job:<id>:log", "list", "captured log")]
    [InlineData("<prefix>{_shared}{<namespace>}:job:<id>:result", "hash", "result")]
    [InlineData("<prefix>{_shared}{<namespace>}:job:<id>:children", "sorted set", "score: the child's sequence number")]
    [InlineData("<prefix>{_shared}{<namespace>}:finished:<state>", "sorted set", "score: the time the job entered the state")]
    [InlineData("<prefix>{_shared}{<namespace>}:enqueued", "sorted set", "score: the time the job last entered Enqueued")]
    [InlineData("<prefix>{_shared}:processing", "hash", "maintenance")]
    [InlineData("<prefix>{_shared}:running", "hash", "processing, in every namespace")]
    [InlineData("<prefix>{_shared}:throttles", "hash", "rate limit")]
    [InlineData("<prefix>{_shared}:starts:<key>", "sorted set", "score: the time of the claim")]
    [InlineData("<prefix>{_shared}{<namespace>}:recurring:<name>", "hash", "definition")]
    [InlineData("<prefix>{_shared}{<namespace>}:recurring", "sorted set", "score: the job's NextRunAt")]
    [InlineData("<prefix>{_shared}{<namespace>}:nodes", "sorted set", "score: the node's last heartbeat")]
    [InlineData("<prefix>{_shared}{<namespace>}:unique:<key>", "string", "written only with SET NX PX")]
    [InlineData("<prefix>{_shared}{<namespace>}:generation", "hash", "`marker`")]
    [InlineData("<prefix>{_shared}{<namespace>}:reset", "hash", "unacknowledged-reset record")]
    [InlineData("<prefix>{_shared}:store", "hash", "the layout version")]
    [InlineData("<prefix>{_shared}:migration-lock", "string", "SET NX PX 30000")]
    [InlineData("<prefix>{_shared}:concurrency:<key>", "string", "changed only inside scripts")]
    [InlineData("<prefix>{_shared}{<namespace>}:api-keys", "hash", "field a key's hash")]
    [InlineData("<prefix>{_shared}{<namespace>}:api-key-names", "hash", "value its key hash")]
    [InlineData("<prefix>{_shared}{<namespace>}:api-keys:expiring", "sorted set", "score: the expiry")]
    [InlineData("<prefix>{_shared}{<namespace>}:node-samples", "hash", "field a sample's name")]
    [InlineData("<prefix>{_shared}{<namespace>}:node-samples:by-time", "sorted set", "score: when each was taken")]
    [InlineData("<prefix>{_shared}{<namespace>}:launch-sequence", "string", "changed only by INCR in the record-launch script")]
    [InlineData("<prefix>{_shared}{<namespace>}:launches", "sorted set", "score: the launch's id")]
    [InlineData("<prefix>{_shared}{<namespace>}:tag-sequence", "string", "changed only by INCR in the scripts that enter a tag")]
    [InlineData("<prefix>{_shared}{<namespace>}:tags", "sorted set", "score: the number the tag counter gave it")]
    public void Document_LaysOutEveryStructureOfTheDataModel_WithItsTypeAndScore(string pattern, string type, string holds)
    {
        var row = Layout.Patterns.Should().ContainSingle(p => p.Pattern == pattern).Subject;

        row.Type.Should().Be(type);
        row.Holds.Should().Contain(holds);
    }

    [Fact]
    [Trait("Req", "TECH-56")]
    [Trait("Req", "TECH-58")]
    public void EveryPattern_HasTheSharedHashTagAfterThePrefix_ThenTheNamespaceOrNothing_AndOnlyThoseBraces()
    {
        Layout.Patterns.Should().OnlyContain(p =>
            (p.Pattern.StartsWith("<prefix>{_shared}{<namespace>}:", StringComparison.Ordinal)
                && p.Pattern.Count(c => c == '{') == 2 && p.Pattern.Count(c => c == '}') == 2)
            || (p.Pattern.StartsWith("<prefix>{_shared}:", StringComparison.Ordinal)
                && p.Pattern.Count(c => c == '{') == 1 && p.Pattern.Count(c => c == '}') == 1));
        Layout.Patterns.Select(p => p.Pattern).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    [Trait("Req", "TECH-56")]
    [Trait("Req", "TECH-68")]
    public void KeysTheStoreComposes_MatchTheirRows()
    {
        var keys = new RedisKeys("orders:", "billing");

        Layout.Match(keys.Store.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}:store");
        Layout.Match(keys.MigrationLock.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}:migration-lock");
        Layout.Match(keys.Namespace("job:42").ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:job:<id>");
        Layout.Match(keys.Namespace("queue:emails:working:node-1").ToString(), "orders:").Select(p => p.Pattern)
            .Should().Equal("<prefix>{_shared}{<namespace>}:queue:<queue>:working:<node>");
        Layout.Match(keys.Shared("concurrency:imports").ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}:concurrency:<key>");
        Layout.Match(keys.ApiKeys.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:api-keys");
        Layout.Match(keys.ApiKeyNames.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:api-key-names");
        Layout.Match(keys.ExpiringApiKeys.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:api-keys:expiring");
        Layout.Match(keys.NodeSamples.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:node-samples");
        Layout.Match(keys.NodeSampleTimes.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:node-samples:by-time");
        Layout.Match(keys.LaunchSequence.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:launch-sequence");
        Layout.Match(keys.Launches.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:launches");
        Layout.Match(keys.TagSequence.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:tag-sequence");
        Layout.Match(keys.Tags.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:tags");
        Layout.Match(keys.HeldConcurrencyKeys.ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}:concurrency-keys");
        Layout.Match(keys.ConcurrencyHolders("imports").ToString(), "orders:").Select(p => p.Pattern)
            .Should().Equal("<prefix>{_shared}{<namespace>}:concurrency:<key>:holders");
        Layout.Match(keys.ConcurrencyWaiting("a:b").ToString(), "orders:").Select(p => p.Pattern)
            .Should().Equal("<prefix>{_shared}{<namespace>}:concurrency:<key>:waiting");
        Layout.Match(keys.RateWaiting("imports").ToString(), "orders:").Select(p => p.Pattern).Should().Equal("<prefix>{_shared}{<namespace>}:rate:<key>:waiting");
        Layout.Match(keys.OccurrenceIds("nightly").ToString(), "orders:").Select(p => p.Pattern)
            .Should().Equal("<prefix>{_shared}{<namespace>}:recurring:<name>:occurrence-ids");
        Layout.Match(keys.NodeSamplesOf("node:1").ToString(), "orders:").Select(p => p.Pattern)
            .Should().Equal("<prefix>{_shared}{<namespace>}:node-samples:node:<node>");
        Layout.Match(keys.Children("0000000000000000042").ToString(), "orders:").Select(p => p.Pattern)
            .Should().Equal("<prefix>{_shared}{<namespace>}:job:<id>:children");
    }

    /// <summary>
    /// Every key <see cref="RedisKeys"/> composes, each property and each method called with a sample of every value its
    /// parameters take, matches exactly one row; only <see cref="RedisKeys.StoreRoute"/>, the namespace's prefix alone,
    /// which is never written, has none.
    /// </summary>
    [Fact]
    [Trait("Req", "TECH-56")]
    [Trait("Req", "TECH-68")]
    public void EveryKeyRedisKeysComposes_MatchesOneRow()
    {
        var keys = new RedisKeys("orders:", "billing");
        var composed = new List<(string Member, string Key)>();
        foreach (var property in typeof(RedisKeys).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.PropertyType == typeof(RedisKey) && property.Name != nameof(RedisKeys.StoreRoute))
            {
                composed.Add((property.Name, ((RedisKey)property.GetValue(keys)!).ToString()));
            }
            else if (property.PropertyType == typeof(RedisKey[]))
            {
                composed.AddRange(((RedisKey[])property.GetValue(keys)!).Select(k => (property.Name, k.ToString())));
            }
        }

        // Namespace and Shared put any rest under the prefixes: the keys above are made with them.
        foreach (var method in typeof(RedisKeys).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => !m.IsSpecialName && m.ReturnType == typeof(RedisKey) && m.Name is not (nameof(RedisKeys.Namespace) or nameof(RedisKeys.Shared))))
        {
            IEnumerable<object[]> calls = [[]];
            foreach (var parameter in method.GetParameters())
            {
                var type = parameter.ParameterType;

                // Ids and alert logs go into the key as they are, so they take only the values the store gives them; any
                // other name is escaped, so it takes one with the separators too.
                object[] samples = type.IsEnum ? [.. Enum.GetValues(type).Cast<object>()]
                    : type == typeof(JobId) ? [new JobId("0000000000000000042")]
                    : type == typeof(string) && parameter.Name == "id" ? ["0000000000000000042"]
                    : type == typeof(string) && parameter.Name == "log" ? method.Name == nameof(RedisKeys.AlertMarks) ? [.. _alertLogs, "nodes"] : _alertLogs
                    : type == typeof(string) ? ["0000000000000000042", "a:b{c}"]
                    : type == typeof(int) ? [0, -7]
                    : throw new InvalidOperationException($"{method.Name} takes a {type}, which the test has no sample of.");
                calls = [.. calls.SelectMany(call => samples.Select(sample => (object[])[.. call, sample]))];
            }

            composed.AddRange(calls.Select(call => (method.Name, ((RedisKey)method.Invoke(keys, call)!).ToString())));
        }

        composed.Should().HaveCountGreaterThan(80, "RedisKeys composes the store's keys");
        composed.Where(c => Layout.Match(c.Key, "orders:").Count != 1).Should().BeEmpty("every key the store composes has exactly one row");
    }

    [Theory]
    [Trait("Req", "TECH-56")]
    [Trait("Req", "TECH-68")]
    [InlineData("p:{_shared}{default}:job:1", "hash", null)]
    [InlineData("p:{_shared}{default}:nodes", "zset", null)]
    [InlineData("p:{_shared}:store", "hash", null)]
    [InlineData("p:{_shared}{default}:job:1", "string", "is a string, but docs/redis-key-layout.md gives hash")]
    [InlineData("p:{_shared}{default}:jobs:1", "hash", "matches no pattern")]
    [InlineData("p:{_shared}{default}:jobs", "hash", "is a hash, but docs/redis-key-layout.md gives sorted set")]
    [InlineData("p:{_shared}{Default}:job:1", "hash", "matches no pattern")]
    [InlineData("p:{_other}:store", "hash", "matches no pattern")]
    [InlineData("q:{_shared}{default}:job:1", "hash", "matches no pattern")]
    [InlineData("p:{_shared}{default}:job:", "hash", "matches no pattern")]
    [InlineData("p:{_shared}{default}:job:{x}", "hash", "matches no pattern")]
    [InlineData("p:{_shared}{default}:queue:a:working:b:ready", "list", "matches no pattern")]
    [InlineData("p:{_shared}{default}:queue:a%3Aworking%3Ab:ready:0", "list", null)]
    [InlineData("p:{_shared}{default}:queue:a:ready", "list", "matches no pattern")]
    [InlineData("p:{_shared}{default}:store", "hash", "matches no pattern")]
    [InlineData("p:{default}:job:1", "hash", "matches no pattern")]
    [InlineData("p:{_shared}:job:1", "hash", "matches no pattern")]
    public void LayoutCheck_AcceptsADocumentedKeyOfItsType_AndRefusesEveryOther(string key, string type, string? problem)
    {
        var violations = Layout.Violations([(key, type)], "p:");

        if (problem is null)
        {
            violations.Should().BeEmpty();
        }
        else
        {
            violations.Should().ContainSingle().Which.Should().StartWith($"TECH-56: the key {key} ").And.Contain(problem);
        }
    }

    [Fact]
    [Trait("Req", "TECH-56")]
    public void DocumentWithoutTheTableOrTheVersion_IsRefused()
    {
        FluentActions.Invoking(() => KeyLayout.Parse("**Layout version 1**\n\nno table")).Should().Throw<InvalidDataException>().WithMessage("*no table*");
        FluentActions.Invoking(() => KeyLayout.Parse("| Pattern | Type | Score or value | Written by |\n|---|---|---|---|\n| `a` | hash | x | y |"))
            .Should().Throw<InvalidDataException>().WithMessage("*Layout version*");
        KeyLayout.Parse("**Layout version 3**\n\n| Pattern | Type | Score or value | Written by |\n|---|---|---|---|\n| `<prefix>{_shared}:a` | set | x | y |\n\nafter")
            .Patterns.Should().ContainSingle().Which.RedisType.Should().Be("set");
    }
}
