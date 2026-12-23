using Bellhop.Jobs;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// Every script that reads the generation marker, called through the store: a worker's script that finds the marker
/// missing or older than the value its node saw replaces it in that same call, a worker's script on a node that saw none
/// writes the first marker in that same call, a script of a node without the worker writes nothing, and in each case the
/// script's own effect waits: it claims nothing, triggers nothing and creates or starts no occurrence, while renewals and
/// completions go on.
/// </summary>
public sealed class GenerationMarkerScriptTests(RedisServer server) : RedisTest(server)
{
    private const string _node = "node-1";
    private const string _recurring = "nightly-sync";
    private const long _earlier = 60_000_000;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    private static readonly string[] _operations =
        ["claim next", "claim by id", "renew lease", "end runs", "trigger", "create occurrence", "start occurrences", "idle claim"];

    private static readonly string[] _losses = ["missing", "older", "older flagged"];

    public static TheoryData<string, string> OperationsAndLosses => new(_operations.SelectMany(o => _losses.Select(l => (o, l))));

    public static TheoryData<string, string> OperationsAndPauses => new(_operations.SelectMany(o => new[] { (o, "missing"), (o, "older flagged") }));

    public static TheoryData<string> AllOperations => new(_operations);

    [Theory]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "TECH-130")]
    [MemberData(nameof(OperationsAndLosses))]
    public async Task AWorkersScript_ThatFindsTheMarkerMissingOrOlder_AfterItsNodeSawOne_ReplacesItInTheSameCall_AndItsEffectWaits(string operation, string loss)
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var helper = Scope.CreateStore();
        var prepared = await PrepareAsync(operation, helper);
        var store = Scope.CreateStore(loggerFactory: factory);
        store.WorkerStarting();
        await IdleClaimAsync(store);
        var seen = (await Scope.GenerationAsync()).Marker!.Value;
        store.Generation.LastSeen.Should().Be(seen);
        await LoseAsync(loss, seen);

        var lines = await CallRecording.RecordAsync(Scope, () => ActAsync(operation, store, prepared));

        var write = WriteOf(lines, operation);
        var callTime = CallRecording.Time(lines[write.Parent].Line);
        (await Scope.GenerationAsync()).Should().Be(new GenerationHash(callTime, callTime, callTime), "the server's time is both the value and the last reset, flagged");
        callTime.Should().BeGreaterThan(seen);
        store.Generation.LastSeen.Should().Be(callTime);
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        var reset = logs.Entries.Where(e => e.EventId.Id is >= 4315 and <= 4318).Should().ContainSingle().Which;
        (reset.EventId.Name, reset.Level).Should().Be(("StoreWasReset", LogLevel.Error));
        reset.Value("LastSeen").Should().Be(seen);
        reset.Value("Marker").Should().Be(callTime);
        var recorded = ResetWrites(lines);
        recorded.Select(l => l.Line.Command).Should().Equal("HSET", "HDEL");
        recorded.Should().AllSatisfy(l => l.Parent.Should().Be(write.Parent, "the reset is recorded in the same script call as the replacement"));
        recorded[0].Line.Arguments.Skip(2).Should().Equal("state", "unacknowledged", "reset", callTime.ToString(System.Globalization.CultureInfo.InvariantCulture));
        (await Scope.ResetAsync()).Should().Be(ResetHash.Unacknowledged(callTime));
        await ShouldHaveWaitedAsync(operation, helper, prepared);
    }

    [Theory]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "TECH-130")]
    [MemberData(nameof(AllOperations))]
    public async Task AWorkersScript_ThatFindsTheMarkerMissing_OnANodeThatSawNone_WritesTheFirstMarkerInTheSameCall_AndItsEffectWaits(string operation)
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var helper = Scope.CreateStore();
        var prepared = await PrepareAsync(operation, helper);
        await Scope.RemoveGenerationAsync();
        var store = Scope.CreateStore(loggerFactory: factory);
        store.WorkerStarting();

        var lines = await CallRecording.RecordAsync(Scope, () => ActAsync(operation, store, prepared));

        var write = WriteOf(lines, operation);
        var callTime = CallRecording.Time(lines[write.Parent].Line);
        (await Scope.GenerationAsync()).Should().Be(new GenerationHash(0, 0, callTime), "the first marker has the lowest value and the server's time as its last reset");
        store.Generation.LastSeen.Should().Be(0);
        store.Readiness.State.Should().Be(RedisStoreState.Reconciling);
        var initialised = logs.Entries.Where(e => e.EventId.Id is >= 4315 and <= 4318).Should().ContainSingle().Which;
        (initialised.EventId.Name, initialised.Level).Should().Be(("StoreInitialised", LogLevel.Information));
        ResetWrites(lines).Should().BeEmpty("a first marker records no reset");
        (await Scope.KeysAsync()).Should().NotContain(k => k.EndsWith(":reset", StringComparison.Ordinal), "a new server records no unacknowledged reset");
        await ShouldHaveWaitedAsync(operation, helper, prepared);
    }

    [Theory]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "SCN-506")]
    [Trait("Req", "REQ-523")]
    [MemberData(nameof(OperationsAndPauses))]
    public async Task AScriptOfANodeWithoutTheWorker_WritesNoMarker_AndWhileTheMarkerIsMissingOrFlagged_ItsEffectWaits(string operation, string loss)
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var helper = Scope.CreateStore();
        var prepared = await PrepareAsync(operation, helper);
        var client = Scope.CreateStore(loggerFactory: factory);
        var seenJob = (await helper.CreateJobAsync(new NewJob("PlainJob", "{}", "seen"), "client", Ct)).JobId;
        (await client.ClaimJobByIdAsync(seenJob, _node, _lease, Ct)).Claimed.Should().NotBeNull();
        var seen = (await Scope.GenerationAsync()).Marker!.Value;
        client.Generation.LastSeen.Should().Be(seen, "the client's claim script read the marker");
        await LoseAsync(loss, seen);
        var lost = await Scope.GenerationAsync();

        var lines = await CallRecording.RecordAsync(Scope, () => ActAsync(operation, client, prepared));

        GenerationWrites(lines).Should().BeEmpty("only a worker writes the marker");
        ResetWrites(lines).Should().BeEmpty("nor the reset record");
        (await Scope.GenerationAsync()).Should().Be(lost);
        client.Readiness.State.Should().Be(RedisStoreState.Ready, "a client never starts a reconciliation");
        logs.Entries.Where(e => e.EventId.Id is >= 4315 and <= 4318).Should().BeEmpty();
        await ShouldHaveWaitedAsync(operation, helper, prepared);
    }

    [Fact]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "REQ-40")]
    public async Task AClientThatFindsAnOlderUnflaggedMarker_WritesNothing_AndClaimsGoOn_UntilAWorkerDetectsTheRollback()
    {
        var client = Scope.CreateStore();
        var jobs = (await client.CreateJobsAsync([new NewJob("PlainJob", "{}", "default"), new NewJob("PlainJob", "{}", "default")], "client", Ct)).Select(c => c.JobId).ToList();
        (await client.ClaimJobByIdAsync(jobs[0], _node, _lease, Ct)).Claimed.Should().NotBeNull();
        var seen = client.Generation.LastSeen!.Value;
        await Scope.WriteGenerationAsync(seen - _earlier, null, seen - _earlier);

        var claimed = await client.ClaimJobAsync(new JobClaim(_node, ["default"], ["PlainJob"], _lease), Ct);

        claimed!.Job.Id.Should().Be(jobs[1], "only a worker's read detects a rollback; until then claims go on against the restored data");
        (await Scope.GenerationAsync()).Should().Be(new GenerationHash(seen - _earlier, null, seen - _earlier));
        client.Generation.LastSeen.Should().Be(seen);
    }

    [Theory]
    [Trait("Req", "REQ-507")]
    [InlineData(0L, false)]
    [InlineData(1L, false)]
    [InlineData(0L, true)]
    [InlineData(1L, true)]
    public async Task AWorkersScript_ThatFindsTheValueItSawOrANewerOne_ReplacesNothing(long ahead, bool flagged)
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var store = Scope.CreateStore(loggerFactory: factory);
        store.WorkerStarting();
        await IdleClaimAsync(store);
        var seen = (await Scope.GenerationAsync()).Marker!.Value;
        await Scope.WriteGenerationAsync(seen + ahead, flagged ? seen + ahead : null, seen);
        var found = await Scope.GenerationAsync();

        var lines = await CallRecording.RecordAsync(Scope, () => IdleClaimAsync(store));

        GenerationWrites(lines).Should().BeEmpty();
        (await Scope.GenerationAsync()).Should().Be(found);
        logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().BeEmpty();
        store.Generation.LastSeen.Should().Be(seen + ahead);
        store.Readiness.State.Should().Be(flagged ? RedisStoreState.Reconciling : RedisStoreState.Ready, "a flagged value no older than the one seen is joined");
    }

    [Fact]
    [Trait("Req", "REQ-507")]
    public async Task AReplacement_WhenTheServersClockIsBehindTheValueSeen_IsOneMoreThanThatValue_SoTheMarkerOnlyMovesForward()
    {
        var store = Scope.CreateStore();
        store.WorkerStarting();
        var ahead = await Server.ServerMicrosecondsAsync() + RedisText.Microseconds(TimeSpan.FromHours(1));
        await Scope.WriteGenerationAsync(ahead, null, ahead);
        await IdleClaimAsync(store);
        await Scope.RemoveGenerationAsync();

        await IdleClaimAsync(store);

        (await Scope.GenerationAsync()).Should().Be(new GenerationHash(ahead + 1, ahead + 1, ahead + 1));
        store.Generation.LastSeen.Should().Be(ahead + 1);
    }

    [Fact]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-530")]
    public async Task TwoWorkersScripts_ThatFindTheMarkerMissingAtOnce_ReplaceItOnce_AndTheOtherNodeJoinsSilently()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var stores = new[] { Scope.CreateStore(loggerFactory: factory), Scope.CreateStore(loggerFactory: factory) };
        foreach (var store in stores)
        {
            store.WorkerStarting();
            await IdleClaimAsync(store);
        }

        var seen = (await Scope.GenerationAsync()).Marker!.Value;
        await Scope.RemoveGenerationAsync();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var lines = await CallRecording.RecordAsync(Scope, async () => await Task.WhenAll(stores.Select(s => Task.Run(async () =>
        {
            await start.Task;
            await IdleClaimAsync(s);
        }, Ct)).Append(Task.Run(start.SetResult, Ct))));

        GenerationWrites(lines).Should().ContainSingle("the second script found the first one's flagged value");
        var marker = await Scope.GenerationAsync();
        marker.IsFlagged.Should().BeTrue();
        marker.Marker.Should().BeGreaterThan(seen);
        logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().ContainSingle();
        logs.Entries.Where(e => e.EventId.Name == "StoreReconciliationJoined").Should().ContainSingle();
        stores.Should().AllSatisfy(s => s.Readiness.State.Should().Be(RedisStoreState.Reconciling));
        stores.Select(s => s.Generation.LastSeen).Should().AllBeEquivalentTo(marker.Marker);
    }

    [Fact]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "REQ-530")]
    public async Task TwoWorkersStartingAtOnceOnAnEmptyServer_WriteOneFirstMarker_AndTheOtherJoinsIt_WithNoReset()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        await Scope.RemoveGenerationAsync();
        var stores = new[] { Scope.CreateStore(loggerFactory: factory), Scope.CreateStore(loggerFactory: factory) };
        foreach (var store in stores)
        {
            store.WorkerStarting();
        }

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var lines = await CallRecording.RecordAsync(Scope, async () => await Task.WhenAll(stores.Select(s => Task.Run(async () =>
        {
            await start.Task;
            await IdleClaimAsync(s);
        }, Ct)).Append(Task.Run(start.SetResult, Ct))));

        GenerationWrites(lines).Should().ContainSingle("the second script found the first marker flagged");
        (await Scope.GenerationAsync()).Should().Match<GenerationHash>(g => g.Marker == 0 && g.Reconciling == 0);
        logs.Entries.Where(e => e.EventId.Name == "StoreInitialised").Should().ContainSingle();
        logs.Entries.Where(e => e.EventId.Name == "StoreReconciliationJoined").Should().ContainSingle();
        logs.Entries.Where(e => e.EventId.Name == "StoreWasReset").Should().BeEmpty();
        stores.Should().AllSatisfy(s => s.Readiness.State.Should().Be(RedisStoreState.Reconciling));
    }

    private static Task IdleClaimAsync(RedisJobStore store) =>
        store.ClaimJobAsync(new JobClaim(_node, ["idle"], ["PlainJob"], _lease), TestContext.Current.CancellationToken);

    private async Task LoseAsync(string loss, long seen)
    {
        switch (loss)
        {
            case "missing":
                await Scope.RemoveGenerationAsync();
                break;
            case "older":
                await Scope.WriteGenerationAsync(seen - _earlier, null, seen - _earlier);
                break;
            default:
                await Scope.WriteGenerationAsync(seen - _earlier, seen - _earlier, seen - _earlier);
                break;
        }
    }

    /// <summary>The one write of the generation hash in <paramref name="lines"/>, made by the script the operation calls.</summary>
    private AttributedLine WriteOf(IReadOnlyList<AttributedLine> lines, string operation)
    {
        var write = GenerationWrites(lines).Should().ContainSingle().Which;
        write.Parent.Should().BeGreaterThanOrEqualTo(0, "the write is a script's");
        CallRecording.ScriptName(lines[write.Parent].Line).Should().Be(ScriptOf(operation), "the script whose read found the marker wrote it");
        return write;
    }

    private List<AttributedLine> ResetWrites(IReadOnlyList<AttributedLine> lines)
    {
        var key = Scope.ResetKey().ToString();
        return [.. lines.Where(l => l.Line.IsLua && CallRecording.WriteCommands.Contains(l.Line.Command) && l.Line.Arguments.Count > 1 && l.Line.Arguments[1] == key)];
    }

    private List<AttributedLine> GenerationWrites(IReadOnlyList<AttributedLine> lines)
    {
        var key = Scope.GenerationKey().ToString();
        return [.. lines.Where(l => l.Line.IsLua && l.Line.Command is "HSET" or "HDEL" or "DEL" && l.Line.Arguments.Count > 1 && l.Line.Arguments[1] == key)];
    }

    private static string ScriptOf(string operation) => operation switch
    {
        "claim next" or "claim by id" => "claim-job",
        "renew lease" => "renew-lease",
        "end runs" => "end-runs",
        "trigger" => "write-recurring",
        "create occurrence" or "start occurrences" => "decide-occurrences",
        _ => "generation",
    };

    private static async Task<Prepared> PrepareAsync(string operation, RedisJobStore helper)
    {
        switch (operation)
        {
            case "claim next" or "claim by id":
                return new Prepared((await helper.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId);
            case "renew lease" or "end runs":
                var job = (await helper.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
                return new Prepared(job, (await helper.ClaimJobByIdAsync(job, _node, _lease, Ct)).Claimed!.LeaseToken);
            case "trigger":
                var now = await helper.GetUtcNowAsync(Ct);
                var due = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero).AddMinutes(-1);
                (await helper.AddRecurringJobAsync(RecurringJob(due), Ct)).Should().BeTrue();
                return new Prepared(Due: (await helper.GetDueRecurringJobsAsync(10, Ct)).Should().ContainSingle().Subject);
            case "start occurrences":
                var later = (await helper.GetUtcNowAsync(Ct)).AddDays(1);
                (await helper.AddRecurringJobAsync(RecurringJob(new DateTimeOffset(later.UtcTicks - (later.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero)), Ct))
                    .Should().BeTrue();
                var first = (await helper.CreateOccurrenceAsync(Occurrence(), _node, Ct)).Job!;
                (await helper.CreateOccurrenceAsync(Occurrence(), _node, Ct)).Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);
                var claimed = (await helper.ClaimJobByIdAsync(first.Id, _node, _lease, Ct)).Claimed!;
                (await helper.EndRunAsync(first.Id, claimed.LeaseToken, _node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
                (await helper.AllOccurrencesAsync(_recurring, Ct)).Select(o => o.State).Should().Equal(
                    [RecurringOccurrenceState.Started, RecurringOccurrenceState.Waiting], "the waiting occurrence could start now");
                return new Prepared();
            default:
                return new Prepared();
        }
    }

    private static async Task ActAsync(string operation, RedisJobStore store, Prepared prepared)
    {
        var ct = TestContext.Current.CancellationToken;
        switch (operation)
        {
            case "claim next":
                (await store.ClaimJobAsync(new JobClaim(_node, ["default"], ["PlainJob"], _lease), ct)).Should().BeNull("claims wait");
                break;
            case "claim by id":
                (await store.ClaimJobByIdAsync(prepared.Job!, _node, _lease, ct)).Outcome.Should().Be(JobClaimByIdOutcome.ProcessingControls);
                break;
            case "renew lease":
                (await store.RenewLeaseAsync(prepared.Job!, prepared.Token!, _lease, ct)).Should().NotBeNull("a running job keeps its lease");
                break;
            case "end runs":
                (await store.EndRunAsync(prepared.Job!, prepared.Token!, _node, RunOutcome.Succeeded(), ct)).Should().NotBeNull("a running job still finishes");
                break;
            case "trigger":
                var due = prepared.Due!;
                (await store.WriteRecurringJobAsync(
                    RecurringJobWrite.Trigger(due, due.NextRunAt!.Value.AddHours(1), null, [Occurrence(due.NextRunAt)], null), _node, ct))
                    .Should().BeNull("a trigger loses while the marker is missing or flagged");
                break;
            case "create occurrence":
                await FluentActions.Awaiting(() => store.CreateOccurrenceAsync(Occurrence(), _node, ct))
                    .Should().ThrowAsync<InvalidOperationException>().WithMessage("*reconciling*");
                break;
            case "start occurrences":
                (await store.StartWaitingOccurrencesAsync(10, _node, ct)).Should().BeEmpty();
                break;
            default:
                (await store.ClaimJobAsync(new JobClaim(_node, ["idle"], ["PlainJob"], _lease), ct)).Should().BeNull();
                break;
        }
    }

    /// <summary>What the operation would have changed is as the preparation left it.</summary>
    private static async Task ShouldHaveWaitedAsync(string operation, RedisJobStore helper, Prepared prepared)
    {
        var ct = TestContext.Current.CancellationToken;
        switch (operation)
        {
            case "claim next" or "claim by id":
                (await helper.GetJobAsync(prepared.Job!, ct))!.State.Should().Be(JobState.Enqueued, "nothing is claimed");
                break;
            case "renew lease":
                (await helper.GetJobAsync(prepared.Job!, ct))!.State.Should().Be(JobState.Processing);
                break;
            case "end runs":
                (await helper.GetJobAsync(prepared.Job!, ct))!.State.Should().Be(JobState.Succeeded);
                break;
            case "trigger":
                (await helper.GetRecurringJobsAsync(ct)).Should().ContainSingle().Which.NextRunAt.Should().Be(prepared.Due!.NextRunAt, "the trigger did not land");
                (await helper.AllOccurrencesAsync(_recurring, ct)).Should().BeEmpty();
                break;
            case "create occurrence":
                (await helper.AllOccurrencesAsync(_recurring, ct)).Should().BeEmpty();
                break;
            case "start occurrences":
                (await helper.AllOccurrencesAsync(_recurring, ct)).Select(o => o.State).Should().Equal(
                    [RecurringOccurrenceState.Started, RecurringOccurrenceState.Waiting], "the waiting occurrence did not start");
                break;
        }
    }

    private static NewOccurrence Occurrence(DateTimeOffset? at = null) =>
        new(_recurring, new NewJob("PlainJob", "{}", "recurring"), OverlapPolicy.Queue, maxQueuedOccurrences: 2, at);

    private static RecurringJobRecord RecurringJob(DateTimeOffset nextRunAt) => new()
    {
        Name = _recurring,
        Origin = RecurringJobOrigin.Runtime,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = OverlapPolicy.Queue,
        MaxQueuedOccurrences = 2,
        Payload = "{}",
        NextRunAt = nextRunAt,
    };

    private sealed record Prepared(JobId? Job = null, string? Token = null, RecurringJobRecord? Due = null);
}
