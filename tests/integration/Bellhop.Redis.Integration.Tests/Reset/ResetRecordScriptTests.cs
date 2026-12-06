using Bellhop.Nodes;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// The namespace's reset record against a real server: a later detected reset overwrites it, unacknowledged again, in
/// the script that replaces the marker; a join writes none; the reset-record script's 'check', which a worker node that
/// remembers a reset runs after each heartbeat, over every record it can find; and its 'acknowledge', which any node runs
/// for the dashboard, over every record it can find. Every script call is checked against the script rules after each
/// test.
/// </summary>
public sealed class ResetRecordScriptTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string _node = "node-1";
    private const long _earlier = 60_000_000;

    private readonly CapturingLoggerProvider _logs = new();
    private ILoggerFactory? _factory;

    /// <summary>
    /// The record a check finds, by its offset from the reset the node remembers (null: no record), its state and whether
    /// it holds an acknowledgement time; then whether the check writes it again and whether the node forgets the reset.
    /// </summary>
    public static TheoryData<string, long?, string?, bool, bool, bool> Checks => new()
    {
        { "missing", null, null, false, true, false },
        { "older, unacknowledged", -1, "unacknowledged", false, true, false },
        { "older, acknowledged", -1, "acknowledged", true, true, false },
        { "equal, unacknowledged", 0, "unacknowledged", false, false, false },
        { "later, unacknowledged", 1, "unacknowledged", false, false, false },
        { "equal, acknowledged", 0, "acknowledged", true, false, true },
        { "later, acknowledged", 1, "acknowledged", true, false, true },
    };

    [Fact]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "TECH-130")]
    public async Task ASecondDetectedReset_OverwritesTheRecord_UnacknowledgedWithItsValue_InTheSameScriptCall_AndRemovesTheAcknowledgement()
    {
        var store = Worker();
        await IdleClaimAsync(store);
        await Scope.FlushAsync();
        await IdleClaimAsync(store);
        var first = (await Scope.ResetAsync()).Reset!.Value;
        (await store.AcknowledgeResetAsync(RedisText.Time(first), Ct)).Outcome.Should().Be(StoreResetAcknowledgementOutcome.Acknowledged);
        (await Scope.ResetAsync()).AcknowledgedAt.Should().NotBeNull();
        await Scope.WriteGenerationAsync(first - _earlier, null, first - _earlier);

        var lines = await CallRecording.RecordAsync(Scope, () => IdleClaimAsync(store));

        var second = (await Scope.GenerationAsync()).Marker!.Value;
        second.Should().BeGreaterThan(first);
        (await Scope.ResetAsync()).Should().Be(ResetHash.Unacknowledged(second), "one record per namespace, which the later reset overwrites");
        var generationWrite = Writes(lines, Scope.GenerationKey().ToString()).Should().ContainSingle().Which;
        var resetWrites = Writes(lines, Scope.ResetKey().ToString());
        resetWrites.Select(l => l.Line.Command).Should().Equal("HSET", "HDEL");
        resetWrites.Should().AllSatisfy(l => l.Parent.Should().Be(generationWrite.Parent));
        resetWrites[1].Line.Arguments.Skip(2).Should().Equal("acknowledged-at");
        store.Generation.RememberedReset.Should().Be(second, "the newer reset replaces the one remembered");
    }

    [Fact]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-530")]
    [Trait("Req", "TECH-130")]
    public async Task AWorkerThatJoinsAnotherNodesReset_WritesNoRecord_AndRemembersNothing()
    {
        var detector = Worker();
        var joiner = Worker();
        await IdleClaimAsync(detector);
        await IdleClaimAsync(joiner);
        await Scope.FlushAsync();
        await IdleClaimAsync(detector);
        await Scope.WriteResetAsync(ResetHash.None);

        var lines = await CallRecording.RecordAsync(Scope, () => IdleClaimAsync(joiner));

        _logs.Entries.Should().ContainSingle(e => e.EventId.Name == "StoreReconciliationJoined");
        Writes(lines, Scope.ResetKey().ToString()).Should().BeEmpty();
        (await Scope.ResetAsync()).Should().Be(ResetHash.None);
        joiner.Generation.RememberedReset.Should().BeNull();
        _logs.Entries.Where(e => e.EventId.Name == "StoreResetStateLost").Should().ContainSingle("only the detector reports the lost state");
    }

    [Theory]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-532")]
    [Trait("Req", "TECH-130")]
    [MemberData(nameof(Checks))]
    public async Task ACheckAfterAHeartbeat_WritesAMissingOrOlderRecordAgain_AndForgetsAResetFoundAcknowledged(
        string found, long? offset, string? state, bool hasAcknowledgement, bool rewrites, bool forgets)
    {
        var store = Worker();
        await IdleClaimAsync(store);
        await Scope.FlushAsync();
        await IdleClaimAsync(store);
        var remembered = store.Generation.RememberedReset!.Value;
        var acknowledgedAt = remembered + 7;
        var record = offset is { } by ? new ResetHash(state, remembered + by, hasAcknowledgement ? acknowledgedAt : null) : ResetHash.None;
        await Scope.WriteResetAsync(record);
        _logs.Entries.Clear();

        var lines = await CallRecording.RecordAsync(Scope, () => store.RecordHeartbeatAsync(new NodeHeartbeat(_node, ["PlainJob"]), Ct));

        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().ContainSingle(s => s == "reset-record");
        var check = CallRecording.Scripts(lines).Last(l => CallRecording.ScriptName(l) == "reset-record");
        check.Arguments.TakeLast(2).Should().Equal("check", RedisText.Integer(remembered));
        (await Scope.ResetAsync()).Should().Be(rewrites ? ResetHash.Unacknowledged(remembered) : record, found);
        store.Generation.RememberedReset.Should().Be(forgets ? null : remembered, found);
        var logged = _logs.Entries.Where(e => e.EventId.Id is 4321 or 4322).ToList();
        if (rewrites || forgets)
        {
            var entry = logged.Should().ContainSingle(found).Which;
            (entry.EventId.Id, entry.EventId.Name, entry.Level).Should().Be(
                rewrites ? (4321, "StoreResetRecordRestored", LogLevel.Warning) : (4322, "StoreResetAcknowledged", LogLevel.Information));
            entry.Value("Namespace").Should().Be(StoreNamespace.Default);
            entry.Value("ResetAt").Should().Be(RedisText.Time(remembered));
        }
        else
        {
            logged.Should().BeEmpty(found);
        }
    }

    [Fact]
    [Trait("Req", "REQ-532")]
    public async Task ANodeThatRemembersNoReset_ChecksNoRecord()
    {
        var store = Worker();
        await IdleClaimAsync(store);

        var lines = await CallRecording.RecordAsync(Scope, () => store.RecordHeartbeatAsync(new NodeHeartbeat(_node, ["PlainJob"]), Ct));

        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().NotContain("reset-record");
        (await Scope.ResetAsync()).Should().Be(ResetHash.None);
    }

    [Theory]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "TECH-130")]
    [InlineData("none")]
    [InlineData("other")]
    [InlineData("other, one microsecond off")]
    [InlineData("already")]
    [InlineData("acknowledged")]
    public async Task AnAcknowledgement_OnAnyNode_RecordsTheResetItNamesAsAcknowledged_AndOnlyThatOne(string found)
    {
        var client = Scope.CreateStore();
        var reset = await Server.ServerMicrosecondsAsync() - _earlier;
        var acknowledgedAt = reset + 1_000;
        var record = found switch
        {
            "none" => ResetHash.None,
            "already" => new ResetHash("acknowledged", reset, acknowledgedAt),
            _ => ResetHash.Unacknowledged(reset),
        };
        await Scope.WriteResetAsync(record);
        var named = found switch
        {
            "other" => RedisText.Time(reset + 5_000_000),
            "other, one microsecond off" => RedisText.Time(reset + 1),
            _ => RedisText.Time(reset),
        };

        StoreResetAcknowledgement? acknowledgement = null;
        var lines = await CallRecording.RecordAsync(Scope, async () => acknowledgement = await client.AcknowledgeResetAsync(named, Ct));

        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().Equal("reset-record");
        var call = CallRecording.Scripts(lines)[^1];
        var callTime = CallRecording.Time(call);
        var expected = found switch
        {
            "none" => (StoreResetAcknowledgementOutcome.NoneRecorded, ResetHash.None),
            "already" => (StoreResetAcknowledgementOutcome.AlreadyAcknowledged, record),
            "acknowledged" => (StoreResetAcknowledgementOutcome.Acknowledged, new ResetHash("acknowledged", reset, callTime)),
            _ => (StoreResetAcknowledgementOutcome.AnotherRecorded, record),
        };
        acknowledgement!.Outcome.Should().Be(expected.Item1);
        var left = await Scope.ResetAsync();
        left.Should().Be(expected.Item2, "the record is as the outcome says");
        Writes(lines, Scope.ResetKey().ToString()).Should().HaveCount(found == "acknowledged" ? 1 : 0, "only an acknowledgement of the reset recorded writes");
        var asLeft = left.Reset is { } value
            ? new StoreReset(RedisText.Time(value), left.State == "acknowledged", left.AcknowledgedAt is { } at ? RedisText.Time(at) : null)
            : null;
        acknowledgement.Reset.Should().Be(asLeft, "the answer carries the record as the call left it");
        (await client.ReadResetAsync(Ct)).Should().Be(asLeft);
    }

    public void Dispose()
    {
        _factory?.Dispose();
        _logs.Dispose();
    }

    private RedisJobStore Worker()
    {
        var store = Scope.CreateStore(loggerFactory: _factory ??= LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace)));
        store.WorkerStarting();
        return store;
    }

    private static Task IdleClaimAsync(RedisJobStore store) =>
        store.ClaimJobAsync(new JobClaim(_node, ["idle"], ["PlainJob"], TimeSpan.FromMinutes(5)), TestContext.Current.CancellationToken);

    /// <summary>The writes the scripts of <paramref name="lines"/> made to <paramref name="key"/>.</summary>
    private static List<AttributedLine> Writes(IReadOnlyList<AttributedLine> lines, string key) =>
        [.. lines.Where(l => l.Line.IsLua && CallRecording.WriteCommands.Contains(l.Line.Command) && l.Line.Arguments.Count > 1 && l.Line.Arguments[1] == key)];
}
