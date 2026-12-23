using Bellhop.Execution;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// A running node's metrics samples: one each NodeSampleInterval, each one store write, with the worker's concurrency,
/// in-flight jobs and slot utilisation over the interval; a sample whose write fails is dropped and logged.
/// </summary>
public sealed class NodeSamplerTests
{
    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> NodesWithoutTheWorker => ["client", "bare"];

    [Fact]
    [Trait("Req", "REQ-314")]
    public async Task ARunningNode_WritesOneSampleOfItselfEachFifteenSeconds_EachInOneStoreWrite()
    {
        var store = NewStore();
        await using var node = await JobNode.StartAsync(store, recordTimers: true);
        NodeSampling.Interval(node).Should().Be(DefaultInterval, "15 seconds is the default");

        await NodeSampling.RunIntervalsAsync(node, 4);

        var samples = await store.AllNodeSamplesAsync(DateTimeOffset.MinValue, Ct);
        samples.Select(s => (s.Node, s.TakenAt)).Should().Equal(
            Enumerable.Range(1, 4).Select(i => (node.Id, JobNode.Start + (i * DefaultInterval))),
            "a sample each interval, the first one interval after the node is running");
        node.Store.SampleWrites.Should().Be(4, "the store saw exactly one write per interval");
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    public async Task NodeSampleIntervalOfFiveSeconds_WritesOneSampleEveryFiveSeconds()
    {
        var store = NewStore();
        await using var node = await JobNode.StartAsync(
            store, recordTimers: true, configuration: new Dictionary<string, string?> { ["Bellhop:NodeSampleInterval"] = "00:00:05" });
        NodeSampling.Interval(node).Should().Be(TimeSpan.FromSeconds(5));

        await NodeSampling.RunIntervalsAsync(node, 4);

        (await store.AllNodeSamplesAsync(DateTimeOffset.MinValue, Ct)).Select(s => s.TakenAt).Should().Equal(
            Enumerable.Range(1, 4).Select(i => JobNode.Start + TimeSpan.FromSeconds(5 * i)));
        node.Store.SampleWrites.Should().Be(4);
    }

    [Theory]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-10")]
    [InlineData("00:00:00.9999999", "Bellhop:NodeSampleInterval is 00:00:00.9999999; it must be at least 1 second.*00:00:15*15-second default.")]
    [InlineData("-00:00:15", "Bellhop:NodeSampleInterval is -00:00:15; it must be at least 1 second.*")]
    [InlineData("1.00:00:00.0000001", "Bellhop:NodeSampleInterval is 1.00:00:00.0000001; it must be at most 1 day.*")]
    public async Task NodeSampleIntervalOutsideItsBounds_FailsTheHostsStart(string value, string message)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddClient(), new Dictionary<string, string?> { ["Bellhop:NodeSampleInterval"] = value });

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
    }

    [Theory]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "TECH-10")]
    [InlineData("00:00:01")]
    [InlineData("1.00:00:00")]
    public void NodeSampleIntervalAtEitherBound_IsAccepted(string value)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddClient(), new Dictionary<string, string?> { ["Bellhop:NodeSampleInterval"] = value });

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.NodeSampleInterval
            .Should().Be(TimeSpan.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "REQ-313")]
    public async Task AWorkerNodesSamples_GiveItsConcurrency_ItsJobsInFlight_AndTheShareOfItsSlotsTimeThatJobsHeld()
    {
        var store = NewStore();
        await store.CreateJobAsync(new NewJob("WaitJob", """{"Number":1,"Throw":false}""", "default", timeout: TimeSpan.FromDays(30)), "client", Ct);
        var gate = new WaitGate();
        await using var node = await JobNode.StartAsync(
            store, worker: true, recordTimers: true, configure: b => b.AddWaitJobs(gate).AddWorker(o => o.Concurrency = 2));
        await Eventually.Async(() => gate.Running == 1, "the node runs the job");

        // The job holds one of the two slots through the whole first interval.
        await NodeSampling.RunIntervalsAsync(node, 1);

        // It holds it for the first 6 of the second interval's 15 seconds.
        await NodeSampling.WaitingAsync(node);
        node.Clock.Advance(TimeSpan.FromSeconds(6));
        gate.ReleaseAll();
        var usage = node.Host.Services.GetRequiredService<SlotUsage>();
        await Eventually.Async(() => usage.Read().Running == 0, "the job's run ended");
        node.Clock.Advance(TimeSpan.FromSeconds(9));
        await Eventually.Async(() => node.Store.SampleWrites == 2, "the node wrote its second sample");

        // No job runs in the third.
        await NodeSampling.RunIntervalsAsync(node, 1);

        node.Store.SamplesSent.Select(s => (s.Concurrency, s.InFlight, s.WorkerUtilisation)).Should().Equal(
            [(2, 1, 0.5), (2, 0, 0.2), (2, 0, 0.0)],
            "one of two slots held for 15 of 15 s, then for 6 of 15 s, then not at all");
        node.Store.SamplesSent.Should().AllSatisfy(ProcessFiguresInRange(node.Id));
    }

    [Theory]
    [MemberData(nameof(NodesWithoutTheWorker))]
    [Trait("Req", "REQ-314")]
    [Trait("Req", "REQ-313")]
    public async Task ANodeWithoutTheWorkersSamples_GiveNoConcurrencyOrUtilisation_AndNoJobInFlight(string registration)
    {
        var store = NewStore();
        await using var node = await JobNode.StartAsync(store, client: registration == "client", recordTimers: true);

        await NodeSampling.RunIntervalsAsync(node, 2);

        node.Store.SamplesSent.Select(s => (s.Concurrency, s.InFlight, s.WorkerUtilisation)).Should().Equal(
            [((int?)null, 0, (double?)null), (null, 0, null)]);
        node.Store.SamplesSent.Should().AllSatisfy(ProcessFiguresInRange(node.Id));
    }

    [Fact]
    [Trait("Req", "REQ-314")]
    public async Task ASampleWhoseWriteFails_IsDroppedAndLogged_WarnedAboutOnceAMinute_AndTheRecoveryIsLogged()
    {
        var store = NewStore();
        var outage = new IOException("The store did not answer.");
        var observed = new ObservedStore(store) { SampleWriteFailure = outage };
        await using var node = await JobNode.StartAsync(observed, recordTimers: true);

        // Writes fail at 15, 30, 45, 60 and 75 s: a warning at 15 s and again a minute later, at 75 s.
        for (var failed = 1; failed <= 5; failed++)
        {
            await NodeSampling.RunIntervalsAsync(node, 1);
            await Eventually.Async(() => Failures(node).Count == failed, $"failure {failed} was logged");
        }

        Failures(node).Select(e => (e.EventId.Id, e.Level, e.Value("FailedSamples"), e.Value("Interval"), e.Exception)).Should().Equal(
            (1149, LogLevel.Warning, 1, DefaultInterval, outage),
            (1150, LogLevel.Debug, 2, DefaultInterval, outage),
            (1150, LogLevel.Debug, 3, DefaultInterval, outage),
            (1150, LogLevel.Debug, 4, DefaultInterval, outage),
            (1149, LogLevel.Warning, 5, DefaultInterval, outage));
        Failures(node)[0].EventId.Name.Should().Be("NodeSampleWriteFailed");
        Failures(node)[1].EventId.Name.Should().Be("NodeSampleWriteStillFailing");

        observed.SampleWriteFailure = null;
        await NodeSampling.RunIntervalsAsync(node, 2);
        await Eventually.Async(() => node.Logged("NodeSampleWriteRecovered").Count == 1, "the recovery was logged");

        (await store.AllNodeSamplesAsync(DateTimeOffset.MinValue, Ct)).Select(s => s.TakenAt).Should().Equal(
            [JobNode.Start + (6 * DefaultInterval), JobNode.Start + (7 * DefaultInterval)],
            "the failed samples were dropped, not carried into a later write");
        observed.SamplesSent.Select(s => s.TakenAt).Should().Equal(
            Enumerable.Range(1, 7).Select(i => JobNode.Start + (i * DefaultInterval)), "each interval wrote its own sample, failing or not");
        var recovered = node.Logged("NodeSampleWriteRecovered").Should().ContainSingle("only the first write after the failures recovers").Which;
        (recovered.EventId.Id, recovered.Level, recovered.Value("FailedSamples")).Should().Be((1151, LogLevel.Information, 5));
        Failures(node).Should().HaveCount(5);
        node.Logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Error, "a failed sample affects no job");
    }

    internal static InMemoryJobStore NewStore() => new(new ManualClock(JobNode.Start));

    private static List<LogEntry> Failures(JobNode node) => [.. node.Logs.Entries.Where(e => e.EventId.Id is 1149 or 1150)];

    private static Action<Bellhop.Nodes.NodeSample> ProcessFiguresInRange(string nodeId) => sample =>
    {
        sample.Node.Should().Be(nodeId);
        sample.Cpu.Should().BeInRange(0, 1);
        sample.WorkingSet.Should().BePositive("the process has a working set");
        sample.GcHeap.Should().BeGreaterThanOrEqualTo(0);
        sample.ThreadPoolQueue.Should().BeGreaterThanOrEqualTo(0);
    };
}
