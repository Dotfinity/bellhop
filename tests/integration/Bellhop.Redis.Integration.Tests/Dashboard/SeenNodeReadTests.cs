using System.Globalization;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Dashboard;

/// <summary>
/// The Redis store reads the nodes seen in a window from the heartbeats' set in bounded steps by score, each step from
/// above the score the one before ended on and after every member of that score: no step skips members by count, so a
/// heartbeat that moves a node already read to the end of the set between two steps shifts no unread node past the next
/// step.
/// </summary>
public sealed class SeenNodeReadTests(RedisServer server) : RedisTest(server)
{
    private static readonly DateTimeOffset _seen = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "NFR-16")]
    public async Task TheNodesSeen_AreReadInStepsByScore_EachNodeOnce_ThoughMoreThanAStepShareOneTime()
    {
        var store = Scope.CreateStore();
        var micros = (_seen.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerMicrosecond;
        var entries = new List<SortedSetEntry>();
        for (var node = 0; node < 2_503; node++)
        {
            // Most share one time, so steps end among them; a few come before the window and after that time.
            var score = node % 100 == 0 ? micros + (node % 300 == 0 ? -1_000_000 : 1_000_000) : micros;
            entries.Add(new SortedSetEntry(string.Create(CultureInfo.InvariantCulture, $"node-{node:D4}"), score));
        }

        await Server.AdminDatabase.SortedSetAddAsync(store.Keys.NodeHeartbeats, [.. entries]);
        var expected = entries.Where(e => e.Score >= micros).Select(e => (string)e.Element!).Order(StringComparer.Ordinal).ToList();

        var listed = new List<string>();
        var lines = await CallRecording.RecordAsync(Scope, async () =>
        {
            string? after = null;
            while (true)
            {
                var page = await store.GetSeenNodePageAsync(_seen, null, after, 1000, Ct);
                listed.AddRange(page.Select(static n => n.Node));
                if (page.Count < 1000)
                {
                    break;
                }

                after = page[^1].Node;
            }
        });

        listed.Should().Equal(expected, "every node with a heartbeat in the window is listed once, in node order");
        var steps = CallRecording.Sent(lines).Where(static l => l.Command == "ZRANGEBYSCORE").ToList();
        steps.Should().NotBeEmpty().And.OnlyContain(static l => l.Arguments.Contains("LIMIT"), "each step is bounded");
        steps.Where(static l => l.Arguments[l.Arguments.ToList().IndexOf("LIMIT") + 1] != "0").Should().OnlyContain(
            static l => l.Arguments[2] == l.Arguments[3],
            "a step skips members by count only among the members of the one score the step before ended on");
    }
}
