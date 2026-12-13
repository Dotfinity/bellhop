using Bellhop.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// A loop's failures in a row: the first is logged as a warning, the rest at Debug, with a warning again once a minute
/// while they last, each with the failures so far.
/// </summary>
public sealed class FailureStreakTests
{
    [Fact]
    [Trait("Req", "REQ-123")]
    public void Log_WarnsOfTheFirstFailure_LogsTheNextAtDebug_AndWarnsAgainAMinuteLater()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var streak = new FailureStreak(clock);
        var failure = new IOException("connection reset");
        var logged = new List<(string Level, int Count, Exception Exception)>();

        streak.Log(failure, Warning, StillFailing);
        clock.Advance(TimeSpan.FromSeconds(30));
        streak.Log(failure, Warning, StillFailing);
        clock.Advance(FailureStreak.RepeatedWarningInterval);
        streak.Log(failure, Warning, StillFailing);

        logged.Should().Equal(("warning", 1, failure), ("debug", 2, failure), ("warning", 3, failure));

        void Warning(int count, Exception exception) => logged.Add(("warning", count, exception));

        void StillFailing(int count, Exception exception) => logged.Add(("debug", count, exception));
    }

    [Fact]
    [Trait("Req", "REQ-123")]
    public void Log_AfterASuccess_WarnsOfTheNextFailureAsTheFirst()
    {
        var streak = new FailureStreak(new FakeTimeProvider(DateTimeOffset.UnixEpoch));
        var warnings = new List<int>();
        streak.Log(new IOException("down"), (count, _) => warnings.Add(count), (_, _) => { });
        streak.Log(new IOException("down"), (count, _) => warnings.Add(count), (_, _) => { });

        streak.Succeeded().Should().Be(2);
        streak.Log(new IOException("down again"), (count, _) => warnings.Add(count), (_, _) => { });

        warnings.Should().Equal(1, 1);
    }
}
