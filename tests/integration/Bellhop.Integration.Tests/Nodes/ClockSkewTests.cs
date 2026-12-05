using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Bellhop.Tests.Health;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// The node's clock against the store's: a warning that names the skew when they differ by more than
/// ClockSkewThreshold, ahead or behind, with two fake clocks, one for the node and one for the store.
/// </summary>
public sealed class ClockSkewTests
{
    private static readonly DateTimeOffset _ = JobNode.Start;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-45")]
    public void ClockSkewThreshold_IsFiveSecondsByDefault()
    {
        using var host = HostingTesting.Build();

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.ClockSkewThreshold.Should().Be(TimeSpan.FromSeconds(5));
        new BellhopOptions().ClockSkewThreshold.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    [Trait("Req", "REQ-45")]
    [Trait("Req", "TECH-10")]
    public void ClockSkewThreshold_IsBoundFromTheBellhopSection()
    {
        using var host = HostingTesting.Build(configuration: new Dictionary<string, string?> { ["Bellhop:ClockSkewThreshold"] = "00:00:01" });

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.ClockSkewThreshold.Should().Be(TimeSpan.FromSeconds(1));
        host.Services.GetRequiredService<IStartupValidator>().Validate();
    }

    [Theory]
    [Trait("Req", "REQ-45")]
    [Trait("Req", "REQ-9")]
    [InlineData("00:00:00.9999999", "Bellhop:ClockSkewThreshold is 00:00:00.9999999; it must be at least 1 second.*00:00:05*5-second default.")]
    [InlineData("-00:00:05", "Bellhop:ClockSkewThreshold is -00:00:05; it must be at least 1 second.*")]
    [InlineData("1.00:00:00.0000001", "Bellhop:ClockSkewThreshold is 1.00:00:00.0000001; it must be at most 1 day.*")]
    public async Task ClockSkewThresholdOutOfRange_FailsTheHostsStart_SayingTheRange(string value, string message)
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { ["Bellhop:ClockSkewThreshold"] = value });

        await FluentActions.Awaiting(() => host.StartAsync(Ct))
            .Should().ThrowAsync<OptionsValidationException>().WithMessage(message);

