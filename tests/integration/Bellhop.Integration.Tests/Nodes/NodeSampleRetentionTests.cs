using System.Globalization;
using Bellhop.Nodes;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// Node samples older than NodeSampleRetention, judged by the node's clock, are removed by retention cleanup on worker
/// nodes, in batches, once each however many worker nodes run it.
/// </summary>
public sealed class NodeSampleRetentionTests
{
    private const string _seeded = "seeded-node";

    private static readonly DateTimeOffset _ = JobNode.Start;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-343")]
    public async Task ByDefault_ASampleEightDaysOldIsRemoved_AndOnesSixDaysAndAnHourOldAreKept()
    {
        var (store, _) = RetentionCleanupTests.NewStore();
        await SeedAsync(store, _.AddDays(-8), _.AddDays(-6), _.AddHours(-1));
        await using var node = await RetentionCleanupTests.StartAsync(store);
        node.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.NodeSampleRetention.Should().Be(TimeSpan.FromDays(7));

        await RetentionCleanupTests.RunCleanupAsync(node);

        (await SeededAsync(store)).Should().Equal(_.AddDays(-6), _.AddHours(-1));
        var removed = node.Logged("NodeSamplesRemoved").Should().ContainSingle("later runs found nothing to remove").Which;
        (removed.EventId.Id, removed.Level, removed.Value("Removed"), removed.Value("Retention"))
            .Should().Be((1152, LogLevel.Debug, 1, TimeSpan.FromDays(7)));
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    public async Task RetentionConfiguredAsOneDay_RemovesTheEightAndSixDayOldSamples_AndKeepsTheHourOldOne()
    {
        var (store, _) = RetentionCleanupTests.NewStore();
        await SeedAsync(store, _.AddDays(-8), _.AddDays(-6), _.AddHours(-1));
        await using var node = await RetentionCleanupTests.StartAsync(
            store, configuration: new Dictionary<string, string?> { ["Bellhop:NodeSampleRetention"] = "1" });

        await RetentionCleanupTests.RunCleanupAsync(node);

        (await SeededAsync(store)).Should().Equal(_.AddHours(-1));
        node.Logged("NodeSamplesRemoved").Should().ContainSingle()
            .Which.Should().Match<LogEntry>(e => (int)e.Value("Removed")! == 2 && (TimeSpan)e.Value("Retention")! == TimeSpan.FromDays(1));
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    public async Task ASampleIsJudgedByTheNodesClock_AndOneExactlyNodeSampleRetentionOldIsKept()
    {
        var (store, storeClock) = RetentionCleanupTests.NewStore();
        var exactly = _.AddDays(-7);
        await SeedAsync(store, exactly - TimeSpan.FromTicks(1), exactly, _.AddDays(-6));

        // Thirty days on by the store's clock: judged by it, every sample would be old.
        storeClock.Now = _.AddDays(30);
        await using var node = await RetentionCleanupTests.StartAsync(store);

        // The run at the start, with the node's clock still at T.
        await Eventually.Async(() => node.Timers!.StartsOf(RetentionCleanupDuty.Interval).Count == 1, "the run at the start ended");

        node.Clock.GetUtcNow().Should().Be(_);
        (await SeededAsync(store)).Should().Equal([exactly, _.AddDays(-6)], "a sample is removed once it is older than 7 days by the node's clock");
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    public async Task MoreThanTwiceTheBatchSize_IsRemovedInBatchesOfAtMost500_WithAPauseBetweenThem()
    {
        var (store, _) = RetentionCleanupTests.NewStore();
        var old = Enumerable.Range(0, (2 * RetentionCleanupDuty.BatchSize) + 7).Select(i => _.AddDays(-8).AddSeconds(-i)).ToArray();
        await SeedAsync(store, old);
        await SeedAsync(store, _.AddHours(-1));
        await using var node = await RetentionCleanupTests.StartAsync(store);

        await RetentionCleanupTests.RunCleanupAsync(node);

        (await SeededAsync(store)).Should().Equal(_.AddHours(-1));
        node.Timers!.StartsOf(RetentionCleanupDuty.BatchPause).Should().HaveCount(2, "a pause after each full batch, none after the last");
        node.Logged("NodeSamplesRemoved").Should().ContainSingle().Which.Value("Removed").Should().Be(old.Length);
    }

    [Fact]
    [Trait("Req", "REQ-343")]
    public async Task TwoWorkerNodesPruningAtOnce_RemoveEveryOldSampleOnce_KeepEveryYoungOne_AndLogNoError()
    {
        var (store, _) = RetentionCleanupTests.NewStore();
        var old = Enumerable.Range(0, 1200).Select(i => _.AddDays(-8).AddMinutes(-i)).ToArray();
        var young = Enumerable.Range(0, 60).Select(i => _.AddDays(-6).AddMinutes(i)).ToArray();
        await SeedAsync(store, [.. old, .. young]);

        var nodes = await Task.WhenAll(
            RetentionCleanupTests.StartAsync(new ObservedStore(store)),
            RetentionCleanupTests.StartAsync(new ObservedStore(store)));
        try
        {
            await RetentionCleanupTests.RunCleanupAsync(nodes);

            (await SeededAsync(store)).Should().Equal(young, "only the samples older than 7 days are removed");
            nodes.Sum(n => n.Logged("NodeSamplesRemoved").Sum(e => (int)e.Value("Removed")!)).Should().Be(old.Length, "each old sample is removed once");
            nodes.SelectMany(n => n.Logs.Entries).Should().NotContain(e => e.Level >= LogLevel.Error || e.EventId.Name == "RetentionCleanupFailed");
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    [Theory]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-10")]
    [InlineData("00:00:59", "Bellhop:NodeSampleRetention is 00:00:59; it must be at least 1 minute*7-day default*")]
    [InlineData("-1", "Bellhop:NodeSampleRetention is -1.00:00:00; it must be at least 1 minute*")]
    [InlineData("3650.00:00:00.0000001", "Bellhop:NodeSampleRetention is 3650.00:00:00.0000001; it must be at most 3650 days*7-day default*")]
    public async Task NodeSampleRetentionOutsideItsBounds_FailsTheHostsStart(string value, string message)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { ["Bellhop:NodeSampleRetention"] = value });

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
    }

    [Theory]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-10")]
    [InlineData("00:01:00")]
    [InlineData("3650")]
    public void NodeSampleRetentionAtEitherBound_IsAccepted(string value)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { ["Bellhop:NodeSampleRetention"] = value });

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.NodeSampleRetention
            .Should().Be(TimeSpan.Parse(value, CultureInfo.InvariantCulture));
    }

    /// <summary>Stores a sample of <see cref="_seeded"/> taken at each time.</summary>
    internal static async Task SeedAsync(IJobStore store, params DateTimeOffset[] takenAt)
    {
        foreach (var at in takenAt)
        {
            await store.WriteNodeSampleAsync(
                new NodeSample { Node = _seeded, TakenAt = at, Cpu = 0.1, WorkingSet = 1024, GcHeap = 512, ThreadPoolQueue = 0, InFlight = 0 }, Ct);
        }
    }

    /// <summary>When each sample of <see cref="_seeded"/> still stored was taken, oldest first.</summary>
    internal static async Task<IReadOnlyList<DateTimeOffset>> SeededAsync(IJobStore store) =>
        [.. (await store.AllNodeSamplesAsync(DateTimeOffset.MinValue, Ct)).Where(s => s.Node == _seeded).Select(s => s.TakenAt)];
}
