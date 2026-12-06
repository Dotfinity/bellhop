using System.Globalization;
using System.Text;
using Bellhop.Redis.Scripts;
using Bellhop.Redis.Server;

namespace Bellhop.Redis.Tests.Scripts;

/// <summary>
/// The command checks every Redis test runs after it (<see cref="RecordingChecks"/>), proved on canned MONITOR
/// recordings: a recording of a store that keeps every rule passes, and each broken rule fails with the item it breaks.
/// </summary>
public sealed class CommandRecordingChecksTests
{
    private const string _prefix = "p:";
    private const string _store = "10.0.0.1:5001";
    private const string _other = "10.0.0.2:5002";
    private const string _token = "token-1";
    private const string _storeHash = _prefix + "{_shared}:store";
    private const string _lock = _prefix + "{_shared}:migration-lock";

    /// <summary>A server time in microseconds, as MONITOR stamps lines.</summary>
    private const long _t = 1_796_193_056_000_000;

    private static readonly string _now = Time(_t + 5999);

    private static RecordingRules Rules => RecordingRules.ForStore(_prefix);

    private static string MigrateSha => RedisScripts.MigrateLayout.Sha1;

    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-58")]
    [Trait("Req", "TECH-59")]
    [Trait("Req", "TECH-61")]
    public void RecordingOfAStoreKeepingEveryRule_Passes()
    {
        Check(Migration()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-61")]
    public void EvalOfTheSource_RightAfterAnEvalshaOfTheSameScriptAndArguments_Passes()
    {
        var lines = Migration();
        var evalsha = lines.FindIndex(l => l.Command == "EVALSHA");
        var call = lines[evalsha];
        lines.Insert(evalsha + 1, MonitorLine.Of(call.Microseconds + 1, _store, ["EVAL", RedisScripts.MigrateLayout.Source, .. call.Arguments.Skip(2)]));

        Check(lines).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-59")]
    [Trait("Req", "TECH-61")]
    public void StoreCallsInterleavedOnOneConnection_EachWithItsOwnTimeAndItsOwnNoscriptReload_Pass()
    {
        // Call a reads TIME, call b reads TIME, then each runs its script, and the server answers both with NOSCRIPT.
        var (a, b) = (Time(_t + 1000), Time(_t + 900_000));
        var release = RedisScripts.ReleaseMigrationLock;
        List<MonitorLine> lines =
        [
            MonitorLine.Of(_t, _store, "CLIENT", "SETNAME", "store-1"),
            MonitorLine.Of(_t + 1001, _store, "TIME"),
            MonitorLine.Of(_t + 900_001, _store, "TIME"),
            MonitorLine.Of(_t + 950_000, _store, "EVALSHA", release.Sha1, "1", _lock, a, "token-a"),
            MonitorLine.Of(_t + 950_100, _store, "EVALSHA", release.Sha1, "1", _lock, b, "token-b"),
            MonitorLine.Of(_t + 950_200, _store, "EVAL", release.Source, "1", _lock, a, "token-a"),
            MonitorLine.Of(_t + 950_201, "lua", "GET", _lock),
            MonitorLine.Of(_t + 950_300, _store, "EVAL", release.Source, "1", _lock, b, "token-b"),
            MonitorLine.Of(_t + 950_301, "lua", "GET", _lock),
        ];

        Check(lines).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-59")]
    public void ScriptCallAfterAServerStall_WithinTheSlack_Passes()
    {
        var lines = Migration();
        var evalsha = lines.FindIndex(l => l.Command == "EVALSHA");
        lines[evalsha] = lines[evalsha] with { Microseconds = _t + 6000 + RecordingChecks.TimeSlackMicroseconds - 1 };

        Check(lines).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-59")]
    public void ScriptLineStampedBeforeTheTimeReplyItCarries_WithinTheSlack_Passes()
    {
        // MONITOR can stamp a script line a few milliseconds before the TIME reply the call read.
        var lines = Migration();
        var evalsha = lines.FindIndex(l => l.Command == "EVALSHA");
        lines[evalsha] = MonitorLine.Of(lines[evalsha].Microseconds, _store, "EVALSHA", MigrateSha, "2", _storeHash, _lock, Time(lines[evalsha].Microseconds + 44_000), _token, "0", "1");

        Check(lines).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-58")]
    [InlineData("default", true, true)]
    [InlineData("default", false, false)]
    [InlineData("billing", true, true)]
    public void ScriptWithKeysOfANamespaceAndStoreWideKeys_PassesOnlyWhenDeclaredToSpanThem(string namespaceName, bool declared, bool passes)
    {
        var lines = Migration();
        var evalsha = lines.FindIndex(l => l.Command == "EVALSHA");
        var spanning = _prefix + "{_shared}{" + namespaceName + "}:job:1";
        lines[evalsha] = MonitorLine.Of(lines[evalsha].Microseconds, _store, "EVALSHA", MigrateSha, "3", _storeHash, _lock, spanning, _now, _token, "0", "1");
        var rules = declared ? Rules with { SpanningScripts = new HashSet<string>(StringComparer.Ordinal) { MigrateSha } } : Rules;

        var violations = RecordingChecks.Violations(lines, n => n.StartsWith("store-", StringComparison.Ordinal), rules);

        if (passes)
        {
            violations.Should().BeEmpty("a spanning script may touch one namespace's keys and store-wide ones");
        }
        else
        {
            violations.Should().ContainSingle().Which.Should().StartWith("TECH-58: the script's KEYS mix a namespace's keys with store-wide keys");
        }
    }

    [Fact]
    [Trait("Req", "TECH-58")]
    public void SpanningScript_WithKeysOfTwoNamespaces_Fails()
    {
        var lines = Migration();
        var evalsha = lines.FindIndex(l => l.Command == "EVALSHA");
        lines[evalsha] = MonitorLine.Of(
            lines[evalsha].Microseconds, _store, "EVALSHA", MigrateSha, "4", _storeHash, _lock, _prefix + "{_shared}{default}:job:1", _prefix + "{_shared}{billing}:job:2", _now, _token, "0", "1");
        var rules = Rules with { SpanningScripts = new HashSet<string>(StringComparer.Ordinal) { MigrateSha } };

        RecordingChecks.Violations(lines, n => n.StartsWith("store-", StringComparison.Ordinal), rules)
            .Should().ContainSingle().Which.Should().StartWith("TECH-58: the script's KEYS hold the keys of two namespaces");
    }

    [Theory]
    [Trait("Req", "TECH-59")]
    [InlineData(true)]
    [InlineData(false)]
    public void ArgvOneAheadOfTheTime_PassesOnlyByAnOffsetTheTestsStoresUsed(bool used)
    {
        const long Offset = 3_600_000_000;
        var lines = Migration();
        var evalsha = lines.FindIndex(l => l.Command == "EVALSHA");
        lines[evalsha] = MonitorLine.Of(lines[evalsha].Microseconds, _store, "EVALSHA", MigrateSha, "2", _storeHash, _lock, Time(_t + 5999 + Offset), _token, "0", "1");
        var rules = RecordingRules.ForStore(_prefix, used ? [0, Offset] : [0, Offset + 1_000_000]);

        var violations = RecordingChecks.Violations(lines, n => n.StartsWith("store-", StringComparison.Ordinal), rules);

        if (used)
        {
            violations.Should().BeEmpty("ARGV[1] is the TIME reply plus the offset the stores added");
        }
        else
        {
            violations.Should().ContainSingle().Which.Should().StartWith("TECH-59: ARGV[1] is");
        }
    }

    [Fact]
    [Trait("Req", "TECH-61")]
    public void SecondEvalOfTheSameCall_AfterOneEvalsha_Fails()
    {
        var lines = Migration();
        var evalsha = lines.FindIndex(l => l.Command == "EVALSHA");
        var eval = MonitorLine.Of(lines[evalsha].Microseconds + 1, _store, ["EVAL", RedisScripts.MigrateLayout.Source, .. lines[evalsha].Arguments.Skip(2)]);
        lines.InsertRange(evalsha + 1, [eval, eval with { Microseconds = eval.Microseconds + 1 }]);

        Check(lines).Should().ContainSingle(v => v.StartsWith("TECH-61: EVAL sends", StringComparison.Ordinal), "one EVALSHA answers one EVAL");
    }

    [Theory]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-55")]
    [InlineData(true)]
    [InlineData(false)]
    public void SelectAndCommandsOnAnotherDatabase_AreTheApplicationsOnAMultiplexerTheStoreBorrows_AndTheStoresOnItsOwn(bool borrowed)
    {
        var lines = Migration();
        lines[1] = MonitorLine.Of(2, _store, "CLIENT", "SETNAME", borrowed ? "store-1" + RecordingRules.ApplicationSuffix : "store-1");
        lines.InsertRange(2,
        [
            MonitorLine.Of(3, _store, "SELECT", "3"),
            MonitorLine.Of(4, _store, "GET", "the-applications-key").OnDatabase(3),
            MonitorLine.Of(5, _store, "SELECT", "0").OnDatabase(3),
        ]);

        var violations = Check(lines);

        if (borrowed)
        {
            violations.Should().BeEmpty("the client library switches the shared connection's database around the store's commands");
        }
        else
        {
            violations.Should().Contain(v => v.StartsWith("TECH-55: the store never uses SELECT", StringComparison.Ordinal))
                .And.Contain(v => v.StartsWith("TECH-54: the command ran on database 3", StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    public void StoresCommandBreakingARule_OnAMultiplexerItBorrows_StillFails()
    {
        var lines = Migration();
        lines[1] = MonitorLine.Of(2, _store, "CLIENT", "SETNAME", "store-1" + RecordingRules.ApplicationSuffix);
        lines.Add(MonitorLine.Of(_t + 9000, _store, "KEYS", _prefix + "*"));

        Check(lines).Should().ContainSingle().Which.Should().StartWith("TECH-55: the store never uses KEYS");
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-55")]
    public void CommandsOfOtherClients_AreNotTheStores()
    {
        var lines = Migration();
        lines.AddRange(
        [
            MonitorLine.Of(100, _other, "CLIENT", "SETNAME", "admin"),
            MonitorLine.Of(101, _other, "KEYS", "*"),
            MonitorLine.Of(102, _other, "SCRIPT", "FLUSH"),
            MonitorLine.Of(103, _other, "SET", "x", "1").OnDatabase(1),
        ]);

        Check(lines).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-55")]
    [Trait("Req", "TECH-56")]
    [Trait("Req", "TECH-58")]
    [Trait("Req", "TECH-59")]
    [Trait("Req", "TECH-61")]
    [Trait("Req", "TECH-68")]
    [MemberData(nameof(BrokenRules))]
    public void RecordingThatBreaksARule_Fails_NamingTheItem(string broken, string expected)
    {
        var lines = Broken(broken);

        Check(lines).Should().Contain(v => v.StartsWith(expected, StringComparison.Ordinal), broken);
    }

    public static TheoryData<string, string> BrokenRules => new()
    {
        { "KEYS", "TECH-55: the store never uses KEYS" },
        { "XADD", "TECH-55: the store never uses XADD" },
        { "XREADGROUP", "TECH-55: the store never uses XREADGROUP" },
        { "HEXPIRE", "TECH-55: the store never uses HEXPIRE" },
        { "HPERSIST", "TECH-55: the store never uses HPERSIST" },
        { "FUNCTION LOAD", "TECH-55: the store never uses FUNCTION" },
        { "FCALL", "TECH-55: the store never uses FCALL" },
        { "CLIENT TRACKING", "TECH-55: the store never uses CLIENT TRACKING" },
        { "ZRANGEBYLEX", "TECH-55: the store never uses ZRANGEBYLEX" },
        { "SELECT", "TECH-55: the store never uses SELECT" },
        { "WAIT", "TECH-55: the store never uses WAIT" },
        { "MSET", "TECH-55: the store never uses MSET" },
        { "PSUBSCRIBE", "TECH-55: the store never uses PSUBSCRIBE" },
        { "SUBSCRIBE to keyspace events", "TECH-55: the store never subscribes to keyspace notifications" },
        { "CONFIG SET notify-keyspace-events", "TECH-55: the store never changes notify-keyspace-events" },
        { "FLUSHALL", "TECH-54: FLUSHALL is not in the store's command baseline" },
        { "SCRIPT LOAD", "TECH-61: the store loads a script only by EVAL" },
        { "SET without PX", "TECH-54: SET is sent only with NX and PX" },
        { "SET with EX", "TECH-54: SET is sent only with NX and PX" },
        { "SET without NX", "TECH-54: SET is sent only with NX and PX" },
        { "a command on database 1", "TECH-54: the command ran on database 1" },
        { "a key outside the prefix", "TECH-68: the key other:x does not start with the store's prefix" },
        { "a unique key written by HSET", "TECH-56: the unique key p:{_shared}{default}:unique:order-7 is written by HSET" },
        { "a unique key written by INCR", "TECH-56: the unique key p:{_shared}{default}:unique:order-7 is written by INCR" },
        { "a concurrency counter changed outside a script", "TECH-56: the concurrency counter p:{_shared}:concurrency:k is changed by INCR outside a script" },
        { "EVALSHA between MULTI and EXEC", "TECH-54: a script ran between MULTI and EXEC" },
        { "no TIME before the script", "TECH-59: no TIME was sent on the connection before the script call" },
        { "a TIME on another connection only", "TECH-59: no TIME was sent on the connection before the script call" },
        { "a TIME on the address's earlier connection only", "TECH-59: no TIME was sent on the connection before the script call" },
        { "ARGV[1] older than the TIME", "TECH-59: ARGV[1] is" },
        { "ARGV[1] after every TIME", "TECH-59: ARGV[1] is" },
        { "ARGV[1] later than the call beyond the slack", "TECH-59: ARGV[1] is" },
        { "ARGV[1] not an integer", "TECH-59: ARGV[1] is \"1.79e15\"" },
        { "TIME in a script", "TECH-59: a script never reads TIME" },
        { "a script touching an undeclared key", "TECH-58: the script touched p:{_shared}:other" },
        { "a script moving to an undeclared list", "TECH-58: the script touched p:{_shared}:elsewhere" },
        { "KEYS of two hash tags", "TECH-58: the script's KEYS have different hash tags" },
        { "a script with no KEYS", "TECH-58: a script is called with no KEYS" },
        { "a script command after no script call", "TECH-58: a script command follows no EVAL or EVALSHA" },
        { "a Streams command in a script", "TECH-55: the store never uses XADD, in a script or out of one" },
        { "EVAL in a script", "TECH-54: a script runs only data commands of the baseline, not EVAL" },
        { "SET without NX in a script", "TECH-54: SET is sent only with NX and PX" },
        { "EVAL with no EVALSHA before it", "TECH-61: EVAL sends a script's source only after an EVALSHA" },
        { "EVAL after an EVALSHA of other arguments", "TECH-61: EVAL sends a script's source only after an EVALSHA" },
        { "EVALSHA of a script that is not the store's", "TECH-61: the script" },
    };

    [Fact]
    [Trait("Req", "TECH-54")]
    public void ClientLibraryHandshake_OnTheStoresConnections_Passes()
    {
        var lines = Migration();
        lines.InsertRange(2,
        [
            MonitorLine.Of(3, _store, "CLIENT", "SETINFO", "lib-name", "SE.Redis"),
            MonitorLine.Of(3, _store, "CLIENT", "ID"),
            MonitorLine.Of(3, _store, "INFO", "replication"),
            MonitorLine.Of(3, _store, "CLUSTER", "SLOTS"),
            MonitorLine.Of(3, _store, "CLUSTER", "NODES"),
            MonitorLine.Of(3, _store, "GET", RecordingChecks.TieBreakerKey),
            MonitorLine.Of(3, _store, "ECHO", "x"),
            MonitorLine.Of(3, _store, "PING"),
            MonitorLine.Of(3, _store, "SUBSCRIBE", RecordingChecks.ConfigurationChannel),
        ]);
        lines.Add(MonitorLine.Of(500, _store, "QUIT"));

        Check(lines).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-63")]
    public void SubscribeAndUnsubscribeOfTheStoresWakeChannels_Pass()
    {
        var lines = Migration();
        lines.Add(MonitorLine.Of(500, _store, "SUBSCRIBE", "bellhop:{_shared}:controls"));
        lines.Add(MonitorLine.Of(501, _store, "SUBSCRIBE", "bellhop:{_shared}{default}:wake"));
        lines.Add(MonitorLine.Of(502, _store, "SUBSCRIBE", "bellhop:{_shared}{default}:queue:mail:wake"));
        lines.Add(MonitorLine.Of(503, _store, "UNSUBSCRIBE", "bellhop:{_shared}{default}:wake"));

        Check(lines).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    public void ClientName_IsTakenFromHelloOrClientSetname_AndAppliesToTheConnectionsEarlierLinesToo()
    {
        List<MonitorLine> lines =
        [
            MonitorLine.Of(1, _store, "AUTH", "(redacted)"),
            MonitorLine.Of(2, _store, "HELLO", "3", "AUTH", "(redacted)", "(redacted)", "SETNAME", "store-1"),
            MonitorLine.Of(3, _other, "HELLO", "3"),
            MonitorLine.Of(4, _other, "CLIENT", "SETNAME", "store-2"),
            MonitorLine.Of(5, _other, "EVALSHA", MigrateSha, "1", _lock, "4"),
            MonitorLine.Of(6, "lua", "GET", _lock),
            MonitorLine.Of(7, _other, "CLIENT", "SETNAME", "renamed"),
            MonitorLine.Of(8, _other, "PING"),
        ];

        RecordingChecks.Attribute(lines).Select(l => (l.Name, l.Parent)).Should().Equal(
            ("store-1", -1), ("store-1", -1), ("store-2", -1), ("store-2", -1), ("store-2", -1), ("store-2", 4), ("renamed", -1), ("renamed", -1));
    }

    [Theory]
    [Trait("Req", "TECH-54")]
    [InlineData(false)]
    [InlineData(true)]
    public void AddressReusedByANewConnection_ItsLinesAreNeverGivenTheNameOfAnotherConnectionThere(bool listed)
    {
        // The server gives a closed connection's address to a new one; MONITOR shows each new connection's AUTH.
        List<MonitorLine> lines =
        [
            MonitorLine.Of(1, _store, "GET", "named-before-the-recording"),
            MonitorLine.Of(2, _store, "AUTH", "(redacted)"),
            MonitorLine.Of(3, _store, "HELLO", "3"),
            MonitorLine.Of(4, _store, "CLIENT", "SETNAME", "store-1"),
            MonitorLine.Of(5, _store, "EVALSHA", MigrateSha, "1", _lock, "5"),
            MonitorLine.Of(6, "lua", "GET", _lock),
            MonitorLine.Of(7, _store, "AUTH", "(redacted)"),
            MonitorLine.Of(8, _store, "GET", "named-out-of-sight"),
        ];
        var known = listed ? new Dictionary<string, string>(StringComparer.Ordinal) { [_store] = "store-2" } : null;

        var attributed = RecordingChecks.Attribute(lines, known);

        var last = listed ? "store-2" : null;
        attributed.Select(l => l.Name).Should().Equal(
            [null, "store-1", "store-1", "store-1", "store-1", "store-1", last, last],
            "a line takes only its own connection's name, and the listed name is that of the address's last connection");
        attributed.Select(l => l.Connection).Should().Equal(0, 1, 1, 1, 1, 1, 2, 2);
    }

    [Theory]
    [Trait("Req", "TECH-59")]
    [Trait("Req", "TECH-68")]
    [InlineData(true)]
    [InlineData(false)]
    public void AnotherClientsLines_OnAnAddressTheStoresConnectionHadOrTakesOver_AreNotTheStores(bool otherFirst)
    {
        // Another test's store, under its own prefix, migrating with no TIME on the address in the recording; its
        // connection either closed before the store's connection took the address, or took it after the store's closed,
        // and its name is not in the recording.
        const string OtherHash = "q:{_shared}:store";
        List<MonitorLine> other =
        [
            MonitorLine.Of(_t + 1000, _store, "HGET", OtherHash, "layout"),
            MonitorLine.Of(_t + 1100, _store, "EVALSHA", MigrateSha, "2", OtherHash, "q:{_shared}:migration-lock", _now, _token, "0", "1"),
            MonitorLine.Of(_t + 1101, "lua", "HGET", OtherHash, "layout"),
        ];
        var lines = Migration();
        if (otherFirst)
        {
            lines.InsertRange(0, [.. other, MonitorLine.Of(_t + 2000, _store, "AUTH", "(redacted)")]);
        }
        else
        {
            lines.AddRange([MonitorLine.Of(_t + 9000, _store, "AUTH", "(redacted)"), .. other]);
        }

        Check(lines).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    public void MonitorLine_IsReadWithItsTimeDatabaseClientAndEscapedArguments()
    {
        var line = MonitorLine.Parse("+1796193056.204731 [3 172.17.0.1:44156] \"EVAL\" \"a\\\"b\\\\c\\nd\\r\\te\\x00\\xc3\\xa9\" \"(redacted)\" (redacted)")!;

        (line.Microseconds, line.Database, line.Client).Should().Be((1_796_193_056_204_731L, 3, "172.17.0.1:44156"));
        line.Arguments.Should().Equal("EVAL", "a\"b\\c\nd\r\te" + (char)0 + (char)0xE9, "(redacted)", "(redacted)");
        line.Bytes[1].Should().Equal(Encoding.Latin1.GetBytes("a\"b\\c\nd\r\te").Concat(new byte[] { 0, 0xC3, 0xA9 }));
        MonitorLine.Parse("+1796193056.217419 [0 lua] \"GET\" \"k\"")!.IsLua.Should().BeTrue();
        MonitorLine.Parse("+OK").Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-69")]
    public void ServerCheckOnTheStoresConnection_HelloInfoTheTrivialScriptAndConfigGet_Passes()
    {
        var lines = Migration();
        lines.InsertRange(2, Detection(3));

        Check(lines).Should().BeEmpty("the server check needs no TIME, keys or EVALSHA before its EVAL");
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-69")]
    public void InfoReadThroughAScript_RunsInfoInTheScript_AndPasses()
    {
        var lines = Migration();
        lines.InsertRange(2,
        [
            MonitorLine.Of(3, _store, "HELLO"),
            MonitorLine.Of(4, _store, "EVAL", RecordingChecks.InfoScript, "0"),
            MonitorLine.Of(5, "lua", "INFO"),
            MonitorLine.Of(6, _store, "EVAL", RecordingChecks.ProbeScript, "0"),
        ]);

        Check(lines).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-61")]
    [Trait("Req", "TECH-69")]
    [InlineData("a command in the trivial script", "TECH-69: the server check's script ran GET")]
    [InlineData("a write in the INFO script", "TECH-69: the server check's script ran SET")]
    [InlineData("another keyless script", "TECH-61: EVAL sends a script's source only after an EVALSHA")]
    [InlineData("the trivial script with a key", "TECH-61: EVAL sends a script's source only after an EVALSHA")]
    public void ServerCheckThatBreaksARule_Fails(string broken, string expected)
    {
        var lines = Migration();
        lines.AddRange(broken switch
        {
            "a command in the trivial script" =>
                [MonitorLine.Of(_t + 9000, _store, "EVAL", RecordingChecks.ProbeScript, "0"), MonitorLine.Of(_t + 9001, "lua", "GET", _lock)],
            "a write in the INFO script" =>
                [MonitorLine.Of(_t + 9000, _store, "EVAL", RecordingChecks.InfoScript, "0"), MonitorLine.Of(_t + 9001, "lua", "SET", _lock, "x", "NX", "PX", "1")],
            "another keyless script" => [MonitorLine.Of(_t + 9000, _store, "EVAL", "return 2", "0")],
            "the trivial script with a key" => [MonitorLine.Of(_t + 9000, _store, "EVAL", RecordingChecks.ProbeScript, "1", _lock)],
            _ => throw new ArgumentOutOfRangeException(nameof(broken), broken, "No such broken rule."),
        });

        Check(lines).Should().Contain(v => v.StartsWith(expected, StringComparison.Ordinal), broken);
    }

    [Fact]
    [Trait("Req", "TECH-54")]
    [Trait("Req", "TECH-69")]
    public void HelloWithNoArgument_IsTheStoresServerCheck_NotTheStartOfAConnection()
    {
        List<MonitorLine> lines =
        [
            MonitorLine.Of(1, _store, "AUTH", "(redacted)"),
            MonitorLine.Of(2, _store, "HELLO", "3", "AUTH", "(redacted)", "(redacted)", "SETNAME", "store-1"),
            MonitorLine.Of(3, _store, "HELLO"),
            MonitorLine.Of(4, _store, "INFO"),
            MonitorLine.Of(5, _store, "GET", _lock),
        ];

        var attributed = RecordingChecks.Attribute(lines);

        attributed.Select(l => (l.Name, l.Connection)).Should().Equal(
            ("store-1", 0), ("store-1", 0), ("store-1", 0), ("store-1", 0), ("store-1", 0));
        lines.Select(RecordingChecks.StartsConnection).Should().Equal(true, true, false, false, false);
    }

    [Fact]
    [Trait("Req", "TECH-69")]
    public void IsDetection_TellsTheStoresServerChecksFromTheClientLibrarysAndTheStoresOtherCommands()
    {
        List<(MonitorLine Line, bool Detection)> cases =
        [
            (MonitorLine.Of(1, _store, "HELLO"), true),
            (MonitorLine.Of(1, _store, "hello"), true),
            (MonitorLine.Of(1, _store, "HELLO", "3"), false),
            (MonitorLine.Of(1, _store, "INFO"), true),
            (MonitorLine.Of(1, _store, "INFO", "replication"), false),
            (MonitorLine.Of(1, _store, "EVAL", RecordingChecks.ProbeScript, "0"), true),
            (MonitorLine.Of(1, _store, "EVAL", RecordingChecks.InfoScript, "0"), true),
            (MonitorLine.Of(1, _store, "EVAL", RecordingChecks.ProbeScript, "1", _lock), false),
            (MonitorLine.Of(1, _store, "EVAL", RedisScripts.MigrateLayout.Source, "0"), false),
            (MonitorLine.Of(1, _store, "EVALSHA", MigrateSha, "0"), false),
            (MonitorLine.Of(1, _store, "CONFIG", "GET", "maxmemory-policy"), true),
            (MonitorLine.Of(1, _store, "CONFIG", "GET", "appendonly"), true),
            (MonitorLine.Of(1, _store, "CONFIG", "GET", "maxmemory"), false),
            (MonitorLine.Of(1, _store, "CONFIG", "SET", "appendonly", "yes"), false),
            (MonitorLine.Of(1, "lua", "INFO"), false),
        ];

        cases.Select(c => RecordingChecks.IsDetection(c.Line)).Should().Equal(cases.Select(c => c.Detection));
        RecordingChecks.ProbeScript.Should().Be(RedisServerProbe.ProbeScript);
    }

    [Fact]
    [Trait("Req", "TECH-69")]
    public void WithoutDetection_DropsTheServerChecksAndTheCommandsTheirScriptsRan_AndKeepsTheRest()
    {
        List<MonitorLine> lines =
        [
            MonitorLine.Of(1, _store, "HELLO"),
            MonitorLine.Of(2, _store, "EVAL", RecordingChecks.InfoScript, "0"),
            MonitorLine.Of(3, "lua", "INFO"),
            MonitorLine.Of(4, _store, "EVAL", RecordingChecks.ProbeScript, "0"),
            MonitorLine.Of(5, _store, "TIME"),
            MonitorLine.Of(6, _store, "EVALSHA", MigrateSha, "1", _lock, "6"),
            MonitorLine.Of(7, "lua", "GET", _lock),
            MonitorLine.Of(8, _store, "INFO"),
        ];

        RecordingChecks.WithoutDetection(lines).Select(l => l.Microseconds).Should().Equal(5, 6, 7);
    }

    [Fact]
    [Trait("Req", "TECH-69")]
    public void Checks_KeepEachCheckOfAConnection_AndLeaveOutABareHelloThatNoInfoFollows()
    {
        List<MonitorLine> lines =
        [
            MonitorLine.Of(1, _store, "HELLO"),
            MonitorLine.Of(2, _store, "INFO"),
            MonitorLine.Of(3, _store, "EVAL", RecordingChecks.ProbeScript, "0"),
            MonitorLine.Of(4, _store, "HELLO"),
            MonitorLine.Of(5, _store, "GET", _lock),
            MonitorLine.Of(6, _store, "HELLO"),
            MonitorLine.Of(7, _store, "EVAL", RecordingChecks.InfoScript, "0"),
            MonitorLine.Of(8, "lua", "INFO"),
            MonitorLine.Of(9, _store, "EVAL", RecordingChecks.ProbeScript, "0"),
            MonitorLine.Of(10, _store, "HELLO"),
        ];

        RecordingChecks.Checks(lines).Should().Equal(
            "HELLO", "INFO", "EVAL return 1 0", "HELLO", "EVAL " + RecordingChecks.InfoScript + " 0", "EVAL return 1 0");
    }

    /// <summary>The store's server check on one connection, as its own multiplexer sends it, from <paramref name="at"/> on.</summary>
    private static IEnumerable<MonitorLine> Detection(long at) =>
    [
        MonitorLine.Of(at, _store, "HELLO"),
        MonitorLine.Of(at + 1, _store, "INFO"),
        MonitorLine.Of(at + 2, _store, "EVAL", RecordingChecks.ProbeScript, "0"),
        MonitorLine.Of(at + 3, _store, "CONFIG", "GET", "maxmemory-policy"),
        MonitorLine.Of(at + 4, _store, "CONFIG", "GET", "appendonly"),
    ];

    private static string Time(long microseconds) => microseconds.ToString(CultureInfo.InvariantCulture);

    private static IReadOnlyList<string> Check(IReadOnlyList<MonitorLine> lines) =>
        RecordingChecks.Violations(lines, n => n.StartsWith("store-", StringComparison.Ordinal), Rules);

    /// <summary>A migration as the store records it: the handshake, the lock, one TIME, the read, the two scripts.</summary>
    private static List<MonitorLine> Migration() =>
    [
        MonitorLine.Of(1, _store, "HELLO", "3"),
        MonitorLine.Of(2, _store, "CLIENT", "SETNAME", "store-1"),
        MonitorLine.Of(_t + 5000, _store, "SET", _lock, _token, "NX", "PX", "30000"),
        MonitorLine.Of(_t + 6000, _store, "TIME"),
        MonitorLine.Of(_t + 6500, _store, "HGET", _storeHash, "layout"),
        MonitorLine.Of(_t + 7000, _store, "EVALSHA", MigrateSha, "2", _storeHash, _lock, _now, _token, "0", "1"),
        MonitorLine.Of(_t + 7001, "lua", "GET", _lock),
        MonitorLine.Of(_t + 7002, "lua", "HGET", _storeHash, "layout"),
        MonitorLine.Of(_t + 7003, "lua", "HSET", _storeHash, "layout", "1"),
        MonitorLine.Of(_t + 8000, _store, "EVALSHA", RedisScripts.ReleaseMigrationLock.Sha1, "1", _lock, _now, _token),
        MonitorLine.Of(_t + 8001, "lua", "GET", _lock),
        MonitorLine.Of(_t + 8002, "lua", "DEL", _lock),
    ];

    private static List<MonitorLine> Broken(string broken)
    {
        var lines = Migration();
        var evalsha = lines.FindIndex(l => l.Command == "EVALSHA");
        var call = lines[evalsha];
        void Add(params string[] arguments) => lines.Add(MonitorLine.Of(_t + 9000, _store, arguments));
        void ReplaceCall(params string[] arguments) => lines[evalsha] = MonitorLine.Of(call.Microseconds, _store, arguments);
        void AddInScript(params string[] arguments) => lines.Insert(evalsha + 1, MonitorLine.Of(call.Microseconds + 1, "lua", arguments));

        switch (broken)
        {
            case "KEYS": Add("KEYS", _prefix + "*"); break;
            case "XADD": Add("XADD", _prefix + "{_shared}{default}:s", "*", "f", "v"); break;
            case "XREADGROUP": Add("XREADGROUP", "GROUP", "g", "c", "STREAMS", _prefix + "{_shared}{default}:s", ">"); break;
            case "HEXPIRE": Add("HEXPIRE", _prefix + "{_shared}{default}:job:1", "10", "FIELDS", "1", "f"); break;
            case "HPERSIST": Add("HPERSIST", _prefix + "{_shared}{default}:job:1", "FIELDS", "1", "f"); break;
            case "FUNCTION LOAD": Add("FUNCTION", "LOAD", "#!lua name=x"); break;
            case "FCALL": Add("FCALL", "f", "1", _lock); break;
            case "CLIENT TRACKING": Add("CLIENT", "TRACKING", "on"); break;
            case "ZRANGEBYLEX": Add("ZRANGEBYLEX", _prefix + "{_shared}{default}:nodes", "-", "+"); break;
            case "SELECT": Add("SELECT", "0"); break;
            case "WAIT": Add("WAIT", "1", "0"); break;
            case "MSET": Add("MSET", _prefix + "{_shared}{default}:a", "1", _prefix + "{_shared}{default}:b", "2"); break;
            case "PSUBSCRIBE": Add("PSUBSCRIBE", "bellhop*"); break;
            case "SUBSCRIBE to keyspace events": Add("SUBSCRIBE", "__keyspace@0__:" + _lock); break;
            case "CONFIG SET notify-keyspace-events": Add("CONFIG", "SET", "notify-keyspace-events", "KEA"); break;
            case "FLUSHALL": Add("FLUSHALL"); break;
            case "SCRIPT LOAD": Add("SCRIPT", "LOAD", RedisScripts.MigrateLayout.Source); break;
            case "SET without PX": Add("SET", _lock, _token, "NX"); break;
            case "SET with EX": Add("SET", _lock, _token, "NX", "EX", "30"); break;
            case "SET without NX": Add("SET", _lock, _token, "PX", "30000"); break;
            case "a command on database 1": lines.Add(MonitorLine.Of(_t + 9000, _store, "HGET", _storeHash, "layout").OnDatabase(1)); break;
            case "a key outside the prefix": Add("GET", "other:x"); break;
            case "a unique key written by HSET": Add("HSET", _prefix + "{_shared}{default}:unique:order-7", "f", "v"); break;
            case "a unique key written by INCR": Add("INCR", _prefix + "{_shared}{default}:unique:order-7"); break;
            case "a concurrency counter changed outside a script": Add("INCR", _prefix + "{_shared}:concurrency:k"); break;
            case "EVALSHA between MULTI and EXEC":
                lines.Insert(evalsha, MonitorLine.Of(call.Microseconds - 1, _store, "MULTI"));
                lines.Add(MonitorLine.Of(_t + 9000, _store, "EXEC"));
                break;
            case "no TIME before the script": lines.RemoveAll(l => l.Command == "TIME"); break;
            case "a TIME on another connection only":
                lines[lines.FindIndex(l => l.Command == "TIME")] = MonitorLine.Of(_t + 6000, _other, "TIME");
                break;
            case "a TIME on the address's earlier connection only":
                // The store's connection reconnects on the same address between the TIME and the script call.
                lines.InsertRange(lines.FindIndex(l => l.Command == "TIME") + 1,
                [
                    MonitorLine.Of(_t + 6100, _store, "AUTH", "(redacted)"),
                    MonitorLine.Of(_t + 6101, _store, "HELLO", "3"),
                    MonitorLine.Of(_t + 6102, _store, "CLIENT", "SETNAME", "store-1"),
                ]);
                break;
            case "ARGV[1] older than the TIME": ReplaceCall("EVALSHA", MigrateSha, "2", _storeHash, _lock, Time(_t + 6000 - RecordingChecks.TimeSlackMicroseconds - 1), _token, "0", "1"); break;
            case "ARGV[1] after every TIME":
                lines.Insert(evalsha, MonitorLine.Of(_t + 6900, _store, "TIME"));
                lines[evalsha + 1] = MonitorLine.Of(_t + 600_000, _store, ["EVALSHA", MigrateSha, "2", _storeHash, _lock, Time(_t + 6900 + RecordingChecks.TimeSlackMicroseconds + 1), _token, "0", "1"]);
                break;
            case "ARGV[1] later than the call beyond the slack":
                ReplaceCall("EVALSHA", MigrateSha, "2", _storeHash, _lock, Time(_t + 7000 + RecordingChecks.TimeSlackMicroseconds + 1), _token, "0", "1");
                break;
            case "ARGV[1] not an integer": ReplaceCall("EVALSHA", MigrateSha, "2", _storeHash, _lock, "1.79e15", _token, "0", "1"); break;
            case "TIME in a script": AddInScript("TIME"); break;
            case "a script touching an undeclared key": AddInScript("GET", _prefix + "{_shared}:other"); break;
            case "a script moving to an undeclared list": AddInScript("LMOVE", _lock, _prefix + "{_shared}:elsewhere", "LEFT", "RIGHT"); break;
            case "KEYS of two hash tags": ReplaceCall("EVALSHA", MigrateSha, "2", _storeHash, _prefix + "{default}:x", _now, _token, "0", "1"); break;
            case "a script with no KEYS": ReplaceCall("EVALSHA", MigrateSha, "0", _now, _token, "0", "1"); break;
            case "a script command after no script call": lines.Insert(4, MonitorLine.Of(6001, "lua", "GET", _lock)); break;
            case "a Streams command in a script": AddInScript("XADD", _lock, "*", "f", "v"); break;
            case "EVAL in a script": AddInScript("EVAL", "return 1", "0"); break;
            case "SET without NX in a script": AddInScript("SET", _lock, "x", "PX", "100"); break;
            case "EVAL with no EVALSHA before it": ReplaceCall(["EVAL", RedisScripts.MigrateLayout.Source, .. call.Arguments.Skip(2)]); break;
            case "EVAL after an EVALSHA of other arguments":
                lines.Insert(evalsha + 1, MonitorLine.Of(call.Microseconds + 1, _store, ["EVAL", RedisScripts.MigrateLayout.Source, "2", _storeHash, _lock, _now, "another-token", "0", "1"]));
                break;
            case "EVALSHA of a script that is not the store's": ReplaceCall(["EVALSHA", new string('0', 40), .. call.Arguments.Skip(2)]); break;
            default: throw new ArgumentOutOfRangeException(nameof(broken), broken, "No such broken rule.");
        }

        return lines;
    }
}