        host.Node().Store.Should().BeNull("validation fails before the node does anything");
    }

    [Theory]
    [Trait("Req", "REQ-45")]
    [InlineData("1")]
    [InlineData("86400")]
    public async Task ClockSkewThresholdAtTheEdgeOfItsRange_IsAccepted(string seconds)
    {
        var threshold = TimeSpan.FromSeconds(int.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture));
        using var host = HostingTesting.Build(
            bellhop => bellhop.AddClient(),
            new Dictionary<string, string?> { ["Bellhop:ClockSkewThreshold"] = threshold.ToString("c", System.Globalization.CultureInfo.InvariantCulture) });

        await host.StartAsync(Ct);

        host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.ClockSkewThreshold.Should().Be(threshold);
        await host.StopAsync(Ct);
    }

    [Theory]
    [Trait("Req", "REQ-26")]
    [InlineData(0, 0, 0, 0)]
    [InlineData(0, 10, 0, -10)]
    [InlineData(0, -10, 0, 10)]
    [InlineData(0, 0, 4, 2)]
    [InlineData(0, 2, 4, 0)]
    public void Measure_IsTheNodesTimeAtTheMiddleOfTheCall_MinusTheStoresTime(int before, int store, int after, int expectedSeconds) =>
        ClockSkewMonitor.Measure(_.AddSeconds(before), _.AddSeconds(store), _.AddSeconds(after))
            .Should().Be(TimeSpan.FromSeconds(expectedSeconds), "positive means the node is ahead, and the round trip is not skew");

    public static TheoryData<double?, double, bool> SkewAgainstThreshold() => new()
    {
        // Not configured: 5 seconds.
        { null, 6, true },
        { null, -6, true },
        { null, 5, false },
        { null, -5, false },
        { null, 5.0000001, true },
        { null, 0, false },
        { null, 4.9, false },

        // Configured as 1 second.
        { 1, 2, true },
        { 1, -2, true },
        { 1, 1.0000001, true },
        { 1, 1, false },
        { 1, -1, false },
        { 1, 0.5, false },
    };

    [Theory]
    [Trait("Req", "REQ-45")]
    [Trait("Req", "REQ-26")]
    [MemberData(nameof(SkewAgainstThreshold))]
    public async Task NodeClockAheadOrBehindTheStores_WarnsOnlyWhenTheSkewIsMoreThanTheThreshold(double? thresholdSeconds, double aheadSeconds, bool warns)
    {
        var skew = TimeSpan.FromTicks((long)Math.Round(aheadSeconds * TimeSpan.TicksPerSecond));
        var threshold = thresholdSeconds is { } s ? TimeSpan.FromSeconds(s) : (TimeSpan?)null;
        var (monitor, logs) = Monitor(new FakeTimeProvider(_), threshold);

        await monitor.CheckAsync(new InMemoryJobStore(new ManualClock(_ - skew)), Ct);

        var warnings = Warnings(logs);
        if (!warns)
        {
            warnings.Should().BeEmpty($"a skew of {skew} is not more than the threshold");
            logs.Entries.Should().BeEmpty();
            return;
        }

        var warning = warnings.Should().ContainSingle().Subject;
        warning.EventId.Id.Should().Be(1018);
        warning.Value("Skew").Should().Be(skew.Duration(), "the warning names the measured skew");
        warning.Value("Direction").Should().Be(skew > TimeSpan.Zero ? "ahead of" : "behind");
        warning.Value("Threshold").Should().Be(threshold ?? TimeSpan.FromSeconds(5));
    }

    [Theory]
    [Trait("Req", "REQ-26")]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(60, true)]
    public async Task SlowStoreCall_WarnsOnlyWhenTheSkewIsAboveTheThresholdWhereverInTheCallTheStoreReadItsClock(int storeBehindSeconds, bool warns)
    {
        var nodeClock = new FakeTimeProvider(_);
        var (monitor, logs) = Monitor(nodeClock);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(_.AddSeconds(-storeBehindSeconds)))) { HoldClock = answer.Task };

        // The call takes 12 seconds, and the store reads its clock as the call ends, so the middle of the call is 6
        // seconds off the store's reading even when the clocks agree.
        var check = monitor.CheckAsync(store, Ct);
        await Eventually.Async(() => store.HeldClockReads == 1, "the store call has begun");
        nodeClock.Advance(TimeSpan.FromSeconds(12));
        answer.SetResult();
        await check;

        if (warns)
        {
            logs.Entries.Should().ContainSingle().Which.EventId.Id.Should().Be(1018);
        }
        else
        {
            logs.Entries.Should().BeEmpty($"a skew of {storeBehindSeconds} s is within the threshold, and the call's length is not skew");
        }
    }

    [Fact]
    [Trait("Req", "REQ-26")]
    public void LastingSkew_WarnsAtFirst_ThenAtDebug_ThenWarnsAgainAfterAMinute()
    {
        var clock = new FakeTimeProvider(_);
        var (monitor, logs) = Monitor(clock);
        var skew = TimeSpan.FromSeconds(-30);

        monitor.Record(skew);
        clock.Advance(TimeSpan.FromSeconds(20));
        monitor.Record(skew);
        clock.Advance(TimeSpan.FromSeconds(39));
        monitor.Record(skew);
        clock.Advance(TimeSpan.FromSeconds(1));
        monitor.Record(skew);

        logs.Entries.Select(e => (e.EventId.Name, e.Level)).Should().Equal(
            ("ClockSkewDetected", LogLevel.Warning),
            ("ClockSkewStillDetected", LogLevel.Debug),
            ("ClockSkewStillDetected", LogLevel.Debug),
            ("ClockSkewDetected", LogLevel.Warning));
        logs.Entries.Should().OnlyContain(e => Equals(e.Value("Skew"), TimeSpan.FromSeconds(30)) && Equals(e.Value("Direction"), "behind"));
    }

    [Fact]
    [Trait("Req", "REQ-26")]
    public void SkewBackWithinTheThreshold_IsLoggedOnce_AndANewSkewWarnsAtOnce()
    {
        var clock = new FakeTimeProvider(_);
        var (monitor, logs) = Monitor(clock);

        monitor.Record(TimeSpan.FromSeconds(10));
        monitor.Record(TimeSpan.FromSeconds(1));
        monitor.Record(TimeSpan.FromSeconds(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        monitor.Record(TimeSpan.FromSeconds(-8));

        logs.Entries.Select(e => (e.EventId.Id, e.Level)).Should().Equal(
            (1018, LogLevel.Warning),
            (1019, LogLevel.Information),
            (1018, LogLevel.Warning));
    }

    [Fact]
    [Trait("Req", "REQ-26")]
    [Trait("Req", "NFR-51")]
    public async Task StoreClockCannotBeRead_IsLoggedAtDebug_AndMeasuredAgainNextTime()
    {
        var (monitor, logs) = Monitor(new FakeTimeProvider(_));
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(_.AddMinutes(1)))) { ClockFailure = new IOException("connection reset") };

        await monitor.CheckAsync(store, Ct);
        store.ClockFailure = null;
        await monitor.CheckAsync(store, Ct);

        logs.Entries.Select(e => (e.EventId.Id, e.Level)).Should().Equal((1025, LogLevel.Debug), (1018, LogLevel.Warning));
        logs.Entries.First().Exception.Should().BeOfType<IOException>();
    }

    [Fact]
    [Trait("Req", "REQ-26")]
    public async Task CheckAsync_WithACancelledToken_Throws_AndLogsNothing()
    {
        var (monitor, logs) = Monitor(new FakeTimeProvider(_));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => monitor.CheckAsync(new InMemoryJobStore(new ManualClock(_.AddHours(1))), cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        logs.Entries.Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-26")]
    [Trait("Req", "REQ-45")]
    [InlineData(6, true)]
    [InlineData(-6, true)]
    [InlineData(5, false)]
    [InlineData(-5, false)]
    public async Task RunningWorkerNode_MeasuresTheSkewAfterItsHeartbeat(int aheadSeconds, bool warns)
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(_.AddSeconds(-aheadSeconds))));
        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, clock: _);

        // The heartbeat pass returns Unroutable jobs after it has measured the skew.
        await Eventually.Async(() => store.ReturnCalls > 0, "the first heartbeat pass measured the skew");

        if (warns)
        {
            node.Logged("ClockSkewDetected").Should().ContainSingle().Which.Value("Skew").Should().Be(TimeSpan.FromSeconds(Math.Abs(aheadSeconds)));
        }
        else
        {
            node.Logged("ClockSkewDetected").Should().BeEmpty();
        }
    }

    [Fact]
    [Trait("Req", "REQ-26")]
    public async Task ClientOnlyNode_MeasuresTheSkewAtEachHealthCheckRun_AndTheSkewDoesNotChangeTheHealth()
    {
        var store = new InMemoryJobStore(new ManualClock(_.AddHours(1)));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddHealthCheck(), clock: _);
        node.Logged("ClockSkewDetected").Should().BeEmpty("a client-only node keeps no timer that measures it");

        var health = await node.CheckHealthAsync();

        var warning = node.Logged("ClockSkewDetected").Should().ContainSingle().Subject;
        (warning.Value("Skew"), warning.Value("Direction")).Should().Be((TimeSpan.FromHours(1), "behind"));
        health.Description.Should().NotContainEquivalentOf("clock", "the skew is logged, not reported as health");
        await node.BecomeHealthyAsync();
    }

    [Fact]
    [Trait("Req", "REQ-26")]
    [Trait("Req", "INV-105")]
    public async Task NodeClockFarAhead_IsWarnedAbout_AndScheduledJobsStillFollowTheStoresClock()
    {
        var storeClock = new ManualClock(_);
        await using var node = await JobNode.StartAsync(new InMemoryJobStore(storeClock), worker: true, clock: _.AddHours(2), claims: false);
        var id = (await node.Client.ScheduleAsync(new PlainJob("a", 1), _.AddMinutes(5), ct: Ct)).JobId;

        await node.RunPromotionAsync();
        await Eventually.Async(() => node.Logged("ClockSkewDetected").Count > 0, "the node warned about its clock");
        var whileOnlyTheNodeIsPast = (await node.Client.GetAsync(id, Ct))!.State;
        storeClock.Now = _.AddMinutes(5);
        await node.RunPromotionAsync();

        whileOnlyTheNodeIsPast.Should().Be(JobState.Scheduled, "due times follow the store's clock, not the skewed node's");
        (await node.Client.GetAsync(id, Ct))!.State.Should().Be(JobState.Enqueued);
        node.Logged("ClockSkewDetected")[0].Value("Direction").Should().Be("ahead of");
    }

    private static (ClockSkewMonitor Monitor, CapturingLoggerProvider Logs) Monitor(TimeProvider nodeClock, TimeSpan? threshold = null)
    {
        var options = new BellhopOptions();
        if (threshold is { } value)
        {
            options.ClockSkewThreshold = value;
        }

        var logs = new CapturingLoggerProvider();
        var factory = LoggerFactory.Create(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        return (new ClockSkewMonitor(Options.Create(options), nodeClock, factory.CreateLogger<ClockSkewMonitor>()), logs);
    }

    private static List<LogEntry> Warnings(CapturingLoggerProvider logs) => [.. logs.Entries.Where(e => e.Level >= LogLevel.Warning)];
}
