using System.Reflection;
using Bellhop.Attributes;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Execution;

/// <summary>Max attempts and retry delays: their defaults, where each can be set and which wins, and the retry policy contract.</summary>
public sealed class RetrySettingsTests
{
    private static readonly TimeSpan[] _defaults = [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-100")]
    public void Backoff_WaitsRoughly10s1m5mAnd30m_TheLastOneRepeating_EachWithinAFifthOfItsDelay()
    {
        var middle = Enumerable.Range(1, 8).Select(attempt => RetryBackoff.Delay(RetryBackoff.DefaultDelays, attempt, 0.5));
        middle.Should().Equal(_defaults.Concat(Enumerable.Repeat(TimeSpan.FromMinutes(30), 4)), "after the fourth wait the last delay repeats");

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            RetryBackoff.Delay(RetryBackoff.DefaultDelays, attempt, 0).Should().Be(_defaults[attempt - 1] * 0.8);
            RetryBackoff.Delay(RetryBackoff.DefaultDelays, attempt, 1).Should().Be(_defaults[attempt - 1] * 1.2);
        }

        RetryBackoff.Delay([TimeSpan.Zero], 3, 0.9).Should().Be(TimeSpan.Zero, "a zero delay retries at once");
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    public async Task NothingConfigured_StoresFiveAttemptsAndTheDefaultDelays_WithTheJob()
    {
        new BellhopOptions().MaxAttempts.Should().Be(5);
        new BellhopOptions().RetryDelays.Should().BeNull("null stands for the default delays");
        var request = new NewJob("PlainJob", "{}", "default");
        (request.MaxAttempts, request.RetryDelays).Should().Be((5, RetryBackoff.DefaultDelays));
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddRetryJobs(new RetryLog()));

        var id = (await node.Client.EnqueueAsync(new RetryJob(1), ct: Ct)).JobId;

        var job = store.Job(id);
        job.MaxAttempts.Should().Be(5);
        job.RetryDelays.Should().Equal(_defaults);
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    [Trait("Req", "INV-123")]
    [Trait("Req", "TECH-17")]
    [Trait("Req", "TECH-20")]
    public async Task Property_StoredRetrySettings_ArePerEnqueue_ThenFluent_ThenAttribute_ThenGlobal_ThenTheDefault()
    {
        await RandomCases.ForAllAsync(40, async random =>
        {
            int? global = random.Chance() ? random.Next(1, 9) : null;
            TimeSpan[]? globalDelays = random.Chance() ? [TimeSpan.FromSeconds(random.Next(0, 99))] : null;
            int? fluent = random.Chance() ? random.Next(1, 9) : null;
            TimeSpan[]? fluentDelays = random.Chance() ? [TimeSpan.FromSeconds(random.Next(100, 199)), TimeSpan.FromSeconds(1)] : null;
            int? perEnqueue = random.Chance() ? random.Next(1, 9) : null;
            TimeSpan[]? perEnqueueDelays = random.Chance() ? [TimeSpan.FromSeconds(random.Next(200, 299))] : null;
            var attributed = random.Chance();

            var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
            await using var node = await JobNode.StartAsync(store, configure: b =>
            {
                b.AddRetryJobs(new RetryLog()).Configure(o =>
                {
                    o.MaxAttempts = global ?? o.MaxAttempts;
                    o.RetryDelays = globalDelays ?? o.RetryDelays;
                });
                if (fluent is not null || fluentDelays is not null)
                {
                    Action<JobMetadataBuilder> configure = m =>
                    {
                        if (fluent is { } attempts)
                        {
                            m.Retry(attempts);
                        }

                        if (fluentDelays is { } delays)
                        {
                            m.RetryDelays(delays);
                        }
                    };
                    _ = attributed ? b.ConfigureJob<AttributedRetryJob>(configure) : b.ConfigureJob<RetryJob>(configure);
                }
            });

            var options = new EnqueueOptions { MaxAttempts = perEnqueue, RetryDelays = perEnqueueDelays };
            var id = attributed
                ? (await node.Client.EnqueueAsync(new AttributedRetryJob(1), options, Ct)).JobId
                : (await node.Client.EnqueueAsync(new RetryJob(1), options, Ct)).JobId;

            var job = store.Job(id);
            int? attribute = attributed ? 3 : null;
            TimeSpan[]? attributeDelays = attributed ? [TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(70)] : null;
            job.MaxAttempts.Should().Be(perEnqueue ?? fluent ?? attribute ?? global ?? 5);
            job.RetryDelays.Should().Equal(perEnqueueDelays ?? fluentDelays ?? attributeDelays ?? globalDelays ?? _defaults);
        });
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    public async Task RetrySettingsInConfiguration_AreBound_AndStoredWithTheJob()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store,
            configure: b => b.AddRetryJobs(new RetryLog()),
            configuration: new Dictionary<string, string?>
            {
                ["Bellhop:MaxAttempts"] = "3",
                ["Bellhop:RetryDelays:0"] = "00:00:05",
                ["Bellhop:RetryDelays:1"] = "00:02:00",
            });

        var job = store.Job((await node.Client.EnqueueAsync(new RetryJob(1), ct: Ct)).JobId);

        job.MaxAttempts.Should().Be(3);
        job.RetryDelays.Should().Equal(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(2));
    }

