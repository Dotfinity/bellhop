using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// The end of a reconciliation, in real time with LeaseDuration lowered to one second and the node's and the server's
/// clocks in step: a worker clears the flag on the value it reconciles only once it re-seeded for its latest start and
/// one LeaseDuration has passed since that start; a second detection restarts the wait; it leaves a value another node
/// wrote alone and joins it, makes no write when another node cleared first, and applies a reset instead when the clear
/// finds the marker gone. The store becomes Ready without the server's warnings logged again.
/// </summary>
/// <remarks>
/// A test that must call inside a wait waits a minute instead, which no real-time step of the test outlasts, and passes it
/// on the stores' clock offset: a wait of a second or two can end during the calls before on a busy machine.
/// </remarks>
public sealed class ReconciliationWaitTests(RedisServer server) : RedisTest(server), IDisposable
{
    private const string _node = "node-1";

    private static readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(1);
    private static readonly long _leaseMicroseconds = RedisText.Microseconds(_leaseDuration);
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    private readonly CapturingLoggerProvider _logs = new();

    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-503")]
    [Trait("Req", "REQ-504")]
    [Trait("Req", "REQ-526")]
    public async Task AWorkerThatReseededAtOnce_ClearsTheFlag_OnlyOnceOneLeaseDurationHasPassedSinceItsStart_ThenClaims()
    {
        // A minute, passed on the stores' clock offset, so the claim after re-seeding runs during the wait on a busy machine.
        var leaseDuration = TimeSpan.FromMinutes(1);
        var lease = RedisText.Microseconds(leaseDuration);
        using var factory = Factory();
        var store = Scope.CreateStore(loggerFactory: factory, bellhop: new BellhopOptions { LeaseDuration = leaseDuration });
        store.WorkerStarting();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        await Scope.RemoveGenerationAsync();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("the claim that finds the marker gone replaces it and claims nothing");
        store.Reseeded(store.ReseedPassStarting());
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("a claim during the wait claims nothing");
        var duringWait = await Server.ServerMicrosecondsAsync();
        var reset = await Scope.GenerationAsync();
        _logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().ContainSingle();
        duringWait.Should().BeLessThan(reset.Marker!.Value + lease, "the claim after re-seeding ran during the wait");
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling, "a re-seeded worker keeps the flag until the wait is over");
        var warnings = ServerWarnings();
        Scope.PassTime(leaseDuration);

        var calls = await ClaimUntilReadyAsync(store);

        calls.Where(c => c.Mode == "clear").Should().ContainSingle().Which.Time.Should().BeGreaterThanOrEqualTo(reset.Marker!.Value + lease);
        calls.Where(c => c.Time < reset.Marker!.Value + lease)
            .Should().AllSatisfy(c => c.Mode.Should().Be("read", "a claim during the wait reads the marker and claims nothing"));
        (await Scope.GenerationAsync()).Should().Be(reset with { Reconciling = null }, "the clear removes the flag and changes nothing else");
        _logs.Entries.Where(e => e.EventId.Name == "StoreReconciled").Should().ContainSingle().Which.Value("Marker").Should().Be(reset.Marker);
        Claimed.Should().Equal([job], "the call that cleared the flag went on to claim the job; none before it claimed");
        ServerWarnings().Should().Equal(warnings, "the server's warnings are logged after a connection only, never when the store leaves Reconciling");
        _logs.Entries.Where(e => e.EventId.Name == "ServerDetected").Should().ContainSingle("the store checked the server once, on its one connection");
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    public async Task AWorkerThatHasNotReseeded_KeepsTheFlag_WhateverTimePasses_AndClearsAtTheFirstCallAfterReseeding()
    {
        using var factory = Factory();
        var store = await ResetWorkerAsync(factory);
        var reset = await Scope.GenerationAsync();

        await UntilServerTimeAsync(reset.Marker!.Value + _leaseMicroseconds + 1);
        var waited = await ClaimAsync(store);

        waited.Mode.Should().Be("read");
        waited.Time.Should().BeGreaterThan(reset.Marker!.Value + _leaseMicroseconds);
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling, "re-seeding has not finished");
        (await Scope.GenerationAsync()).IsFlagged.Should().BeTrue();

        store.Reseeded(store.ReseedPassStarting());
        var cleared = await ClaimAsync(store);

