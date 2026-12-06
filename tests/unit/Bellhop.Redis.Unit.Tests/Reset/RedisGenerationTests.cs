using System.Globalization;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Storage;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Reset;

/// <summary>
/// A node's memory of the generation marker, without a server: which of a reset, a first marker and a join it takes
/// for each reply a script gives and each thing the node remembers, what it logs for each, and when its duties fall due:
/// the clear once it re-seeded for the latest start and one LeaseDuration has passed since that start, the advance once
/// RecurringReconcileInterval has passed since the last value it saw, both to the microsecond.
/// </summary>
public sealed class RedisGenerationTests : IDisposable
{
    private const long _older = 500;
    private const long _seen = 1_000;
    private const long _newer = 2_000;
    private const long _now = 1_000_000;

    private static readonly TimeSpan _leaseDuration = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _interval = TimeSpan.FromMinutes(5);
    private static readonly long _leaseMicroseconds = RedisText.Microseconds(_leaseDuration);
    private static readonly long _intervalMicroseconds = RedisText.Microseconds(_interval);

    private readonly CapturingLoggerProvider _logs = new();
    private readonly FakeReconcilingState _store = new();
    private bool _waited;

    public enum Outcome
    {
        Nothing,
        Reset,
        Initialised,
        Joined,
    }

    /// <summary>
    /// The node's memory before the read: a worker or not, the last unflagged value it saw, a flagged value it joined, and
    /// whether its store is Reconciling; then the read, and what the node does with it.
    /// </summary>
    public static TheoryData<string, bool, long?, long?, bool, long?, long?, string, Outcome, long?> Reads => new()
    {
        { "a worker that saw none reads an unflagged marker", true, null, null, false, _seen, null, "", Outcome.Nothing, _seen },
        { "a worker that saw none finds no marker its script left as it is", true, null, null, false, null, null, "", Outcome.Nothing, null },
        { "a worker that saw none wrote the first marker", true, null, null, false, 0, 0, "initialised", Outcome.Initialised, 0 },
        { "a worker that saw none reads a flagged marker", true, null, null, false, _newer, _newer, "", Outcome.Joined, _newer },
        { "a worker that saw a value replaced the marker", true, _seen, null, false, _newer, _newer, "reset", Outcome.Reset, _newer },
        { "a worker that saw a value reads a newer flagged one", true, _seen, null, false, _newer, _newer, "", Outcome.Joined, _newer },
        { "a worker that saw a value reads it flagged", true, _seen, null, false, _seen, _seen, "", Outcome.Joined, _seen },
        { "a worker that saw a value reads an older flagged one from a crossed reply", true, _seen, null, false, _older, _older, "", Outcome.Nothing, _seen },
        { "a worker that saw a value reads a newer unflagged one", true, _seen, null, false, _newer, null, "", Outcome.Nothing, _newer },
        { "a worker that saw a value reads it again", true, _seen, null, false, _seen, null, "", Outcome.Nothing, _seen },
        { "a worker that saw a value reads an older unflagged one from a crossed reply", true, _seen, null, false, _older, null, "", Outcome.Nothing, _seen },
        { "a reconciling worker reads the value it reconciles", true, null, _seen, true, _seen, _seen, "", Outcome.Nothing, _seen },
        { "a reconciling worker reads another value flagged", true, null, _seen, true, _newer, _newer, "", Outcome.Joined, _newer },
        { "a reconciling worker replaced the marker after a second flush", true, null, _seen, true, _newer, _newer, "reset", Outcome.Reset, _newer },
        { "a reconciling worker reads the value it reconciles unflagged", true, null, _seen, true, _seen, null, "", Outcome.Nothing, _seen },
        { "a worker that reconnected while reconciling reads the value again", true, null, _seen, false, _seen, _seen, "", Outcome.Joined, _seen },
        { "a worker that finished a value reads it flagged again after a rollback", true, null, _seen, false, _seen, _seen, "", Outcome.Joined, _seen },
        { "a client that saw a value reads a newer flagged one", false, _seen, null, false, _newer, _newer, "", Outcome.Nothing, _newer },
        { "a client that saw a value finds no marker", false, _seen, null, false, null, null, "", Outcome.Nothing, _seen },
        { "a client that saw none reads a flagged marker", false, null, null, false, _seen, _seen, "", Outcome.Nothing, _seen },
        { "a client that saw a value reads an older one", false, _seen, null, false, _older, null, "", Outcome.Nothing, _seen },
    };

