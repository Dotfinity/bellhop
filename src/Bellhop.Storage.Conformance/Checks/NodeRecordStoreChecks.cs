using Bellhop.Notifications;
using static Bellhop.Storage.Conformance.Checks.EvaluationStore;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The checks of how long a store keeps node records, which the conformance suite runs on every store. They read the
/// records through the page of the nodes seen since a time, as a store may leave a lost node out of GetNodesAsync sooner.
/// </summary>
internal static class NodeRecordStoreChecks
{
    private static readonly TimeSpan _kept = NotificationRule.MaxDuration + TimeSpan.FromDays(1);
    private static readonly TimeSpan _hour = TimeSpan.FromHours(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task AHeartbeat_RemovesTheRecordsOver31DaysOld_StoppedOnesIncluded_AndNoOtherAsync(ConformanceStore s)
    {
        await HeartbeatAsync(s.Store, "gone");
        await HeartbeatAsync(s.Store, "returning");
        await HeartbeatAsync(s.Store, "stopped");
        await s.Store.RecordNodeStoppedAsync("stopped", Ct);
        await s.PassTimeAsync(2 * _hour, Ct);
        await HeartbeatAsync(s.Store, "recent");

        await s.PassTimeAsync(_kept - (3 * _hour), Ct);
        await HeartbeatAsync(s.Store, "live");
        (await SeenAsync(s.Store)).Should().Equal(["gone", "live", "recent", "returning", "stopped"], "no record is 31 days old yet");

        await s.PassTimeAsync(2 * _hour, Ct);
        await HeartbeatAsync(s.Store, "returning");
        (await SeenAsync(s.Store)).Should().Equal(
            ["live", "recent", "returning"], "gone and stopped are an hour past 31 days, recent an hour short of them, and returning has just sent a heartbeat");
        (await s.Store.GetNodesAsync(Ct)).Select(n => n.Node).Should().NotContain(["gone", "stopped"]);
    }

    public static async Task AHeartbeatOfA_KeepsTheOldRecordsOfB_UntilAHeartbeatOfBAsync(ConformanceStore s, IJobStore a, IJobStore b)
    {
        await HeartbeatAsync(a, "a-gone");
        await HeartbeatAsync(b, "b-gone");
        await s.PassTimeAsync(_kept + _hour, Ct);

        await HeartbeatAsync(a, "a-live");
        (await SeenAsync(a)).Should().Equal(["a-live"]);
        (await SeenAsync(b)).Should().Equal(["b-gone"], "no worker of B runs, so its last one can still be shown");

        await HeartbeatAsync(b, "b-live");
        (await SeenAsync(b)).Should().Equal(["b-live"]);
        (await SeenAsync(a)).Should().Equal(["a-live"]);
    }

    public static async Task LatestHeartbeat_IsStillRead_HoweverLongAgoItWasAsync(ConformanceStore s)
    {
        await HeartbeatAsync(s.Store, "earlier");
        await s.PassTimeAsync(_hour, Ct);
        await HeartbeatAsync(s.Store, "last");

        foreach (var silence in new[] { TimeSpan.FromMinutes(2), TimeSpan.FromDays(2), _kept })
        {
            await s.PassTimeAsync(silence, Ct);
            // Read again each time: a store may let time pass by moving its stored times back.
            var seen = await s.Store.GetSeenNodePageAsync(ConformanceTime.Start.AddYears(-20), null, null, 1000, Ct);
            var last = seen.Single(n => n.Node == "last").Record!.LastHeartbeatAt;
            (await s.Store.GetLatestHeartbeatAsync(Ct)).Should().Be(last, "no worker has run for another {0}, and the last one can still be shown", silence);
        }
    }

    public static async Task HeartbeatsAtOnce_RemoveTheOldRecords_AndKeepEveryNodeThatSentOneAsync(
        ConformanceStore s, IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        for (var round = 0; round < rounds; round++)
        {
            for (var i = 0; i < callers; i++)
            {
                await HeartbeatAsync(s.Store, $"back-{i}");
                await HeartbeatAsync(s.Store, $"gone-{round}-{i}");
            }

            await s.PassTimeAsync(_kept + _hour, Ct);
            await RaceGate.RunAsync(
                callers,
                async c =>
                {
                    await HeartbeatAsync(nodes[c % nodes.Count], $"back-{c}");
                    return true;
                });

            // A heartbeat may pass over a record another one held, so the next heartbeat removes what the race left.
            await HeartbeatAsync(s.Store, "back-0");
            (await SeenAsync(s.Store)).Should().Equal(
                Enumerable.Range(0, callers).Select(i => $"back-{i}").Order(StringComparer.Ordinal),
                "round {0}: every node that sent a heartbeat has its record, and no old record is left",
                round);
        }
    }

    /// <summary>The namespace's nodes with a record, whenever their latest heartbeat was.</summary>
    private static async Task<IReadOnlyList<string>> SeenAsync(IJobStore store) =>
        [.. (await store.GetSeenNodePageAsync(ConformanceTime.Start.AddYears(-20), null, null, 1000, Ct)).Select(n => n.Node)];
}