    [Theory]
    [Trait("Req", "REQ-100")]
    [InlineData("0", null, "Bellhop:MaxAttempts is 0; it must be at least 1.*")]
    [InlineData(null, "-00:00:01", "Bellhop:RetryDelays is not valid. Delay 0 is -00:00:01; each delay must be from zero to 30 days.*")]
    [InlineData(null, "31.00:00:00", "Bellhop:RetryDelays is not valid. Delay 0 is 31.00:00:00*")]
    public async Task InvalidGlobalRetrySetting_FailsTheStart_SayingWhatIsWrong(string? maxAttempts, string? delay, string message)
    {
        var configuration = new Dictionary<string, string?>();
        if (maxAttempts is not null)
        {
            configuration["Bellhop:MaxAttempts"] = maxAttempts;
        }

        if (delay is not null)
        {
            configuration["Bellhop:RetryDelays:0"] = delay;
        }

        using var host = HostingTesting.Build(configuration: configuration);

        await FluentActions.Awaiting(() => host.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage(message);
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    public async Task EmptyOrTooManyGlobalDelaysSetInCode_FailTheStart()
    {
        using var empty = HostingTesting.Build(b => b.Configure(o => o.RetryDelays = []));
        using var tooMany = HostingTesting.Build(b => b.Configure(o => o.RetryDelays = [.. Enumerable.Repeat(TimeSpan.FromSeconds(1), 101)]));

        await FluentActions.Awaiting(() => empty.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage("*The list is empty*");
        await FluentActions.Awaiting(() => tooMany.StartAsync(Ct)).Should().ThrowAsync<OptionsValidationException>().WithMessage("*101 delays; at most 100*");
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    [Trait("Req", "TECH-20")]
    public async Task InvalidPerEnqueueRetrySetting_IsRejected_StoringAndLoggingNothing()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, configure: b => b.AddRetryJobs(new RetryLog()));

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new RetryJob(1), new EnqueueOptions { MaxAttempts = 0 }, Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("EnqueueOptions.MaxAttempts is 0, so nothing was stored*");
        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new RetryJob(1), new EnqueueOptions { RetryDelays = [] }, Ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("EnqueueOptions.RetryDelays is not valid, so nothing was stored. The list is empty*");
        await FluentActions.Awaiting(() => node.Client.ScheduleAsync(new RetryJob(1), TimeSpan.FromMinutes(1), new EnqueueOptions { RetryDelays = [TimeSpan.FromDays(-1)] }, Ct))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*Delay 0 is -1.00:00:00*");

        (await store.GetJobAsync(Payloads.NthId(1), Ct)).Should().BeNull();
        node.Logged("JobCreationFailed").Should().BeEmpty("the caller's mistake is thrown, not logged as a failure");
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    [Trait("Req", "TECH-17")]
    public void InvalidJobTypeDelays_FailTheRegistration_OrTheFluentCall()
    {
        var registry = new JobRegistry();

        FluentActions.Invoking(() => registry.Register(typeof(NegativeDelayJob), Handlers.Noop(typeof(NegativeDelayJob))))
            .Should().Throw<InvalidOperationException>().WithMessage("*NegativeDelayJob*[Retry] has invalid delays: Delay 1 is -00:00:01*");
        FluentActions.Invoking(() => registry.Register(typeof(NoDelayJob), Handlers.Noop(typeof(NoDelayJob))))
            .Should().Throw<InvalidOperationException>().WithMessage("*[Retry] has invalid delays: The list is empty*");
        FluentActions.Invoking(() => HostingTesting.Build(b => b.ConfigureJob<RetryJob>(m => m.RetryDelays())))
            .Should().Throw<ArgumentException>().WithMessage("The retry delays are not valid. The list is empty*");
        FluentActions.Invoking(() => HostingTesting.Build(b => b.ConfigureJob<RetryJob>(m => m.RetryDelays(TimeSpan.FromDays(31)))))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    [Trait("Req", "REQ-100")]
    public void NewJob_RefusesRetrySettingsNoStoreShouldKeep()
    {
        FluentActions.Invoking(() => new NewJob("a", "{}", "default", maxAttempts: 0)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => new NewJob("a", "{}", "default", retryDelays: [])).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new NewJob("a", "{}", "default", retryDelays: [NewJob.MaxRetryDelay + TimeSpan.FromTicks(1)])).Should().Throw<ArgumentException>();
        var delays = new List<TimeSpan> { TimeSpan.FromSeconds(3) };
        var job = new NewJob("a", "{}", "default", maxAttempts: 9, retryDelays: delays);
        delays.Add(TimeSpan.FromSeconds(4));
        (job.MaxAttempts, job.RetryDelays.Count).Should().Be((9, 1), "the delays are copied");
    }

    [Fact]
    [Trait("Req", "TECH-26")]
    public void Inspection_TheCoreDefinesAPublicRetryPolicyAndPermanentFailure()
    {
        var core = typeof(IJobStore).Assembly;

        typeof(IRetryPolicy).Assembly.Should().BeSameAs(core);
        typeof(IRetryPolicy).IsPublic.Should().BeTrue();
        typeof(IRetryPolicy).IsInterface.Should().BeTrue();
        var members = typeof(IRetryPolicy).GetMethods();
        members.Should().ContainSingle().Which.Should().Match<MethodInfo>(m =>
            m.Name == "ShouldRetry" && m.ReturnType == typeof(bool) && m.GetParameters().Single().ParameterType == typeof(RetryContext));
        typeof(RetryContext).GetProperties().Select(p => p.Name)
            .Should().BeEquivalentTo("JobId", "JobName", "Queue", "Attempt", "MaxAttempts", "Exception");

        typeof(PermanentJobFailureException).Assembly.Should().BeSameAs(core);
        typeof(PermanentJobFailureException).IsPublic.Should().BeTrue();
        typeof(PermanentJobFailureException).IsSealed.Should().BeFalse("an application derives its own permanent failures");
        typeof(PermanentJobFailureException).BaseType.Should().Be<Exception>();
        new PermanentJobFailureException("bad input", new FormatException()).InnerException.Should().BeOfType<FormatException>();
    }

    [Theory]
    [Trait("Req", "TECH-26")]
    [InlineData(true)]
    [InlineData(false)]
    public void RetryPolicy_IsResolvedFromDependencyInjection_AndOneTheApplicationRegistersReplacesTheDefault(bool beforeAddBellhop)
    {
        using var plain = HostingTesting.Build(b => b.AddWorker());
        plain.Services.GetRequiredService<IRetryPolicy>().Should().BeOfType<DefaultRetryPolicy>();
        new DefaultRetryPolicy().ShouldRetry(null!).Should().BeTrue("with no policy registered every retry with attempts left happens");

        var mine = new ScriptedRetryPolicy(_ => false);
        var builder = HostingTesting.Builder();
        if (beforeAddBellhop)
        {
            builder.Services.AddSingleton<IRetryPolicy>(mine);
        }

        builder.Services.AddBellhop(b => b.AddWorker());
        if (!beforeAddBellhop)
        {
            builder.Services.AddSingleton<IRetryPolicy>(mine);
        }

        using var host = builder.Build();
        host.Services.GetRequiredService<IRetryPolicy>().Should().BeSameAs(mine);
    }
}

[Retry(3, DelaySeconds = [1, -1])]
public sealed record NegativeDelayJob : IJob;

[Retry(3, DelaySeconds = [])]
public sealed record NoDelayJob : IJob;