    [Theory]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "REQ-530")]
    [Trait("Req", "REQ-529")]
    [Trait("Req", "REQ-40")]
    [MemberData(nameof(Reads))]
    public void Observe_TakesTheOneRuleThatApplies_AndRemembersTheLatestValue(
        string memory, bool worker, long? seen, long? reconciling, bool storeReconciling, long? marker, long? flag, string wrote, Outcome expected, long? lastSeen)
    {
        var generation = Remembering(worker, seen, reconciling);
        var read = Read(marker, flag, wrote == "reset", wrote == "initialised");

        _store.State = storeReconciling ? RedisStoreState.Reconciling : RedisStoreState.Ready;

        var started = generation.Observe(read, _now, generation.Arguments());

        started.Should().Be(expected != Outcome.Nothing, memory);
        generation.LastSeen.Should().Be(lastSeen, memory);
        _store.State.Should().Be(
            started || storeReconciling ? RedisStoreState.Reconciling : RedisStoreState.Ready, "a start makes the store Reconciling, and nothing else moves it");
        if (started)
        {
            generation.Reconciling.Should().Be(read.Marker, "the node reconciles the value it started re-seeding for");
        }

        var logged = Logged();
        switch (expected)
        {
            case Outcome.Reset:
                var reset = logged.Should().ContainSingle(memory).Which;
                (reset.EventId.Id, reset.EventId.Name, reset.Level).Should().Be((4315, "StoreWasReset", LogLevel.Error));
                reset.Value("Namespace").Should().Be("orders");
                reset.Value("LastSeen").Should().Be(seen ?? reconciling ?? 0);
                reset.Value("Marker").Should().Be(read.Marker);
                reset.Value("Wait").Should().Be(_leaseDuration);
                break;
            case Outcome.Initialised:
                var initialised = logged.Should().ContainSingle(memory).Which;
                (initialised.EventId.Id, initialised.EventId.Name, initialised.Level).Should().Be((4316, "StoreInitialised", LogLevel.Information));
                initialised.Value("Wait").Should().Be(_leaseDuration);
                break;
            case Outcome.Joined:
                var joined = logged.Should().ContainSingle(memory).Which;
                (joined.EventId.Id, joined.EventId.Name, joined.Level).Should().Be((4317, "StoreReconciliationJoined", LogLevel.Information));
                joined.Value("Marker").Should().Be(read.Marker);
                break;
            default:
                logged.Should().BeEmpty(memory);
                break;
        }
    }

    [Fact]
    [Trait("Req", "REQ-523")]
    public void AReset_IsRemembered_AndLoggedAsStateLostRightAfterStoreWasReset_ANewerResetReplacingIt_AndAnOlderOneNot()
    {
        var generation = Remembering(worker: true, _seen, reconciling: null);
        generation.RememberedReset.Should().BeNull("nothing was reset yet");

        generation.Observe(Read(_newer, _newer, reset: true), _now, generation.Arguments()).Should().BeTrue();

        generation.RememberedReset.Should().Be(_newer);
        var logged = _logs.Entries.ToList();
        logged.Select(e => e.EventId.Id).Should().Equal(4315, 4320);
        var lost = logged[1];
        (lost.EventId.Name, lost.Level).Should().Be(("StoreResetStateLost", LogLevel.Error));
        lost.Value("Namespace").Should().Be("orders");
        lost.Value("ResetAt").Should().Be(RedisText.Time(_newer));

        generation.Observe(Read(_newer + 5, _newer + 5, reset: true), _now + 1, generation.Arguments()).Should().BeTrue();
        generation.RememberedReset.Should().Be(_newer + 5, "a newer reset replaces the one remembered");

        generation.Observe(Read(_newer + 2, _newer + 2, reset: true), _now + 2, generation.Arguments());
        generation.RememberedReset.Should().Be(_newer + 5, "a reply that crossed the newer one does not take its place");
    }

    [Theory]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "REQ-530")]
    [InlineData("initialised")]
    [InlineData("joined")]
    public void AFirstMarkerOrAJoin_RemembersNoReset_AndLogsNoStateLost(string start)
    {
        var generation = Remembering(worker: true, start == "joined" ? _seen : null, reconciling: null);

        generation.Observe(start == "joined" ? Read(_newer, _newer) : Read(0, 0, initialised: true), _now, generation.Arguments()).Should().BeTrue();

        generation.RememberedReset.Should().BeNull();
        _logs.Entries.Should().NotContain(e => e.EventId.Id == 4320);
    }

    [Fact]
    [Trait("Req", "REQ-523")]
    [Trait("Req", "REQ-532")]
    public void ForgetReset_ForgetsOnlyTheResetStillRemembered()
    {
        var generation = Remembering(worker: true, _seen, reconciling: null);
        generation.Observe(Read(_newer, _newer, reset: true), _now, generation.Arguments());

        generation.ForgetReset(_newer - 1).Should().BeFalse("a reset detected since the record was read is kept");
        generation.RememberedReset.Should().Be(_newer);

        generation.ForgetReset(_newer).Should().BeTrue();
        generation.RememberedReset.Should().BeNull();
        generation.ForgetReset(_newer).Should().BeFalse("it is forgotten once");
    }

    [Fact]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-509")]
    public void EachRuleThatApplies_StartsANewEpoch_AndAPassStampedBeforeIt_DoesNotCountAsReseeded()
    {
        var generation = Remembering(worker: true, _seen, reconciling: null);
        var first = generation.ReseedPassStarting();

        generation.Observe(Read(_newer, _newer, reset: true), _now, generation.Arguments()).Should().BeTrue();
        var second = generation.ReseedPassStarting();
        generation.Reseeded(first);

        second.Should().BeGreaterThan(first, "the reset started a new epoch");
        generation.ClearDue(_now + (10 * _leaseMicroseconds)).Should().BeNull("the pass began before the reset, so it re-seeded nothing of it");

        generation.Reseeded(second);

        generation.ClearDue(_now + _leaseMicroseconds).Should().Be((_newer, second));
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    public void ClearDue_IsNull_UntilTheNodeReseeded_WhateverTimeHasPassed()
    {
        var generation = Remembering(worker: true, seen: null, _seen);
        var start = _now - 1;

        generation.ClearDue(start + _leaseMicroseconds).Should().BeNull();
        generation.ClearDue(start + (1_000 * _leaseMicroseconds)).Should().BeNull("re-seeding has not finished");
    }

    [Theory]
    [Trait("Req", "REQ-509")]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public void ClearDue_FallsDue_ExactlyOneLeaseDurationAfterTheStart_OnceReseeded(long offset, bool due)
    {
        var generation = New();
        generation.WorkerStarting();
        generation.Observe(Read(_seen, _seen), _now, generation.Arguments()).Should().BeTrue();
        generation.Reseeded(generation.ReseedPassStarting());

        var clear = generation.ClearDue(_now + _leaseMicroseconds + offset);

        if (due)
        {
            clear.Should().Be((_seen, generation.ReseedPassStarting()));
        }
        else
        {
            clear.Should().BeNull("one microsecond is still to pass");
        }
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-507")]
    public void ASecondStart_RestartsTheWait_FromItsOwnTime_AndNeedsItsOwnReseeding()
    {
        var generation = New();
        generation.WorkerStarting();
        generation.Observe(Read(_seen, _seen), _now, generation.Arguments());
        generation.Reseeded(generation.ReseedPassStarting());
        var later = _now + (_leaseMicroseconds / 2);

        generation.Observe(Read(_newer, _newer, reset: true), later, generation.Arguments()).Should().BeTrue();

        generation.ClearDue(_now + _leaseMicroseconds).Should().BeNull("the second start's re-seeding has not finished");
        generation.Reseeded(generation.ReseedPassStarting());
        generation.ClearDue(_now + _leaseMicroseconds).Should().BeNull("the wait counts from the last start");
        generation.ClearDue(later + _leaseMicroseconds - 1).Should().BeNull();
        generation.ClearDue(later + _leaseMicroseconds)!.Value.Value.Should().Be(_newer);
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    public void Finish_OfTheLatestEpoch_MakesTheStoreReady_AndLogsTheValue()
    {
        var generation = Remembering(worker: true, seen: null, _seen);
        generation.Reseeded(generation.ReseedPassStarting());
        var due = generation.ClearDue(_now + _leaseMicroseconds)!.Value;

        generation.Finish(due.Epoch).Should().BeTrue();

        _store.State.Should().Be(RedisStoreState.Ready);
        var reconciled = Logged().Should().ContainSingle().Which;
        (reconciled.EventId.Id, reconciled.EventId.Name, reconciled.Level).Should().Be((4318, "StoreReconciled", LogLevel.Information));
        reconciled.Value("Marker").Should().Be(_seen);
        generation.Finish(due.Epoch).Should().BeFalse("the store is no longer Reconciling");
        Logged().Should().ContainSingle("a store that is not Reconciling logs no second end");
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-530")]
    public void Finish_AfterAnotherStart_KeepsTheStoreReconciling_AndLogsNoEnd()
    {
        var generation = Remembering(worker: true, seen: null, _seen);
        generation.Reseeded(generation.ReseedPassStarting());
        var due = generation.ClearDue(_now + _leaseMicroseconds)!.Value;

        generation.Observe(Read(_newer, _newer), _now + _leaseMicroseconds, generation.Arguments()).Should().BeTrue("the clear's read found another value flagged");

        generation.Finish(due.Epoch).Should().BeFalse("the join started another reconciliation");
        _store.State.Should().Be(RedisStoreState.Reconciling);
        Logged().Select(e => e.EventId.Name).Should().Equal("StoreReconciliationJoined");
    }

    [Fact]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-530")]
    public async Task AReplyTakenInWhileAResetStartsReseeding_WaitsForTheStoreToBeReconciling_AndDoesNotJoinTheResetsValue()
    {
        var generation = Remembering(worker: true, _seen, reconciling: null);
        var behind = generation.Arguments();
        var other = InterleaveOnNextSwitch(() => generation.Observe(Read(_newer, _newer), _now, behind));

        generation.Observe(Read(_newer, _newer, reset: true), _now, generation.Arguments()).Should().BeTrue();

        (await other).Should().BeFalse("the reply that ran just after the reset reads the value this node now reconciles");
        WaitedForTheLock.Should().BeTrue("the second reply was taken in only once the first had made the store Reconciling");
        _store.State.Should().Be(RedisStoreState.Reconciling);
        Logged().Select(e => e.EventId.Name).Should().Equal("StoreWasReset");
        generation.Reconciling.Should().Be(_newer);
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-507")]
    public async Task AResetTakenInWhileTheStoreLeavesReconciling_WaitsForTheEnd_ThenMakesTheStoreReconcilingAgain()
    {
        var generation = Remembering(worker: true, seen: null, _seen);
        generation.Reseeded(generation.ReseedPassStarting());
        var due = generation.ClearDue(_now + _leaseMicroseconds)!.Value;
        var stamp = generation.Arguments();
        var reset = InterleaveOnNextSwitch(() => generation.Observe(Read(_newer, _newer, reset: true), _now + _leaseMicroseconds, stamp));

        generation.Finish(due.Epoch).Should().BeTrue("no other start came before the end");

        (await reset).Should().BeTrue();
        WaitedForTheLock.Should().BeTrue("the reset was taken in only once the store had become Ready");
        _store.State.Should().Be(RedisStoreState.Reconciling, "the reset that came after the end starts a reconciliation of its own");
        Logged().Select(e => e.EventId.Name).Should().BeEquivalentTo(["StoreReconciled", "StoreWasReset"], "each is logged after the lock, so in either order");
        generation.Reconciling.Should().Be(_newer);
        generation.ClearDue(_now + (2 * _leaseMicroseconds)).Should().BeNull("the new start needs its own re-seeding");
    }

    [Fact]
    [Trait("Req", "REQ-530")]
    [Trait("Req", "REQ-509")]
    public void AFlaggedReplyStampedBeforeTheEnd_OfTheValueFinished_DoesNotJoinIt_ButACallStampedAfterTheEndDoes()
    {
        var generation = Remembering(worker: true, seen: null, _seen);
        generation.Reseeded(generation.ReseedPassStarting());
        var due = generation.ClearDue(_now + _leaseMicroseconds)!.Value;
        var crossing = generation.Arguments();
        generation.Finish(due.Epoch).Should().BeTrue();
        var after = generation.Arguments();

        generation.Observe(Read(_seen, _seen), _now + _leaseMicroseconds, crossing).Should().BeFalse("its script ran before the clear, which removed that flag");

        _store.State.Should().Be(RedisStoreState.Ready);
        generation.ReseedPassStarting().Should().Be(due.Epoch, "no reconciliation started");
        Logged().Select(e => e.EventId.Name).Should().Equal("StoreReconciled");
        generation.Observe(Read(_seen, _seen), _now + _leaseMicroseconds, after).Should().BeTrue("the value flagged again after the end is a rollback, which the next call joins");
        _store.State.Should().Be(RedisStoreState.Reconciling);
        Logged().Select(e => e.EventId.Name).Should().Equal("StoreReconciled", "StoreReconciliationJoined");
    }

    [Fact]
    [Trait("Req", "REQ-530")]
    public void AFlaggedReplyStampedBeforeTheEnd_StillJoinsAnotherValue()
    {
        var generation = Remembering(worker: true, seen: null, _seen);
        generation.Reseeded(generation.ReseedPassStarting());
        var due = generation.ClearDue(_now + _leaseMicroseconds)!.Value;
        var crossing = generation.Arguments();
        generation.Finish(due.Epoch).Should().BeTrue();

        generation.Observe(Read(_newer, _newer), _now + _leaseMicroseconds, crossing).Should().BeTrue("a newer value flagged is another reset, whenever the call was stamped");

        generation.Reconciling.Should().Be(_newer);
    }

    [Theory]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-528")]
    [Trait("Req", "REQ-530")]
    [InlineData("reset")]
    [InlineData("initialised")]
    public void AFlaggedReplyTakenInBeforeTheReplyOfTheCallThatWroteTheValue_LeavesItToThatReply_WhichReportsTheWrite(string wrote)
    {
        var generation = Remembering(worker: true, wrote == "reset" ? _seen : null, reconciling: null);
        var value = wrote == "reset" ? _newer : 0;
        var writer = generation.Arguments();
        var behind = generation.Arguments();
        generation.Sending(writer);
        generation.Sending(behind);

        generation.Observe(Read(value, value), _now, behind).Should().BeFalse("the other call out may have written the value");
        generation.Settled(behind);

        _store.State.Should().Be(RedisStoreState.Ready);
        generation.Observe(Read(value, value, wrote == "reset", wrote == "initialised"), _now, writer).Should().BeTrue();
        generation.Settled(writer);
        _store.State.Should().Be(RedisStoreState.Reconciling);
        Logged().Select(e => e.EventId.Name).Should().Equal(wrote == "reset" ? "StoreWasReset" : "StoreInitialised");
    }

    [Fact]
    [Trait("Req", "REQ-507")]
    public void StoreWasReset_NamesTheValueTheCallSent_NotOneTakenInSince()
    {
        var generation = Remembering(worker: true, _seen, reconciling: null);
        var older = generation.Arguments();
        var behind = generation.Arguments();
        generation.Sending(older);
        generation.Sending(behind);
        generation.Observe(Read(_newer, _newer), _now, behind).Should().BeFalse();
        generation.LastSeen.Should().Be(_newer, "the reply behind the reset showed the new value");

        generation.Observe(Read(_newer, _newer, reset: true), _now, older).Should().BeTrue();

        var reset = Logged().Should().ContainSingle().Which;
        reset.EventId.Name.Should().Be("StoreWasReset");
        reset.Value("LastSeen").Should().Be(_seen, "the script found the marker gone against the value the call sent");
        reset.Value("Marker").Should().Be(_newer);
    }

    [Fact]
    [Trait("Req", "REQ-530")]
    public void FlaggedRepliesOfCallsOutTogether_AreJoinedByTheLastOneTakenIn_WhenNoneOfThemWroteTheValue()
    {
        var generation = Remembering(worker: true, _seen, reconciling: null);
        var first = generation.Arguments();
        var second = generation.Arguments();
        var third = generation.Arguments();
        generation.Sending(first);
        generation.Sending(second);
        generation.Sending(third);

        generation.Observe(Read(_newer, _newer), _now, second).Should().BeFalse();
        generation.Observe(Read(_newer, _newer), _now, third).Should().BeFalse();
        generation.Observe(Read(_newer, _newer), _now, first).Should().BeTrue("no other call that may have written the value is out");

        Logged().Select(e => e.EventId.Name).Should().Equal("StoreReconciliationJoined");
        generation.LastSeen.Should().Be(_newer);
    }

    [Fact]
    [Trait("Req", "REQ-530")]
    public void AFlaggedReplyLeftToACallThatFailed_IsJoinedByTheNextCall()
    {
        var generation = Remembering(worker: true, _seen, reconciling: null);
        var failing = generation.Arguments();
        var behind = generation.Arguments();
        generation.Sending(failing);
        generation.Sending(behind);
        generation.Observe(Read(_newer, _newer), _now, behind).Should().BeFalse();
        generation.Settled(behind);

        generation.Settled(failing);
        var next = generation.Arguments();
        generation.Sending(next);

        next.Seen.Should().Be(_newer, "the reply left to the other call still showed the node the new value");
        generation.Observe(Read(_newer, _newer), _now, next).Should().BeTrue();
        Logged().Select(e => e.EventId.Name).Should().Equal("StoreReconciliationJoined");
    }

    [Fact]
    [Trait("Req", "REQ-530")]
    public void AFlaggedReply_DoesNotWaitForACallThatCannotHaveWrittenTheValue()
    {
        var generation = New();
        generation.Observe(Read(_seen), _now - 2, generation.Arguments());
        var client = generation.Arguments();
        generation.Sending(client);
        generation.WorkerStarting();
        var reader = generation.Arguments();
        generation.Sending(reader);
        generation.Observe(Read(_newer), _now - 1, generation.Arguments());
        var after = generation.Arguments();
        generation.Sending(after);

        generation.Observe(Read(_newer, _newer), _now, reader).Should().BeTrue(
            "a client's call writes no marker, and a call sent once the node saw the value replaces no marker as new as it");
    }

    [Theory]
    [Trait("Req", "REQ-527")]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public void AdvanceDue_FallsDue_ExactlyOneIntervalAfterTheLastValueSeen(long offset, bool due)
    {
        var generation = Remembering(worker: true, _seen, reconciling: null);

        var advance = generation.AdvanceDue(_seen + _intervalMicroseconds + offset);

        advance.Should().Be(due ? _seen : null);
    }

    [Fact]
    [Trait("Req", "REQ-527")]
    [Trait("Req", "REQ-40")]
    public void AdvanceDue_IsNull_BeforeAnyValueWasSeen_AndAlwaysOnANodeWithoutTheWorker()
    {
        var worker = Remembering(worker: true, seen: null, reconciling: null);
        var client = Remembering(worker: false, _seen, reconciling: null);

        worker.AdvanceDue(long.MaxValue / 2).Should().BeNull("a node that saw no value has none to advance from");
        client.AdvanceDue(_seen + (1_000 * _intervalMicroseconds)).Should().BeNull("only a worker advances the marker");
    }

    [Fact]
    [Trait("Req", "REQ-509")]
    [Trait("Req", "REQ-40")]
    public void ClearDue_IsAlwaysNull_OnANodeWithoutTheWorker()
    {
        var client = Remembering(worker: false, _seen, reconciling: null);
        client.Reseeded(client.ReseedPassStarting());

        client.Observe(Read(_newer, _newer), _now, client.Arguments()).Should().BeFalse("a client never joins");
        client.ClearDue(_now + (1_000 * _leaseMicroseconds)).Should().BeNull();
        client.Reconciling.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-507")]
    [Trait("Req", "REQ-40")]
    public void Arguments_StampTheLastValueSeen_TheWorkerFlag_AndTheTurn_InTheOrderOfTheCalls()
    {
        var generation = New();

        generation.Arguments().Should().Be(new RedisGenerationStamp(1, null, false, 0));
        generation.Observe(Read(_seen), _now, generation.Arguments());
        generation.Arguments().Should().Be(new RedisGenerationStamp(3, _seen, false, 0), "a client remembers what it reads but never writes");
        generation.WorkerStarting();
        generation.IsWorker.Should().BeTrue();
        generation.Arguments().Should().Be(new RedisGenerationStamp(4, _seen, true, 0));
        generation.Observe(Read(_newer, _newer), _now, generation.Arguments()).Should().BeTrue();
        generation.Arguments().Should().Be(new RedisGenerationStamp(6, _newer, true, 1), "a start is a turn");
    }

    [Theory]
    [Trait("Req", "REQ-526")]
    [InlineData("", "", "", "", null, null, false, false, true)]
    [InlineData("7", "", "7", "", 7L, null, false, false, false)]
    [InlineData("7", "7", "7", "", 7L, 7L, false, false, true)]
    [InlineData("8", "7", "7", "", 8L, 7L, false, false, false)]
    [InlineData("9", "9", "9", "reset", 9L, 9L, true, false, true)]
    [InlineData("0", "0", "5", "initialised", 0L, 0L, false, true, true)]
    public void From_ReadsTheGenerationPartsReply_AndPausesWhileTheMarkerIsMissingOrFlagged(
        string marker, string reconciling, string lastReset, string wrote, long? value, long? flag, bool reset, bool initialised, bool paused)
    {
        var read = RedisGenerationRead.From(RedisResult.Create(new RedisValue[] { marker, reconciling, lastReset, wrote }));

        read.Should().Be(new RedisGenerationRead(value, flag, reset, initialised, lastReset == "" ? null : long.Parse(lastReset, CultureInfo.InvariantCulture)));
        read.Paused.Should().Be(paused);
        read.Flagged.Should().Be(value is not null && value == flag);
    }

    [Fact]
    [Trait("Req", "REQ-526")]
    public void From_RefusesAReplyThatIsNoGenerationRead()
    {
        FluentActions.Invoking(() => RedisGenerationRead.From(RedisResult.Create((RedisValue)"OK")))
            .Should().Throw<InvalidOperationException>().WithMessage("*no generation read*");
        FluentActions.Invoking(() => RedisGenerationRead.From(RedisResult.Create(new RedisValue[] { "1", "", "" })))
            .Should().Throw<InvalidOperationException>();
    }

    private static RedisGenerationRead Read(long? marker, long? reconciling = null, bool reset = false, bool initialised = false) =>
        new(marker, reconciling, reset, initialised);

    /// <summary>
    /// A node that saw <paramref name="seen"/> unflagged, then joined <paramref name="reconciling"/> flagged, with nothing
    /// logged so far.
    /// </summary>
    private RedisGeneration Remembering(bool worker, long? seen, long? reconciling)
    {
        var generation = New();
        if (worker)
        {
            generation.WorkerStarting();
        }

        if (seen is { } value)
        {
            generation.Observe(Read(value), _now - 2, generation.Arguments()).Should().BeFalse();
        }

        if (reconciling is { } flagged)
        {
            generation.Observe(Read(flagged, flagged), _now - 1, generation.Arguments()).Should().BeTrue();
        }

        _logs.Entries.Clear();
        return generation;
    }

    public void Dispose() => _logs.Dispose();

    /// <summary>Whether the reply <see cref="InterleaveOnNextSwitch"/> ran was still waiting when the switch went on.</summary>
    private bool WaitedForTheLock => _waited;

    private RedisGeneration New() => new(_logs.CreateLogger("generation"), "orders", _leaseDuration, _interval, _store);

    /// <summary>
    /// Takes in another reply on another thread from inside the next switch of the store's state, which runs under the
    /// generation's lock, and gives it a tenth of a second there in which it would finish were it not held by the lock.
    /// </summary>
    private Task<bool> InterleaveOnNextSwitch(Func<bool> observe)
    {
        var ct = TestContext.Current.CancellationToken;
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _store.Switching = () =>
        {
            _store.Switching = null;
            var started = false;
            var other = Task.Run(
                () =>
                {
                    Volatile.Write(ref started, true);
                    return observe();
                },
                ct);
            SpinWait.SpinUntil(() => Volatile.Read(ref started), TimeSpan.FromSeconds(10)).Should().BeTrue("the other reply's thread starts");
            _waited = !SpinWait.SpinUntil(() => other.IsCompleted, TimeSpan.FromMilliseconds(100));
            _ = other.ContinueWith(
                t =>
                {
                    if (t.Exception is { } exception)
                    {
                        result.SetException(exception.InnerExceptions);
                    }
                    else
                    {
                        result.SetResult(t.Result);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        };

        return result.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
    }

    private List<LogEntry> Logged() => [.. _logs.Entries.Where(e => e.EventId.Id is >= 4315 and <= 4318)];
}
