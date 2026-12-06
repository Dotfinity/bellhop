using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Dashboard;

/// <summary>
/// The dashboard API keys as docs/redis-key-layout.md lays them out: a record under its key hash, with the calling node's
/// times in whole microseconds, the dashboard percent-encoded and the creator last; a name held once; and a sorted set of the Active keys that expire,
/// which the expiry pass reads instead of every key. A lookup is one HGET and the list one HGETALL, with no TIME.
/// </summary>
public sealed class ApiKeyRecordTests(RedisServer server) : RedisTest(server)
{
    // A creation time finer than a microsecond: the store keeps it to the microsecond.
    private static readonly DateTimeOffset _createdAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(2)).AddTicks(1_234_567);

    [Fact]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "TECH-56")]
    public async Task CreatedKey_IsTheDocumentedRecordUnderItsHash_WithTheCallersTimesInWholeMicroseconds_TheDashboardEncoded_AndTheCreatorLast()
    {
        var store = Scope.CreateStore();
        var expiresAt = _createdAt.AddDays(90);

        (await store.CreateApiKeyAsync(Key("ci", 1, expiresAt, createdBy: "basic:ops", dashboard: "/ops:eu/50%"), Ct)).Should().BeTrue();

        var admin = Server.AdminDatabase;
        var created = Microseconds(_createdAt);
        var expires = Microseconds(expiresAt);
        ((string?)await admin.HashGetAsync(store.Keys.ApiKeys, Hash(1))).Should().Be($"0:1:{created}:{expires}:ci:%2Fops%3Aeu%2F50%25:basic:ops");
        ((string?)await admin.HashGetAsync(store.Keys.ApiKeyNames, "ci")).Should().Be(Hash(1));
        (await admin.SortedSetScoreAsync(store.Keys.ExpiringApiKeys, Hash(1))).Should().Be(expires);

        var found = (await store.FindApiKeyAsync(Hash(1), Ct))!;
        found.CreatedAt.Should().Be(_createdAt.AddTicks(-7), "a part finer than a microsecond is dropped");
        found.CreatedAt.Offset.Should().Be(TimeSpan.Zero);
        found.ExpiresAt.Should().Be(expiresAt.AddTicks(-7));
        found.CreatedBy.Should().Be("basic:ops", "the creator is the rest of the record, colons included");
        found.Dashboard.Should().Be("/ops:eu/50%", "the dashboard is decoded exactly as it was given");
        (found.Name, found.Scope, found.State).Should().Be(("ci", ApiKeyScope.Operate, ApiKeyState.Active));
    }

    [Fact]
    [Trait("Req", "REQ-339")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "TECH-56")]
    public async Task ExpiryPass_ReadsOnlyTheActiveKeysThatExpire_UpToTheGivenTime_AndTakesTheMarkedOnesOut()
    {
        var store = Scope.CreateStore();
        var now = _createdAt.AddDays(2);
        for (var i = 1; i <= 3; i++)
        {
            (await store.CreateApiKeyAsync(Key($"forever-{i}", i, expiresAt: null), Ct)).Should().BeTrue();
        }

        (await store.CreateApiKeyAsync(Key("revoked", 4, _createdAt.AddDays(1)), Ct)).Should().BeTrue();
        (await store.CreateApiKeyAsync(Key("due", 5, now), Ct)).Should().BeTrue();
        (await store.CreateApiKeyAsync(Key("later", 6, now.AddTicks(10)), Ct)).Should().BeTrue();
        (await store.RevokeApiKeyAsync("revoked", Ct)).Should().Be(ApiKeyRevocationOutcome.Revoked);
        (await Server.AdminDatabase.SortedSetRangeByRankAsync(store.Keys.ExpiringApiKeys)).Select(m => (string?)m)
            .Should().BeEquivalentTo([Hash(5), Hash(6)], "only the Active keys that expire are in the set");

        var marked = 0;
        var lines = await CallRecording.RecordAsync(Scope, async () => marked = await store.ExpireApiKeysAsync(now, Ct));

        marked.Should().Be(1);
        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().Equal(["expire-api-keys"]);
        var ran = lines.Where(l => l.Line.IsLua).Select(l => l.Line).ToList();
        ran.Should().ContainSingle(l => l.Command == "ZRANGEBYSCORE").Which.Arguments[1].Should().Be(store.Keys.ExpiringApiKeys.ToString());
        ran.Where(l => l.Command == "HGET").Select(l => l.Arguments[2]).Should().Equal([Hash(5)], "only the due key's record is read");
        (await Server.AdminDatabase.SortedSetRangeByRankAsync(store.Keys.ExpiringApiKeys)).Select(m => (string?)m)
            .Should().Equal([Hash(6)], "the marked key leaves the set; a key a microsecond later waits");
        (await store.GetApiKeysAsync(Ct)).Select(k => (k.Name, k.State)).Should().Equal(
            ("due", ApiKeyState.Expired), ("forever-1", ApiKeyState.Active), ("forever-2", ApiKeyState.Active),
            ("forever-3", ApiKeyState.Active), ("later", ApiKeyState.Active), ("revoked", ApiKeyState.Revoked));
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "TECH-59")]
    public async Task Lookup_IsOneHget_AndTheList_OneHgetall_WithNoTimeAndNoScript()
    {
        var store = Scope.CreateStore();
        (await store.CreateApiKeyAsync(Key("ci", 1, expiresAt: null), Ct)).Should().BeTrue();

        var lookup = CallRecording.Sent(await CallRecording.RecordAsync(Scope, () => store.FindApiKeyAsync(Hash(1), Ct)));
        var list = CallRecording.Sent(await CallRecording.RecordAsync(Scope, () => store.GetApiKeysAsync(Ct)));

        lookup.Select(l => l.Command).Should().Equal(["HGET"]);
        lookup[0].Arguments.Skip(1).Should().Equal(store.Keys.ApiKeys.ToString(), Hash(1));
        list.Select(l => l.Command).Should().Equal(["HGETALL"]);
        list[0].Arguments[1].Should().Be(store.Keys.ApiKeys.ToString());
    }

    private static NewApiKey Key(string name, int hash, DateTimeOffset? expiresAt, string createdBy = "operator", string dashboard = "/jobs") => new()
    {
        Name = name,
        Scope = ApiKeyScope.Operate,
        KeyHash = Hash(hash),
        CreatedBy = createdBy,
        Dashboard = dashboard,
        CreatedAt = _createdAt,
        ExpiresAt = expiresAt,
    };

    private static string Hash(int n) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(n.ToString(CultureInfo.InvariantCulture))));

    private static long Microseconds(DateTimeOffset time) => (time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerMicrosecond;
}