        cleared.Mode.Should().Be("clear");
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        (await Scope.GenerationAsync()).IsFlagged.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "SCN-509")]
    public async Task ASecondFlushDuringTheWait_IsDetectedAgain_AndTheWaitCountsFromTheLastStart()
    {
        // A minute, passed on the stores' clock offset half a wait at a time, so each call lands where the test puts it.
        var leaseDuration = TimeSpan.FromMinutes(1);
        var lease = RedisText.Microseconds(leaseDuration);
        using var factory = Factory();
        var store = await ResetWorkerAsync(factory, leaseDuration);
        var first = (await Scope.GenerationAsync()).Marker!.Value;
        var stale = store.ReseedPassStarting();
        store.Reseeded(stale);
        Scope.PassTime(leaseDuration / 2);

        await Scope.RemoveGenerationAsync();
        var detected = await ClaimAsync(store);
        var second = await Scope.GenerationAsync();
        store.Reseeded(stale);
        Scope.PassTime(leaseDuration / 2);
        var waited = await ClaimUntilAsync(store, c => c.Time >= first + lease);
        store.Reseeded(store.ReseedPassStarting());
        List<(long Time, string Mode)> calls = [await ClaimAsync(store)];
        Scope.PassTime(leaseDuration / 2);
        calls.AddRange(await ClaimUntilReadyAsync(store));

        detected.Mode.Should().Be("read");
        second.Should().Be(new GenerationHash(detected.Time, detected.Time, detected.Time), "the second flush is replaced as the first was");
        _logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Select(e => e.Value("Marker")).Should().Equal(first, detected.Time);
        waited.Should().AllSatisfy(c => c.Mode.Should().Be("read", "neither the first start's wait nor a pass stamped before the second start ends it"));
        calls.Where(c => c.Mode == "clear").Should().ContainSingle().Which.Time.Should().BeGreaterThanOrEqualTo(detected.Time + lease);
        calls.Where(c => c.Time < detected.Time + lease).Should().NotBeEmpty().And.AllSatisfy(
            c => c.Mode.Should().Be("read", "re-seeded for the second start, the node still waits a LeaseDuration from that start, not from the first"));
        (await Scope.GenerationAsync()).Should().Be(second with { Reconciling = null });
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-530")]
    public async Task AnotherValueFlaggedDuringTheWait_IsLeftAlone_AndJoined_WhichRestartsTheWait()
    {
        // A minute, passed on the stores' clock offset, so the join reads the other value inside the first wait.
        var leaseDuration = TimeSpan.FromMinutes(1);
        using var factory = Factory();
        var store = await ResetWorkerAsync(factory, leaseDuration);
        var first = (await Scope.GenerationAsync()).Marker!.Value;
        store.Reseeded(store.ReseedPassStarting());
        var another = first + 10;
        await Scope.WriteGenerationAsync(another, another, another);

        var joined = await ClaimAsync(store);
        store.Reseeded(store.ReseedPassStarting());
        Scope.PassTime(leaseDuration);
        var calls = await ClaimUntilReadyAsync(store);

        joined.Mode.Should().Be("read");
        _logs.Entries.Where(e => e.EventId.Name == "StoreReconciliationJoined").Should().ContainSingle().Which.Value("Marker").Should().Be(another);
        _logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().ContainSingle("joining another node's value reports nothing");
        calls.Where(c => c.Mode == "clear").Should().ContainSingle().Which.Time.Should().BeGreaterThanOrEqualTo(joined.Time + RedisText.Microseconds(leaseDuration));
        (await Scope.GenerationAsync()).Should().Be(new GenerationHash(another, null, another), "the node cleared the value it joined, not its own");
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    public async Task AFlagAnotherNodeAlreadyCleared_IsLeftAsItIs_AndTheStoreBecomesReady()
    {
        using var factory = Factory();
        var store = await ResetWorkerAsync(factory);
        var reset = await Scope.GenerationAsync();
        store.Reseeded(store.ReseedPassStarting());
        await Server.AdminDatabase.HashDeleteAsync(Scope.GenerationKey(), "reconciling");
        await UntilServerTimeAsync(reset.Marker!.Value + _leaseMicroseconds);

        var lines = await CallRecording.RecordAsync(Scope, () => store.ClaimJobAsync(Claim(), Ct));

        lines.Where(l => l.Line.IsLua && l.Line.Command is "HSET" or "HDEL").Should().BeEmpty("the clear found nothing to clear");
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
        (await Scope.GenerationAsync()).Should().Be(reset with { Reconciling = null });
        _logs.Entries.Where(e => e.EventId.Name == "StoreReconciled").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-507")]
    public async Task AClearThatFindsTheMarkerGone_ReplacesIt_InsteadOfClearing_AndTheStoreStaysReconciling()
    {
        using var factory = Factory();
        var store = await ResetWorkerAsync(factory);
        var reset = await Scope.GenerationAsync();
        store.Reseeded(store.ReseedPassStarting());
        await UntilServerTimeAsync(reset.Marker!.Value + _leaseMicroseconds);
        await Scope.RemoveGenerationAsync();

        var lines = await CallRecording.RecordAsync(Scope, () => store.ClaimJobAsync(Claim(), Ct));

        var call = CallRecording.Scripts(lines).Last(l => CallRecording.ScriptName(l) == "generation");
        Mode(call).Should().Be("clear");
        var time = CallRecording.Time(call);
        (await Scope.GenerationAsync()).Should().Be(new GenerationHash(time, time, time));
        _logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().HaveCount(2);
        _logs.Entries.Where(e => e.EventId.Name == "StoreReconciled").Should().BeEmpty();
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling, "the new reset starts a wait of its own");
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-40")]
    public async Task AStoreWithoutTheWorker_NeverClearsAFlag()
    {
        await Scope.WriteGenerationAsync(1_000, 1_000, 1_000);
        var client = Scope.CreateStore(bellhop: new BellhopOptions { LeaseDuration = _leaseDuration });
        var job = (await client.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        client.Reseeded(client.ReseedPassStarting());
        await Task.Delay(_leaseDuration * 1.2, Ct);

        var lines = await CallRecording.RecordAsync(Scope, async () =>
        {
            (await client.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
            (await client.ClaimJobByIdAsync(job, _node, _lease, Ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls);
        });

        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().NotContain("generation");
        (await Scope.GenerationAsync()).Should().Be(new GenerationHash(1_000, 1_000, 1_000));
        client.Readiness.State.Should().Be(RedisStoreState.Ready);
    }

    public void Dispose() => _logs.Dispose();

    private ILoggerFactory Factory() => LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Trace));

    private static JobClaim Claim() => new(_node, ["default"], ["PlainJob"], _lease);

    /// <summary>A worker store that saw the seeded marker, then replaced it after it went: Reconciling, not re-seeded yet.</summary>
    private async Task<RedisJobStore> ResetWorkerAsync(ILoggerFactory factory, TimeSpan? leaseDuration = null)
    {
        var store = Scope.CreateStore(loggerFactory: factory, bellhop: new BellhopOptions { LeaseDuration = leaseDuration ?? _leaseDuration });
        store.WorkerStarting();
        await ClaimAsync(store);
        await Scope.RemoveGenerationAsync();
        await ClaimAsync(store);
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        _logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().ContainSingle();
        return store;
    }

    /// <summary>
    /// One claim, which runs one generation script first: its call time and mode, and the job the claim took after it, which
    /// only a call that ended the reconciliation may take.
    /// </summary>
    private async Task<(long Time, string Mode)> ClaimAsync(RedisJobStore store)
    {
        ClaimedJob? claimed = null;
        var lines = await CallRecording.RecordAsync(Scope, async () => claimed = await store.ClaimJobAsync(Claim(), Ct));
        // A call that starts a reconciliation also records the layout version again, which LayoutRestoreTests pins.
        var calls = CallRecording.ScriptCalls(CallRecording.Sent(lines)).Where(c => c != "restore-layout").ToList();
        calls[0].Should().Be("generation", "a worker's claim reads the marker first while reconciling or idle");
        if (store.Readiness.State == RedisStoreState.Reconciling)
        {
            calls.Should().ContainSingle("a claim while reconciling reads the marker and nothing else");
        }

        if (claimed is not null)
        {
            Claimed.Add(claimed.Job.Id);
        }

        var call = CallRecording.Scripts(lines).First(l => CallRecording.ScriptName(l) == "generation");
        return (CallRecording.Time(call), Mode(call));
    }

    /// <summary>The jobs the claims that ended a reconciliation took.</summary>
    private List<JobId> Claimed { get; } = [];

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

    private Task<List<(long Time, string Mode)>> ClaimUntilReadyAsync(RedisJobStore store) =>
        ClaimUntilAsync(store, _ => store.Readiness.State == RedisStoreState.Ready);

    /// <summary>
    /// Waits in real time until the server's clock reaches <paramref name="microseconds"/>, so a call that reads TIME after
    /// it is at least that late.
    /// </summary>
    private async Task UntilServerTimeAsync(long microseconds)
    {
        while (await Server.ServerMicrosecondsAsync() < microseconds)
        {
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>The generation script's mode, its ARGV[2].</summary>
    private static string Mode(MonitorLine call) => call.Arguments[4 + int.Parse(call.Arguments[2], CultureInfo.InvariantCulture)];

    private List<int> ServerWarnings() => [.. _logs.Entries.Where(e => e.EventId.Id is 4308 or 4309 or 4310).Select(e => e.EventId.Id)];
}
