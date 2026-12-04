using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests;

/// <summary>
/// What the dashboard's reads of the Redis store send, read through the index structures that bound them: each reads one
/// page's entries of a set kept for the page, never every entry of a collection that grows with stored jobs or history,
/// and never KEYS or SCAN.
/// </summary>
public sealed class DashboardReadCostTests(RedisServer server) : RedisTest(server)
{
    private const string Node = "node-1";

    private static readonly string[] Scans = ["KEYS", "SCAN", "SSCAN", "HSCAN", "ZSCAN"];

    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "TECH-66")]
    public async Task TheLatestOccurrences_ReadTheNewestIdsAndOnlyTheirRecords_NeverTheWholeOccurrencesHash()
    {
        const int occurrences = 300;
        const int page = 50;
        var store = Scope.CreateStore();
        for (var i = 0; i < occurrences; i++)
        {
            await store.CreateOccurrenceAsync(new NewOccurrence("nightly", new NewJob("PlainJob", "{}", "recurring"), OverlapPolicy.Skip, 1), Node, Ct);
        }

        IReadOnlyList<RecurringOccurrenceRun> latest = [];
        var lines = await CallRecording.RecordAsync(Scope, async () => latest = await store.GetLatestOccurrencesAsync("nightly", page, Ct));

        var all = await store.GetOccurrencesAsync("nightly", Ct);
        latest.Select(r => r.Occurrence).Should().Equal(all.Reverse().Take(page), "the read gives the newest 50, newest first");
        var sent = CallRecording.Sent(lines);
        var occurrencesHash = store.Keys.Occurrences("nightly").ToString();
        sent.Select(l => l.Command).Should().NotContain(["HGETALL", .. Scans], "the read never loads the occurrences hash or scans");
        sent.Where(l => l.Arguments.Count > 1 && l.Arguments[1] == occurrencesHash).Should().ContainSingle()
            .Which.Should().Match<MonitorLine>(l => l.Command == "HMGET" && l.Arguments.Count == 2 + page, "one HMGET of the page's records");
        sent.Should().ContainSingle(l => l.Command == "ZRANGE").Which.Arguments.Should().Equal(
            ["ZRANGE", store.Keys.OccurrenceIds("nightly").ToString(), "-50", "-1"], "the newest ids are one ZRANGE by rank");
    }

    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "TECH-66")]
    public async Task TheSamplesOfAPageOfNodes_ReadOnlyThoseNodesSamples_NeverAnotherNodes()
    {
        var store = Scope.CreateStore();
        var now = await store.GetUtcNowAsync(Ct);
        var nodes = Enumerable.Range(0, 20).Select(n => $"node:{n:D2}").ToList();
        foreach (var node in nodes)
        {
            for (var i = 0; i < 10; i++)
            {
                await store.WriteNodeSampleAsync(Sample(node, now.AddMinutes(i - 20)), Ct);
            }
        }

        string[] page = ["node:03", "node:17"];
        var since = now.AddMinutes(-15);
        IReadOnlyList<NodeSample> read = [];
        var lines = await CallRecording.RecordAsync(Scope, async () => read = await store.GetSamplesOfNodesAsync(since, page, Ct));

        read.Should().BeEquivalentTo(
            (await store.GetNodeSamplesAsync(since, Ct)).Where(s => page.Contains(s.Node)),
            o => o.WithStrictOrdering(),
            "the page's nodes' samples since the time, by node, then by time");
        read.Should().HaveCount(10);
        var sent = CallRecording.Sent(lines);
        sent.Select(l => l.Command).Should().NotContain(["HGETALL", .. Scans]);
        sent.Where(l => l.Command == "ZRANGEBYSCORE").Select(l => l.Arguments[1]).Should().BeEquivalentTo(
            page.Select(n => store.Keys.NodeSamplesOf(n).ToString()), "each node's own samples are read, once each");
        sent.Where(l => l.Command == "HMGET").SelectMany(l => l.Arguments.Skip(2)).Should().OnlyContain(
            name => page.Any(n => name.EndsWith(":" + n, StringComparison.Ordinal)), "no other node's record is read");
    }

    private static NodeSample Sample(string node, DateTimeOffset takenAt) => new()
    {
        Node = node,
        TakenAt = takenAt,
        Cpu = 0.25,
        WorkingSet = 210_000_000,
        GcHeap = 64_000_000,
        ThreadPoolQueue = 2,
        InFlight = 3,
        Concurrency = 8,
        WorkerUtilisation = 0.375,
    };
}
