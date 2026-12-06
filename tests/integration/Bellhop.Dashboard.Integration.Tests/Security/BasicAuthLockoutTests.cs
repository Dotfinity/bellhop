using Bellhop.Dashboard.Security;

namespace Bellhop.Dashboard.Tests.Security;

/// <summary>
/// One table of failed sign-ins on a fake clock: a failure at t counts the failures in (t - W, t]; the one that reaches
/// the limit locks the key until t + W; a failure refused by the lockout is not counted and does not extend it; a check
/// in flight counts against the limit; and a full table stops tracking new keys rather than growing.
/// </summary>
public sealed class BasicAuthLockoutTests
{
    private const int _max = 5;
    private const string _key = "alice";

    private static readonly TimeSpan _window = TimeSpan.FromMinutes(15);
    private static readonly DateTimeOffset _t0 = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    private readonly BasicAuthLockout _lockout = new(_max, _window, BasicAuthLockout.DefaultCapacity);

    [Fact]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "REQ-335")]
    public void FailuresWithinTheWindow_LockOnTheFifth_UntilOneWindowAfterIt()
    {
        for (var i = 0; i < _max - 1; i++)
        {
            Fail(_t0.AddMinutes(i)).Should().BeNull("failure {0} is below the limit", i + 1);
        }

        _lockout.IsLocked(_key, _t0.AddMinutes(4)).Should().BeFalse("four failures do not lock");

        var fifth = _t0.AddMinutes(4);
        Fail(fifth).Should().Be(fifth + _window);
        _lockout.IsLocked(_key, fifth).Should().BeTrue();
        _lockout.IsLocked(_key, fifth + _window - TimeSpan.FromTicks(1)).Should().BeTrue();
        _lockout.IsLocked(_key, fifth + _window).Should().BeFalse("the lockout lasts one window from the failure that began it");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "REQ-336")]
    public void AFailureExactlyOneWindowLater_NoLongerCountsTheFirst()
    {
        for (var i = 0; i < _max - 1; i++)
        {
            Fail(_t0);
        }

        Fail(_t0 + _window).Should().BeNull("a failure at t counts those in (t - W, t], so the four at t - W are out");
        _lockout.IsLocked(_key, _t0 + _window).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "REQ-336")]
    public void AFailureJustInsideTheWindow_StillCountsTheFirst()
    {
        for (var i = 0; i < _max - 1; i++)
        {
            Fail(_t0);
        }

        var last = _t0 + _window - TimeSpan.FromTicks(1);

        Fail(last).Should().Be(last + _window);
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void TheWindowSlides_SoOldFailuresDropOutOneByOne()
    {
        // At minutes 0, 5, 10 and 14; a failure at 15 drops the one at 0, and one at 16 then reaches five.
        foreach (var minute in new[] { 0, 5, 10, 14, 15 })
        {
            Fail(_t0.AddMinutes(minute)).Should().BeNull("at minute {0} the window holds fewer than five", minute);
        }

        Fail(_t0.AddMinutes(16)).Should().Be(_t0.AddMinutes(16) + _window, "minutes 5, 10, 14, 15 and 16 are within one window");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void FailuresRefusedByTheLockout_AreNotCounted_AndDoNotExtendIt()
    {
        var lockedUntil = LockAt(_t0);

        Fail(_t0.AddMinutes(1)).Should().BeNull();
        Fail(lockedUntil - TimeSpan.FromTicks(1)).Should().BeNull();
        _lockout.TryBegin(_key, _t0.AddMinutes(2), out _, out _).Should().BeFalse("a locked key reserves no check");

        _lockout.IsLocked(_key, lockedUntil).Should().BeFalse("the lockout ends when it was set to");
        Fail(lockedUntil).Should().BeNull("the refused failures were not counted, so this is the first of a new window");
        _lockout.IsLocked(_key, lockedUntil).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void ALockout_ClearsTheFailures_SoAfterItEndsOneFailureDoesNotLockAgain()
    {
        var lockedUntil = LockAt(_t0);

        Fail(lockedUntil).Should().BeNull();
        for (var i = 1; i < _max - 1; i++)
        {
            Fail(lockedUntil.AddSeconds(i)).Should().BeNull();
        }

        Fail(lockedUntil.AddSeconds(_max)).Should().Be(lockedUntil.AddSeconds(_max) + _window, "five new failures lock it again");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void FourFailures_ThenMoreThanAWindow_ThenOneMore_DoesNotLock()
    {
        for (var i = 0; i < _max - 1; i++)
        {
            Fail(_t0.AddSeconds(i));
        }

        var later = _t0.AddSeconds(_max - 2) + _window + TimeSpan.FromSeconds(1);

        Fail(later).Should().BeNull();
        _lockout.IsLocked(_key, later).Should().BeFalse();
        _lockout.TryBegin(_key, later, out var tracked, out _).Should().BeTrue("the next attempt is checked");
        tracked.Should().BeTrue();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(100)]
    [Trait("Req", "REQ-335")]
    public void TheLimit_IsTheConfiguredMaxFailures(int max)
    {
        var lockout = new BasicAuthLockout(max, _window, BasicAuthLockout.DefaultCapacity);

        for (var i = 0; i < max - 1; i++)
        {
            lockout.RecordFailure(_key, _t0, out _).Should().BeNull();
        }

        lockout.RecordFailure(_key, _t0, out _).Should().Be(_t0 + _window);
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void Keys_AreCountedApart_AndMatchedByCase()
    {
        LockAt(_t0);

        _lockout.IsLocked(_key, _t0).Should().BeTrue();
        _lockout.IsLocked("Alice", _t0).Should().BeFalse("names are matched ordinally");
        _lockout.IsLocked("bob", _t0).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void ChecksInFlight_CountAgainstTheLimit_UntilTheyEnd()
    {
        Fail(_t0);
        Fail(_t0);
        var reserved = Enumerable.Range(0, _max - 2).Select(i => _lockout.TryBegin(_key, _t0, out var tracked, out _) && tracked).ToList();

        reserved.Should().AllSatisfy(r => r.Should().BeTrue());
        _lockout.TryBegin(_key, _t0, out _, out _).Should().BeFalse("two failures and three checks in flight reach five");

        _lockout.End(_key, _t0, tracked: true, failed: false, out _).Should().BeNull("a check that passed counts nothing");
        _lockout.TryBegin(_key, _t0, out var again, out _).Should().BeTrue("its slot is free again");
        again.Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void EndOfAFailedCheck_CountsIt_AndTheOneReachingTheLimit_Locks()
    {
        for (var i = 0; i < _max - 1; i++)
        {
            Fail(_t0);
        }

        _lockout.TryBegin(_key, _t0, out var tracked, out _).Should().BeTrue();

        _lockout.End(_key, _t0.AddSeconds(1), tracked, failed: true, out _).Should().Be(_t0.AddSeconds(1) + _window);
        _lockout.IsLocked(_key, _t0.AddSeconds(1)).Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void ACheckThatFailsAfterOtherFailuresLockedTheKey_IsNoNewFailure()
    {
        for (var i = 0; i < _max - 2; i++)
        {
            Fail(_t0);
        }

        _lockout.TryBegin(_key, _t0, out var tracked, out _).Should().BeTrue();
        Fail(_t0.AddSeconds(1)).Should().BeNull();
        var lockedUntil = Fail(_t0.AddSeconds(1));

        lockedUntil.Should().Be(_t0.AddSeconds(1) + _window, "failures that needed no check, such as unreadable credentials, count at once");
        _lockout.End(_key, _t0.AddSeconds(2), tracked, failed: true, out _).Should().BeNull("the key was locked when this check ended");
        _lockout.IsLocked(_key, lockedUntil!.Value).Should().BeFalse("the lockout was not extended");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void AFullTable_TracksNoNewKey_ReportsItOncePerWindow_AndStillCountsTheKeysItHolds()
    {
        var lockout = new BasicAuthLockout(2, _window, capacity: 2);
        lockout.RecordFailure("a", _t0, out var fullA).Should().BeNull();
        lockout.RecordFailure("b", _t0, out var fullB).Should().BeNull();

        lockout.RecordFailure("c", _t0, out var reportC).Should().BeNull();
        lockout.RecordFailure("c", _t0, out var reportAgain).Should().BeNull("an untracked key is never counted");
        lockout.TryBegin("d", _t0.AddMinutes(1), out var trackedD, out var reportD).Should().BeTrue("an untracked key is checked, not refused");
        lockout.End("d", _t0.AddMinutes(1), trackedD, failed: true, out var reportEnd).Should().BeNull();

        (fullA, fullB).Should().Be((false, false));
        (reportC, reportAgain, reportD, reportEnd).Should().Be((true, false, false, false), "the table being full is reported once per window");
        trackedD.Should().BeFalse();
        lockout.IsLocked("c", _t0).Should().BeFalse();
        lockout.IsLocked("d", _t0.AddMinutes(1)).Should().BeFalse();
        lockout.RecordFailure("a", _t0.AddMinutes(1), out _).Should().Be(_t0.AddMinutes(1) + _window, "a key the table holds is still counted");
        lockout.RecordFailure("b", _t0.AddMinutes(10), out _).Should().Be(_t0.AddMinutes(10) + _window);

        // Both keys are still locked a window after the report, so the table is still full and it is reported again.
        lockout.TryBegin("e", _t0 + _window + TimeSpan.FromSeconds(30), out var trackedE, out var reportLater).Should().BeTrue();
        (trackedE, reportLater).Should().Be((false, true));
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void AFullTable_DropsTheKeysWhoseFailuresAndLockoutHaveExpired_ToTrackNewOnes()
    {
        var lockout = new BasicAuthLockout(2, _window, capacity: 2);
        lockout.RecordFailure("old", _t0, out _);
        lockout.RecordFailure("locked", _t0.AddMinutes(10), out _);
        lockout.RecordFailure("locked", _t0.AddMinutes(10), out _).Should().Be(_t0.AddMinutes(25));

        var later = _t0 + _window;
        lockout.RecordFailure("new", later, out var report).Should().BeNull();
        lockout.RecordFailure("new", later, out _).Should().Be(later + _window, "the expired key made room, so the new one is counted");

        report.Should().BeFalse();
        lockout.IsLocked("locked", later).Should().BeTrue("a locked key is never dropped");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void AFullTable_KeepsAKeyWithACheckInFlight()
    {
        var lockout = new BasicAuthLockout(1, _window, capacity: 1);
        lockout.TryBegin("busy", _t0, out var tracked, out _).Should().BeTrue();

        lockout.RecordFailure("other", _t0 + _window + _window, out var report).Should().BeNull();

        report.Should().BeTrue("the key whose check is in flight keeps its place");
        lockout.End("busy", _t0 + _window + _window, tracked, failed: true, out _).Should().Be(_t0 + _window * 3);
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void AFullTableWithChecksInFlight_IsNotWalkedAgainForEveryNewKey_ButOnlyAfterTheDelay()
    {
        var lockout = new BasicAuthLockout(_max, _window, capacity: 2);
        lockout.RecordFailure("expiring", _t0 - _window + TimeSpan.FromMilliseconds(500), out _);
        lockout.TryBegin("busy", _t0, out _, out _).Should().BeTrue();

        // Full: this walk drops neither the key in flight nor "expiring", which counts until T0 + 500 ms.
        lockout.TryBegin("first", _t0, out var firstTracked, out _).Should().BeTrue();
        firstTracked.Should().BeFalse("neither key can go yet");

        lockout.TryBegin("second", _t0 + TimeSpan.FromMilliseconds(600), out var secondTracked, out _).Should().BeTrue();
        secondTracked.Should().BeFalse("a table holding a check in flight is walked at most once per interval, not on every new key");

        lockout.TryBegin("third", _t0 + BasicAuthLockout.MinPruneInterval, out var thirdTracked, out _).Should().BeTrue();
        thirdTracked.Should().BeTrue("after the interval the table is walked again, and the expired key makes room");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void AFullTable_ThatAWalkEmptied_IsWalkedAgainOnceItFillsAndItsKeysExpire()
    {
        var lockout = new BasicAuthLockout(2, _window, capacity: 2);
        lockout.RecordFailure("a", _t0, out _);
        lockout.RecordFailure("b", _t0, out _);

        // This walk drops both expired keys, leaving none to say when the next walk is due.
        var refill = _t0 + _window * 2;
        lockout.RecordFailure("c", refill, out _);
        lockout.RecordFailure("d", refill, out _);

        var later = refill + TimeSpan.FromDays(1);
        lockout.RecordFailure("e", later, out var report).Should().BeNull();
        lockout.RecordFailure("e", later, out _).Should().Be(later + _window, "the keys added after the walk expired, so a new walk made room");
        report.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void AFullTableOfLiveKeys_IsNotWalkedAgainBeforeTheInterval_EvenWhereAKeyExpiresSooner()
    {
        var lockout = new BasicAuthLockout(_max, _window, capacity: 2);
        lockout.RecordFailure("soon", _t0, out _);
        lockout.RecordFailure("late", _t0 + _window - TimeSpan.FromMilliseconds(500), out _);

        // Full: this walk drops nothing, as "soon" expires at T0 + W.
        var walked = _t0 + _window - TimeSpan.FromMilliseconds(100);
        lockout.TryBegin("first", walked, out var firstTracked, out _).Should().BeTrue();
        firstTracked.Should().BeFalse();

        lockout.TryBegin("second", _t0 + _window, out var secondTracked, out _).Should().BeTrue();
        secondTracked.Should().BeFalse("\"soon\" has expired, but the table was walked less than the interval ago");

        lockout.TryBegin("third", walked + BasicAuthLockout.MinPruneInterval, out var thirdTracked, out _).Should().BeTrue();
        thirdTracked.Should().BeTrue("a walk after the interval drops \"soon\"");
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void AKeyWhoseCheckPassed_WithNothingToCount_LeavesTheTable()
    {
        var lockout = new BasicAuthLockout(2, _window, capacity: 1);
        lockout.TryBegin("signed-in", _t0, out var tracked, out _).Should().BeTrue();
        lockout.End("signed-in", _t0, tracked, failed: false, out _).Should().BeNull();

        lockout.RecordFailure("other", _t0, out var report).Should().BeNull();
        report.Should().BeFalse("the passed check left the only place free");
        lockout.RecordFailure("other", _t0, out _).Should().Be(_t0 + _window);
    }

    [Fact]
    [Trait("Req", "REQ-304")]
    public void AKeyWithFailures_KeepsItsPlace_WhenALaterCheckPasses()
    {
        var lockout = new BasicAuthLockout(2, _window, capacity: 2);
        lockout.RecordFailure(_key, _t0, out _);
        lockout.TryBegin(_key, _t0, out var tracked, out _).Should().BeTrue();
        lockout.End(_key, _t0, tracked, failed: false, out _).Should().BeNull();

        lockout.RecordFailure(_key, _t0, out _).Should().Be(_t0 + _window, "a success does not reset the failures in the window");
    }

    private DateTimeOffset? Fail(DateTimeOffset at) => _lockout.RecordFailure(_key, at, out _);

    private DateTimeOffset LockAt(DateTimeOffset at)
    {
        for (var i = 0; i < _max - 1; i++)
        {
            Fail(at);
        }

        return Fail(at) ?? throw new InvalidOperationException("The fifth failure did not lock.");
    }
}
