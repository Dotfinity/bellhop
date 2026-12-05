using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Execution;

/// <summary>A job's timeout and the grace period: their defaults, where each can be set and which wins, and the values refused.</summary>
public sealed class TimeoutSettingsTests
{
    private static readonly TimeSpan _fiveMinutes = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "REQ-187")]
    public async Task NothingConfigured_StoresAFiveMinuteTimeoutWithTheJob_AndGivesAThirtySecondGracePeriod()
    {
        var options = new BellhopOptions();
        (options.DefaultJobTimeout, options.TimeoutGracePeriod).Should().Be((_fiveMinutes, TimeSpan.FromSeconds(30)));
        new NewJob("TimeoutJob", "{}", "default").Timeout.Should().Be(_fiveMinutes);
        new JobInfo { Id = Payloads.NthId(1), Name = "a", State = JobState.Enqueued, Queue = "default", Payload = "{}", CreatedAt = JobNode.Start }.Timeout
            .Should().Be(_fiveMinutes, "a store that keeps no timeout hands out the default");
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddTimeoutJobs(new TimeoutLog()));

        var id = (await node.Client.EnqueueAsync(new TimeoutJob(1, TimeoutBehaviour.Returns), ct: Ct)).JobId;

        store.Job(id).Timeout.Should().Be(_fiveMinutes);
    }

    [Fact]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "INV-123")]
    [Trait("Req", "TECH-17")]
    [Trait("Req", "TECH-20")]
    public async Task Property_StoredTimeout_IsPerEnqueue_ThenFluent_ThenAttribute_ThenGlobal_ThenFiveMinutes()
    {
        await RandomCases.ForAllAsync(40, async random =>
        {
            TimeSpan? global = random.Chance() ? TimeSpan.FromSeconds(random.Next(1, 999)) : null;
            TimeSpan? fluent = random.Chance() ? TimeSpan.FromSeconds(random.Next(1000, 1999)) : null;
            TimeSpan? perEnqueue = random.Chance() ? TimeSpan.FromSeconds(random.Next(2000, 2999)) : null;
            var attributed = random.Chance();

            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            await using var node = await JobNode.StartAsync(store, configure: b =>
            {
                b.AddTimeoutJobs(new TimeoutLog()).Configure(o => o.DefaultJobTimeout = global ?? o.DefaultJobTimeout);
                if (fluent is { } timeout)
                {
                    _ = attributed ? b.ConfigureJob<AttributedTimeoutJob>(m => m.Timeout(timeout)) : b.ConfigureJob<TimeoutJob>(m => m.Timeout(timeout));
                }
            });

            var options = new EnqueueOptions { Timeout = perEnqueue };
            var id = attributed
                ? (await node.Client.EnqueueAsync(new AttributedTimeoutJob(1), options, Ct)).JobId
                : (await node.Client.EnqueueAsync(new TimeoutJob(1, TimeoutBehaviour.Returns), options, Ct)).JobId;

            TimeSpan? attribute = attributed ? TimeSpan.FromSeconds(90) : null;
            store.Job(id).Timeout.Should().Be(perEnqueue ?? fluent ?? attribute ?? global ?? _fiveMinutes);
        });
    }

    [Fact]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "REQ-187")]
    public async Task TimeoutSettingsInConfiguration_AreBound_AndTheDefaultTimeoutIsStoredWithTheJob()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store,
            configure: b => b.AddTimeoutJobs(new TimeoutLog()),
            configuration: new Dictionary<string, string?>
            {
                ["Bellhop:DefaultJobTimeout"] = "00:02:00",
                ["Bellhop:TimeoutGracePeriod"] = "00:00:05",
            });

        var id = (await node.Client.EnqueueAsync(new TimeoutJob(1, TimeoutBehaviour.Returns), ct: Ct)).JobId;

        var options = node.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value;
        (options.DefaultJobTimeout, options.TimeoutGracePeriod).Should().Be((TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(5)));
        store.Job(id).Timeout.Should().Be(TimeSpan.FromMinutes(2));
    }

    [Theory]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "REQ-187")]
    [InlineData("DefaultJobTimeout", "00:00:00", "Bellhop:DefaultJobTimeout is not valid. The timeout is 00:00:00; it must be greater than zero.*")]
    [InlineData("DefaultJobTimeout", "-00:00:01", "Bellhop:DefaultJobTimeout is not valid. The timeout is -00:00:01*")]
    [InlineData("DefaultJobTimeout", "30.00:00:01", "Bellhop:DefaultJobTimeout is not valid. The timeout is 30.00:00:01; it must be at most 30 days.*")]
    [InlineData("TimeoutGracePeriod", "00:00:00", "Bellhop:TimeoutGracePeriod is 00:00:00; it must be greater than zero.*")]
    [InlineData("TimeoutGracePeriod", "-00:00:01", "Bellhop:TimeoutGracePeriod is -00:00:01; it must be greater than zero.*")]
    [InlineData("TimeoutGracePeriod", "1.00:00:01", "Bellhop:TimeoutGracePeriod is 1.00:00:01; it must be at most 1 day.*")]
    public async Task InvalidGlobalTimeoutSetting_FailsTheStart_SayingWhatIsWrong(string setting, string value, string message)
    {
        using var host = HostingTesting.Build(configuration: new Dictionary<string, string?> { [$"Bellhop:{setting}"] = value });

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
    }

    [Fact]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "REQ-187")]
    public async Task LongestTimeoutAndGracePeriod_AreAccepted()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store,
            configure: b => b.AddTimeoutJobs(new TimeoutLog()).Configure(o =>
            {
                o.DefaultJobTimeout = TimeSpan.FromDays(30);
                o.TimeoutGracePeriod = TimeSpan.FromDays(1);
            }));

        var id = (await node.Client.EnqueueAsync(new TimeoutJob(1, TimeoutBehaviour.Returns), ct: Ct)).JobId;

        store.Job(id).Timeout.Should().Be(TimeSpan.FromDays(30));
    }

    [Theory]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "TECH-20")]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(-10_000L)] // Timeout.InfiniteTimeSpan
    [InlineData(25_920_000_000_001L)]
    public async Task InvalidPerEnqueueTimeout_IsRejected_StoringAndLoggingNothing(long ticks)
    {
        var timeout = TimeSpan.FromTicks(ticks);
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddTimeoutJobs(new TimeoutLog()));

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new TimeoutJob(1, TimeoutBehaviour.Returns), new EnqueueOptions { Timeout = timeout }, Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("EnqueueOptions.Timeout is not valid, so nothing was stored. The timeout is*");
        await FluentActions.Awaiting(() => node.Client.ScheduleAsync(new TimeoutJob(1, TimeoutBehaviour.Returns), TimeSpan.FromMinutes(1), new EnqueueOptions { Timeout = timeout }, Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();

        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
        node.Logged("JobCreationFailed").Should().BeEmpty("the caller's mistake is thrown, not logged as a failure");
    }

    [Theory]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "TECH-20")]
    [InlineData(1L)]
    [InlineData(25_920_000_000_000L)]
    public async Task PerEnqueueTimeoutAtEitherEndOfTheRange_IsStored(long ticks)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddTimeoutJobs(new TimeoutLog()));

        var options = new EnqueueOptions { Timeout = TimeSpan.FromTicks(ticks) };

        var enqueued = (await node.Client.EnqueueAsync(new TimeoutJob(1, TimeoutBehaviour.Returns), options, Ct)).JobId;
        var scheduled = (await node.Client.ScheduleAsync(new TimeoutJob(2, TimeoutBehaviour.Returns), TimeSpan.FromMinutes(1), options, Ct)).JobId;

        store.Job(enqueued).Timeout.Should().Be(TimeSpan.FromTicks(ticks));
        store.Job(scheduled).Timeout.Should().Be(TimeSpan.FromTicks(ticks), "a scheduled job carries its per-enqueue timeout too");
    }

    [Theory]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "INV-123")]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(-10_000L)] // Timeout.InfiniteTimeSpan
    [InlineData(25_920_000_000_001L)]
    public void InvalidFluentTimeout_IsRejectedWhenSet(long ticks)
    {
        var timeout = TimeSpan.FromTicks(ticks);

        FluentActions.Invoking(() => HostingTesting.Build(b => b.ConfigureJob<TimeoutJob>(m => m.Timeout(timeout))))
            .Should().Throw<ArgumentOutOfRangeException>().WithMessage("The timeout is*");
    }

    [Theory]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "TECH-17")]
    [InlineData(typeof(TooLongTimeoutJob), "[Timeout] has 2592001 seconds; it allows at most 2592000 (30 days)")]
    [InlineData(typeof(ZeroTimeoutJob), "[Timeout] has 0 seconds")]
    public void InvalidTimeoutAttribute_FailsTheRegistration(Type jobType, string problem)
    {
        var registry = new JobRegistry();

        FluentActions.Invoking(() => registry.Register(jobType, Handlers.Noop(jobType)))
            .Should().Throw<InvalidOperationException>().WithMessage($"The job type {jobType.FullName} has invalid metadata:*{problem}*");
        registry.Registrations.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-189")]
    [Trait("Req", "TECH-17")]
    public void LongestTimeoutAttribute_IsRegistered_WithItsTimeout()
    {
        var registry = new JobRegistry();

        registry.Register(typeof(LongestTimeoutJob), Handlers.Noop(typeof(LongestTimeoutJob)));

        registry.Registrations.Should().ContainSingle().Which.AttributeMetadata.Timeout.Should().Be(TimeSpan.FromDays(30));
    }

    [Fact]
    [Trait("Req", "REQ-189")]
    public void NewJob_RefusesATimeoutNoStoreShouldKeep()
    {
        FluentActions.Invoking(() => new NewJob("a", "{}", "default", timeout: TimeSpan.Zero)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new NewJob("a", "{}", "default", timeout: TimeSpan.FromTicks(-1))).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new NewJob("a", "{}", "default", timeout: Timeout.InfiniteTimeSpan)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new NewJob("a", "{}", "default", timeout: NewJob.MaxTimeout + TimeSpan.FromTicks(1))).Should().Throw<ArgumentOutOfRangeException>();

        new NewJob("a", "{}", "default", timeout: NewJob.MaxTimeout).Timeout.Should().Be(TimeSpan.FromDays(30));
    }
}
