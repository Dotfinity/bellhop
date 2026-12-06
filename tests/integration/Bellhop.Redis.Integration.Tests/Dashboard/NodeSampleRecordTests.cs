using Bellhop.Nodes;

namespace Bellhop.Redis.Tests.Dashboard;

/// <summary>
/// The node samples as docs/redis-key-layout.md lays them out: a record under the sample's time and node, the node's time
/// in whole microseconds, the shares as their doubles' bits; reads in bounded steps that read every sample once however
/// many share a time; and removals of at most 500 a script, as many scripts as the count asked for takes.
/// </summary>
public sealed class NodeSampleRecordTests(RedisServer server) : RedisTest(server)
{
    // A time finer than a microsecond, in an offset other than UTC: the store keeps it to the microsecond.
    private static readonly DateTimeOffset _takenAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(2)).AddTicks(1_234_567);

    [Fact]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-56")]
    public async Task WrittenSample_IsTheDocumentedRecordUnderItsTimeAndNode_WithTheNodesTimeInWholeMicroseconds_AndTheSharesAsTheirBits()
    {
        var store = Scope.CreateStore();

        await store.WriteNodeSampleAsync(Sample("node:1", _takenAt, cpu: 0.1 + 0.2), Ct);
        await store.WriteNodeSampleAsync(Sample("client", _takenAt, concurrency: null, utilisation: null), Ct);

        var admin = Server.AdminDatabase;
        var micros = Microseconds(_takenAt);
        var cpu = BitConverter.DoubleToInt64Bits(0.1 + 0.2);
        var utilisation = BitConverter.DoubleToInt64Bits(0.375);
        ((string?)await admin.HashGetAsync(store.Keys.NodeSamples, $"{micros}:node:1")).Should().Be($"{cpu}:210000000:64000000:2:3:8:{utilisation}");
        ((string?)await admin.HashGetAsync(store.Keys.NodeSamples, $"{micros}:client")).Should().Be($"{BitConverter.DoubleToInt64Bits(0.25)}:210000000:64000000:2:3::");
        (await admin.SortedSetScoreAsync(store.Keys.NodeSampleTimes, $"{micros}:node:1")).Should().Be(micros);

        var read = await store.GetNodeSamplesAsync(_takenAt, Ct);
        read.Select(s => (s.Node, s.TakenAt, s.Concurrency)).Should().Equal(
            [("client", _takenAt.AddTicks(-(_takenAt.UtcTicks % 10)), null), ("node:1", _takenAt.AddTicks(-(_takenAt.UtcTicks % 10)), 8)],
            "the samples read back, a node with a colon included, the time kept to the microsecond");
        read[1].Cpu.Should().Be(0.1 + 0.2);
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-54")]
    public async Task ARead_InStepsOf500_ReadsEverySampleOnce_ThoughMoreThanAStepShareOneTime()
    {
        var store = Scope.CreateStore();
        var written = new List<(string Node, DateTimeOffset TakenAt)>();
        for (var node = 0; node < 1_203; node++)
        {
            // Most share one time, so a step ends inside them; a few come before and after it.
            var at = node % 100 == 0 ? _takenAt.AddSeconds(node % 300 == 0 ? -1 : 1) : _takenAt;
            await store.WriteNodeSampleAsync(Sample($"node-{node:D4}", at), Ct);
            written.Add(($"node-{node:D4}", at.AddTicks(-(at.UtcTicks % 10))));
        }

        var lines = await CallRecording.RecordAsync(Scope, async () =>
            (await store.GetNodeSamplesAsync(_takenAt.AddSeconds(-1), Ct)).Select(s => (s.Node, s.TakenAt)).Should().Equal(written, "every sample is read once, by node"));

        var sent = CallRecording.Sent(lines);
        sent.Where(l => l.Command is "ZRANGEBYSCORE" or "ZRANGE").Should().HaveCount(3, "1,203 samples take three steps of 500")
            .And.OnlyContain(l => l.Arguments.Contains("LIMIT"), "each step is bounded");
        sent.Count(l => l.Command == "HMGET").Should().Be(3);
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-54")]
    public async Task ARemovalOfMoreThan500_RunsAScriptPerStepOf500_AndStopsAtTheCountAskedFor()
    {
        var store = Scope.CreateStore();
        for (var node = 0; node < 1_100; node++)
        {
            await store.WriteNodeSampleAsync(Sample($"node-{node}", _takenAt.AddMilliseconds(node)), Ct);
        }

        var removed = 0;
        var lines = await CallRecording.RecordAsync(Scope, async () => removed = await store.RemoveNodeSamplesAsync(_takenAt.AddDays(1), 700, Ct));

        removed.Should().Be(700);
        CallRecording.ScriptCalls(CallRecording.Sent(lines)).Should().Equal(["remove-node-samples", "remove-node-samples"], "500 and then 200");
        (await store.GetNodeSamplesAsync(_takenAt, Ct)).Should().HaveCount(400).And.OnlyContain(s => s.TakenAt > _takenAt.AddMilliseconds(699), "the oldest go first, the times kept to the microsecond");

        (await store.RemoveNodeSamplesAsync(_takenAt.AddDays(1), int.MaxValue, Ct)).Should().Be(400, "a call that finds fewer than a step's worth stops");
    }

    [Fact]
    [Trait("Req", "TECH-56")]
    public async Task ARecordNotInTheLayoutsForm_FailsTheRead_WithoutQuotingIt()
    {
        var store = Scope.CreateStore();
        var micros = Microseconds(_takenAt);
        await Server.AdminDatabase.HashSetAsync(store.Keys.NodeSamples, $"{micros}:node-1", "secret-figures");
        await Server.AdminDatabase.SortedSetAddAsync(store.Keys.NodeSampleTimes, $"{micros}:node-1", micros);

        var failure = await FluentActions.Awaiting(() => store.GetNodeSamplesAsync(_takenAt, Ct)).Should().ThrowAsync<FormatException>();

        failure.Which.Message.Should().Contain("docs/redis-key-layout.md").And.NotContain("secret-figures");
    }

    private static NodeSample Sample(string node, DateTimeOffset takenAt, double cpu = 0.25, int? concurrency = 8, double? utilisation = 0.375) => new()
    {
        Node = node,
        TakenAt = takenAt,
        Cpu = cpu,
        WorkingSet = 210_000_000,
        GcHeap = 64_000_000,
        ThreadPoolQueue = 2,
        InFlight = 3,
        Concurrency = concurrency,
        WorkerUtilisation = utilisation,
    };

    private static long Microseconds(DateTimeOffset time) => (time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerMicrosecond;
}
