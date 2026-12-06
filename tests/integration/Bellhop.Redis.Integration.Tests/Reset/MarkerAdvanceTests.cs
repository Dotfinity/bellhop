using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// The advance of the generation marker, in real time with RecurringReconcileInterval lowered to one second and the
/// node's and the server's clocks in step, except where a claim must run inside the interval, which waits a minute on
/// the stores' clock offset instead: a worker whose store is Ready moves an unflagged marker it saw to the server's
/// time once the interval has passed since that value, by compare-and-set, leaving the last reset as it is and
/// remembering the new value; two workers advance a value once; a flag, a reconciling store and a node without the worker
/// stop it; a flush just before it is reported by its script; and a rollback to before it is reported at the next read.
/// </summary>
public sealed class MarkerAdvanceTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string _node = "node-1";

    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(1);
    private static readonly long _intervalMicroseconds = RedisText.Microseconds(_interval);
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    private readonly CapturingLoggerProvider _logs = new();

    [Fact]
    [Trait("Req", "REQ-527")]
    public async Task AReadyWorker_AdvancesTheMarker_OnceTheIntervalHasPassedSinceTheValueItSaw_AndLeavesTheLastResetAsItIs()
    {
        // A minute, passed on the stores' clock offset, so the claims before the advance and the one after it run inside
        // the interval: an interval of a few seconds of real time can end during the calls before them on a busy machine.
        var interval = TimeSpan.FromMinutes(1);
        using var factory = Factory();
        var store = Worker(factory, interval);
        var seeded = await Scope.GenerationAsync();
        var seen = seeded.Marker!.Value;

        List<(long Time, string Mode)> calls = [await ClaimAsync(store)];
        Scope.PassTime(interval);
        calls.AddRange(await ClaimUntilAsync(store, c => c.Mode == "advance"));

        var advance = calls[^1];
        advance.Time.Should().BeGreaterThanOrEqualTo(seen + RedisText.Microseconds(interval));
        calls.SkipLast(1).Should().NotBeEmpty().And.AllSatisfy(c => c.Mode.Should().Be("read", "the interval had not passed"));
        (await Scope.GenerationAsync()).Should().Be(seeded with { Marker = advance.Time }, "the advance moves the value to the server's time alone");
        store.Generation.LastSeen.Should().Be(advance.Time, "the advancing node remembers the value it wrote");
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        (await ClaimAsync(store)).Mode.Should().Be("read", "the next advance counts from the new value");
        _logs.Entries.Where(e => e.EventId.Id is >= 4315 and <= 4318).Should().BeEmpty("an advance is no reset and no reconciliation");
    }

    [Fact]
    [Trait("Req", "REQ-527")]
    public async Task TwoWorkersDueAtOnce_AdvanceTheValueOnce_AndTheOtherRemembersTheValueItFinds()
    {
        using var factory = Factory();
        var stores = new[] { Worker(factory), Worker(factory) };
        foreach (var store in stores)
        {
            (await ClaimAsync(store)).Mode.Should().Be("read");
        }

        var seen = (await Scope.GenerationAsync()).Marker!.Value;
        await UntilServerTimeAsync(seen + _intervalMicroseconds);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var lines = await CallRecording.RecordAsync(Scope, async () => await Task.WhenAll(stores.Select(s => Task.Run(async () =>
        {
            await start.Task;
            await s.ClaimJobAsync(Claim(), Ct);
        }, Ct)).Append(Task.Run(start.SetResult, Ct))));

        var advances = CallRecording.Scripts(lines).Where(l => CallRecording.ScriptName(l) == "generation").ToList();
        advances.Select(Mode).Should().Equal("advance", "advance");
        var written = lines.Where(l => l.Line.IsLua && l.Line.Command == "HSET").Should().ContainSingle("one compare-and-set from the value wins").Subject;
        var marker = (await Scope.GenerationAsync()).Marker!.Value;
        CallRecording.Time(lines[written.Parent].Line).Should().Be(marker);
        stores.Select(s => s.Generation.LastSeen).Should().AllBeEquivalentTo(marker, "the loser remembers the value it found");
        stores.Should().AllSatisfy(s => s.Readiness.State.Should().Be(RedisStoreState.Ready));
    }

    [Fact]
    [Trait("Req", "REQ-527")]
    [Trait("Req", "REQ-530")]
    public async Task AFlagSetJustBeforeTheAdvance_StopsIt_AndTheWorkerJoinsTheValue()
    {
        using var factory = Factory();
        var store = Worker(factory);
        await ClaimAsync(store);
        var seen = await Scope.GenerationAsync();
        await UntilServerTimeAsync(seen.Marker!.Value + _intervalMicroseconds);
        await Server.AdminDatabase.HashSetAsync(Scope.GenerationKey(), "reconciling", seen.Marker!.Value);

        var lines = await CallRecording.RecordAsync(Scope, () => store.ClaimJobAsync(Claim(), Ct));

        Mode(CallRecording.Scripts(lines).Single(l => CallRecording.ScriptName(l) == "generation")).Should().Be("advance");
        lines.Where(l => l.Line.IsLua && l.Line.Command == "HSET" && l.Line.Arguments[1] == Scope.GenerationKey()).Should()
            .BeEmpty("a flagged marker is never advanced");
        (await Scope.GenerationAsync()).Should().Be(seen with { Reconciling = seen.Marker });
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        _logs.Entries.Where(e => e.EventId.Name == "StoreReconciliationJoined").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-527")]
    public async Task AReconcilingWorker_AdvancesNothing_HoweverLongTheIntervalHasPassed()
    {
        using var factory = Factory();
        var store = Worker(factory);
        await ClaimAsync(store);
        await Scope.RemoveGenerationAsync();
        await ClaimAsync(store);
        var reset = await Scope.GenerationAsync();
        store.Reseeded(store.ReseedPassStarting());
        await UntilServerTimeAsync(reset.Marker!.Value + (_intervalMicroseconds * 3 / 2));

        var call = await ClaimAsync(store);

        call.Mode.Should().Be("read", "the reconciliation's wait of a LeaseDuration has not passed, and nothing advances while reconciling");
        (await Scope.GenerationAsync()).Should().Be(reset);
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
    }

    [Fact]
    [Trait("Req", "REQ-527")]
    [Trait("Req", "REQ-40")]
    public async Task AStoreWithoutTheWorker_NeverAdvancesTheMarker()
    {
        var client = Scope.CreateStore(recurringReconcileInterval: _interval);
        var jobs = (await client.CreateJobsAsync([new NewJob("PlainJob", "{}", "default"), new NewJob("PlainJob", "{}", "default")], "client", Ct))
            .Select(c => c.JobId).ToList();
        (await client.ClaimJobByIdAsync(jobs[0], _node, _lease, Ct)).Claimed.Should().NotBeNull();
        var seen = await Scope.GenerationAsync();
        client.Generation.LastSeen.Should().Be(seen.Marker);
        await UntilServerTimeAsync(seen.Marker!.Value + (_intervalMicroseconds * 3 / 2));

        var lines = await CallRecording.RecordAsync(Scope, () => client.ClaimJobAsync(new JobClaim(_node, ["default"], ["PlainJob"], _lease), Ct));

        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().Equal("claim-job");
        (await Scope.GenerationAsync()).Should().Be(seen);
    }

    [Fact]
    [Trait("Req", "REQ-527")]
    [Trait("Req", "REQ-507")]
    public async Task AFlushJustBeforeTheAdvance_IsReplacedByTheAdvancesScript_AsAReset()
    {
        using var factory = Factory();
        var store = Worker(factory);
        await ClaimAsync(store);
        var seen = (await Scope.GenerationAsync()).Marker!.Value;
        await UntilServerTimeAsync(seen + _intervalMicroseconds);
        await Scope.RemoveGenerationAsync();

        var lines = await CallRecording.RecordAsync(Scope, () => store.ClaimJobAsync(Claim(), Ct));

        var write = lines.Where(l => l.Line.IsLua && l.Line.Command == "HSET" && l.Line.Arguments[1] == Scope.GenerationKey()).Should()
            .ContainSingle().Subject;
        var call = lines[write.Parent].Line;
        (CallRecording.ScriptName(call), Mode(call)).Should().Be(("generation", "advance"));
        var time = CallRecording.Time(call);
        (await Scope.GenerationAsync()).Should().Be(new GenerationHash(time, time, time));
        _logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().ContainSingle().Which.Value("LastSeen").Should().Be(seen);
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
    }

    [Fact]
    [Trait("Req", "REQ-527")]
    [Trait("Req", "REQ-507")]
    public async Task ARollbackToTheValueBeforeAnAdvance_IsReportedAtTheAdvancingNodesNextRead()
    {
        using var factory = Factory();
        var store = Worker(factory);
        var before = await Scope.GenerationAsync();
        var advance = (await ClaimUntilAsync(store, c => c.Mode == "advance"))[^1].Time;
        await Scope.WriteGenerationAsync(before.Marker!.Value, null, before.LastReset!.Value);

        var detected = await ClaimAsync(store);

        var marker = await Scope.GenerationAsync();
        marker.Should().Be(new GenerationHash(detected.Time, detected.Time, detected.Time));
        marker.Marker.Should().BeGreaterThan(advance);
        _logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().ContainSingle().Which.Value("LastSeen").Should().Be(advance);
    }

    public void Dispose() => _logs.Dispose();

    private ILoggerFactory Factory() => LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));

    private RedisJobStore Worker(ILoggerFactory factory, TimeSpan? interval = null)
    {
        var store = Scope.CreateStore(loggerFactory: factory, recurringReconcileInterval: interval ?? _interval);
        store.WorkerStarting();
        return store;
    }

    private static JobClaim Claim() => new(_node, ["idle"], ["PlainJob"], _lease);

    /// <summary>One idle claim, which runs one generation script: its call time and mode.</summary>
    private async Task<(long Time, string Mode)> ClaimAsync(RedisJobStore store)
    {
        var lines = await CallRecording.RecordAsync(Scope, () => store.ClaimJobAsync(Claim(), Ct));
        // A call that starts a reconciliation also records the layout version again, which LayoutRestoreTests pins.
        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Where(c => c != "restore-layout").Should()
            .Equal(["generation"], "an idle worker's claim reads the marker once");
        var call = CallRecording.Scripts(lines)[^1];
        return (CallRecording.Time(call), Mode(call));
    }

    private async Task<List<(long Time, string Mode)>> ClaimUntilAsync(RedisJobStore store, Func<(long Time, string Mode), bool> done)
    {
        var calls = new List<(long Time, string Mode)>();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            var call = await ClaimAsync(store);
            calls.Add(call);
            if (done(call))
            {
                return calls;
            }

            DateTime.UtcNow.Should().BeBefore(deadline, "the condition holds within 30 seconds");
            await Task.Delay(100, Ct);
        }
    }

    /// <summary>Waits in real time until the server's clock reaches <paramref name="microseconds"/>.</summary>
    private async Task UntilServerTimeAsync(long microseconds)
    {
        while (await Server.ServerMicrosecondsAsync() < microseconds)
        {
            await Task.Delay(50, Ct);
        }
    }

    private static string Mode(MonitorLine call) => call.Arguments[4 + int.Parse(call.Arguments[2], CultureInfo.InvariantCulture)];
}
