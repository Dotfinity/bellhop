using Bellhop.Jobs;
using Bellhop.ScanFixtures.Alpha;
using Bellhop.ScanFixtures.Beta;
using Bellhop.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

public sealed class JobRegistrationTests
{
    private static readonly Type[] _alphaJobs = [typeof(AlphaJob), typeof(AlphaReportJob), typeof(AttributedAlphaJob)];

    private static readonly Type[] _betaJobs = [typeof(BetaJob), typeof(CrossAssemblyJob), typeof(BetaPing), typeof(BetaPong)];

    [Fact]
    [Trait("Req", "TECH-22")]
    public void Scan_RegistersEveryHandlerInTheAssembly_WithItsJobType()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddJobsFromAssemblyContaining<AlphaJob>());
        var registry = host.Services.GetRequiredService<JobRegistry>();

        registry.Registrations.Select(r => r.JobType).Should().BeEquivalentTo(_alphaJobs);
        registry.TryResolve("alpha-report", out var report).Should().BeTrue();
        report!.HandlerType.Should().Be<AlphaReportHandler>();
        registry.TryGet(typeof(CrossAssemblyJob), out _).Should().BeFalse("its handler is in another assembly");
        registry.TryGet(typeof(UnhandledJob), out _).Should().BeFalse("no handler, abstract or open generic, can run it");

        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IJobHandler<AlphaJob>>().Should().BeOfType<AlphaJobHandler>();
        scope.ServiceProvider.GetRequiredService<IJobHandler<AlphaReportJob, int>>().Should().BeOfType<AlphaReportHandler>();
    }

    [Theory]
    [Trait("Req", "TECH-22")]
    [InlineData(true)]
    [InlineData(false)]
    public void ScanOfTwoAssemblies_RegistersTheJobsOfBoth_IncludingOneHandledInTheOther(bool alphaFirst)
    {
        using var host = HostingTesting.Build(bellhop =>
        {
            if (alphaFirst)
            {
                bellhop.AddJobsFromAssemblyContaining<AlphaJob>().AddJobsFromAssemblyContaining<BetaJob>();
            }
            else
            {
                bellhop.AddJobsFromAssemblyContaining<BetaJob>().AddJobsFromAssemblyContaining<AlphaJob>();
            }
        });
        var registry = host.Services.GetRequiredService<JobRegistry>();

        registry.Registrations.Select(r => r.JobType).Should().BeEquivalentTo(_alphaJobs.Concat(_betaJobs));
        registry.TryGet(typeof(CrossAssemblyJob), out var cross).Should().BeTrue();
        cross!.HandlerType.Should().Be<CrossAssemblyJobHandler>();

        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IJobHandler<CrossAssemblyJob>>().Should().BeOfType<CrossAssemblyJobHandler>();
        scope.ServiceProvider.GetRequiredService<IJobHandler<BetaPing>>().Should().BeOfType<PingPongHandler>();
        scope.ServiceProvider.GetRequiredService<IJobHandler<BetaPong>>().Should().BeOfType<PingPongHandler>();
    }

    [Fact]
    [Trait("Req", "TECH-22")]
    public void RepeatedScanAndAddJob_ChangeNothing()
    {
        var services = new ServiceCollection().AddBellhop(bellhop => bellhop
            .AddJobsFromAssemblyContaining<AlphaJob>()
            .AddJob<AlphaJob, AlphaJobHandler>()
            .AddJobsFromAssemblyContaining<AlphaJob>());

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<JobRegistry>().Registrations.Should().HaveCount(_alphaJobs.Length);
        services.Count(d => d.ServiceType == typeof(IJobHandler<AlphaJob>)).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "TECH-22")]
    public void AddJob_RegistersThatJobAndHandlerAlone_WithAHandlerPerScope()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddJob<SumJob, SumJobHandler>());

        var registration = host.Services.GetRequiredService<JobRegistry>().Registrations.Should().ContainSingle().Which;
        registration.JobType.Should().Be<SumJob>();
        registration.HandlerType.Should().Be<SumJobHandler>();

        using var first = host.Services.CreateScope();
        using var second = host.Services.CreateScope();
        var handler = first.ServiceProvider.GetRequiredService<IJobHandler<SumJob, int>>();
        handler.Should().BeOfType<SumJobHandler>();
        first.ServiceProvider.GetRequiredService<IJobHandler<SumJob, int>>().Should().BeSameAs(handler);
        second.ServiceProvider.GetRequiredService<IJobHandler<SumJob, int>>().Should().NotBeSameAs(handler);
    }

    [Fact]
    [Trait("Req", "TECH-22")]
    public void HandlerTheApplicationRegistered_IsKept()
    {
        var mine = new PlainJobHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IJobHandler<PlainJob>>(mine);
        services.AddBellhop(bellhop => bellhop.AddJob<PlainJob, PlainJobHandler>());

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IJobHandler<PlainJob>>().Should().BeSameAs(mine);
    }

    [Fact]
    [Trait("Req", "TECH-22")]
    public void SecondHandlerForOneJob_FailsRegistration_WhetherAddedOrScanned()
    {
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(bellhop => bellhop
                .AddJob<AlphaJob, NoopHandler<AlphaJob>>()
                .AddJobsFromAssemblyContaining<AlphaJob>()))
            .Should().Throw<InvalidOperationException>()
            .WithMessage($"The job type {typeof(AlphaJob).FullName} is already registered with the handler {typeof(NoopHandler<AlphaJob>).FullName}*{typeof(AlphaJobHandler).FullName}*");

        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(bellhop => bellhop
                .AddJob<PlainJob, PlainJobHandler>()
                .AddJob<PlainJob, NoopHandler<PlainJob>>()))
            .Should().Throw<InvalidOperationException>().WithMessage("*A job type has exactly one handler.");
    }

    [Fact]
    [Trait("Req", "TECH-22")]
    public void TypesThatAreNotAJobAndItsHandler_FailRegistration()
    {
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(bellhop => bellhop.AddJob<NotAJob, PlainJobHandler>()))
            .Should().Throw<InvalidOperationException>().WithMessage("*is not a job*");
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(bellhop => bellhop.AddJob<SumJob, PlainJobHandler>()))
            .Should().Throw<InvalidOperationException>().WithMessage("*does not implement IJobHandler<SumJob, Int32>*");
    }

    [Fact]
    [Trait("Req", "TECH-22")]
    public void AddRecurring_IsAcceptedWithAndWithoutPayloadAndOptions_AndDeclaresACodeDefinedJob()
    {
        var payload = new AlphaJob("from code");
        var berlin = new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" };
        using var host = HostingTesting.Build(bellhop => bellhop
            .AddJob<AlphaJob, AlphaJobHandler>()
            .AddRecurring<AlphaJob>("bare", Cron.Daily(3))
            .AddRecurring("with-payload", "0 4 * * *", payload)
            .AddRecurring<AlphaJob>("with-options", Schedule.Every(TimeSpan.FromMinutes(15)), options: berlin)
            .AddRecurring("with-both", Cron.Hourly(5), payload, berlin));
        var registry = host.Services.GetRequiredService<JobRegistry>();
        registry.TryGet(typeof(AlphaJob), out var registration).Should().BeTrue();

        var recurring = registry.GetMetadata(registration!).Recurring;

        recurring.Keys.Should().BeEquivalentTo("bare", "with-payload", "with-options", "with-both");
        recurring["bare"].Job.Should().BeNull();
        recurring["bare"].Options.Should().Be(new RecurringJobOptions(), "UTC is the default");
        recurring["bare"].Schedule.ToString().Should().Be("0 3 * * *");
        recurring["with-payload"].Job.Should().BeSameAs(payload);
        recurring["with-payload"].Schedule.ToString().Should().Be("0 4 * * *");
        recurring["with-payload"].Options.Should().Be(new RecurringJobOptions());
        recurring["with-options"].Job.Should().BeNull();
        recurring["with-options"].Options.Should().Be(berlin);
        recurring["with-options"].Schedule.ToString().Should().Be("@every 00:15:00");
        recurring["with-both"].Job.Should().BeSameAs(payload);
        recurring["with-both"].Options.Should().Be(berlin);
    }

    [Theory]
    [Trait("Req", "TECH-22")]
    [InlineData("", "0 3 * * *", null, null, "*\"\" is not a valid recurring job name*")]
    [InlineData(" padded", "0 3 * * *", null, null, "*\" padded\" is not a valid recurring job name*")]
    [InlineData("nightly", "0 3 * *", null, null, "The recurring job \"nightly\" has an invalid schedule: The cron expression \"0 3 * *\" is not valid*")]
    [InlineData("nightly", "0 3 * * *", TimeMode.Local, null, "The recurring job \"nightly\" has invalid options:*")]
    [InlineData("nightly", "0 3 * * *", TimeMode.Utc, "Europe/Berlin", "The recurring job \"nightly\" has invalid options:*")]
    [InlineData("nightly", "0 3 * * *", TimeMode.Local, "Mars/Olympus_Mons", "The recurring job \"nightly\" has invalid options:*")]
    public void InvalidRecurringDeclaration_FailsRegistration(string name, string schedule, TimeMode? mode, string? zone, string message)
    {
        var options = mode is null ? null : new RecurringJobOptions { TimeMode = mode.Value, TimeZone = zone };

        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(bellhop => bellhop.AddRecurring<AlphaJob>(name, schedule, options: options)))
            .Should().Throw<ArgumentException>().WithMessage(message);
    }

    [Fact]
    [Trait("Req", "TECH-22")]
    public void RecurringNameDeclaredTwiceInCode_FailsRegistration()
    {
        FluentActions.Invoking(() => new ServiceCollection().AddBellhop(bellhop => bellhop
                .AddRecurring<AlphaJob>("nightly", Cron.Daily(3))
                .AddRecurring<AlphaJob>("nightly", Cron.Daily(4))))
            .Should().Throw<InvalidOperationException>()
            .WithMessage($"AddRecurring was called twice for the recurring job \"nightly\" of {typeof(AlphaJob).FullName}; declare it once.");
    }

    [Theory]
    [Trait("Req", "TECH-22")]
    [InlineData("configure")]
    [InlineData("recurring")]
    public async Task FluentConfigurationOfAnUnregisteredJob_FailsTheStart_AndIsLogged(string call)
    {
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder();
        builder.Logging.AddProvider(logs);
        builder.Services.AddBellhop(bellhop =>
        {
            bellhop.AddJob<AlphaJob, AlphaJobHandler>().AddWorker();
            _ = call == "configure"
                ? bellhop.ConfigureJob<BetaJob>(job => job.Queue("q"))
                : bellhop.AddRecurring<BetaJob>("beta", Cron.Daily(1));
        });
        using var host = builder.Build();

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"Bellhop's jobs are not registered correctly: {typeof(BetaJob).FullName} is configured with ConfigureJob or AddRecurring but is not registered; register it with AddJob<BetaJob, THandler>()*");

        logs.Entries.Should().ContainSingle(e => e.EventId.Name == "NodeStartFailed");
        host.Node().Store.Should().BeNull();
        host.WorkerIsRunning().Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "TECH-22")]
    public async Task OneRecurringNameOnTwoJobTypes_FailsTheStart()
    {
        using var host = HostingTesting.Build(bellhop => bellhop
            .AddJobsFromAssemblyContaining<AlphaJob>()
            .AddRecurring<AlphaJob>("alpha-nightly", Cron.Daily(2)));

        await FluentActions.Awaiting(() => host.StartAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*The recurring job \"alpha-nightly\" is declared by both {typeof(AlphaJob).FullName} and {typeof(AttributedAlphaJob).FullName}; give each recurring job its own name.");
    }

    [Theory]
    [Trait("Req", "INV-123")]
    [Trait("Req", "TECH-22")]
    [InlineData(true)]
    [InlineData(false)]
    public void FluentValue_WinsOverTheAttribute_WithTheScanBeforeOrAfterTheFluentCall(bool scanFirst)
    {
        using var host = HostingTesting.Build(bellhop =>
        {
            if (scanFirst)
            {
                bellhop.AddJobsFromAssemblyContaining<AlphaJob>();
            }

            bellhop.ConfigureJob<AttributedAlphaJob>(job => job.Queue("fluent-queue"));
            bellhop.AddRecurring<AttributedAlphaJob>("alpha-nightly", Cron.Daily(5));

            if (!scanFirst)
            {
                bellhop.AddJobsFromAssemblyContaining<AlphaJob>();
            }
        });
        var registry = host.Services.GetRequiredService<JobRegistry>();
        registry.TryGet(typeof(AttributedAlphaJob), out var registration).Should().BeTrue();

        var metadata = registry.GetMetadata(registration!);

        metadata.Queue.Should().Be("fluent-queue");
        metadata.Priority.Should().Be(1, "the attribute still sets what the fluent calls leave alone");
        metadata.Recurring.Should().ContainSingle().Which.Value.Schedule.ToString().Should().Be(Cron.Daily(5).ToString());
    }

    [Fact]
    [Trait("Req", "INV-123")]
    public void ThroughAddBellhop_FluentThenAttributeThenUnset_ForRandomChoicesAndOrders()
    {
        RandomCases.ForAll(200, random =>
        {
            var queue = random.Chance() ? $"queue-{random.Next(5)}" : null;
            var priority = random.Chance() ? random.Next(-10, 10) : (int?)null;
            var retry = random.Chance() ? random.Next(1, 9) : (int?)null;
            var recurringHour = random.Chance() ? random.Next(24) : (int?)null;
            var registerAt = random.Next(3);
            var useScan = random.Chance();

            using var host = HostingTesting.Build(bellhop =>
            {
                for (var step = 0; step < 3; step++)
                {
                    if (step == registerAt)
                    {
                        _ = useScan
                            ? bellhop.AddJobsFromAssemblyContaining<AlphaJob>()
                            : bellhop.AddJob<AttributedAlphaJob, AttributedAlphaJobHandler>();
                    }
                    else if (step == (registerAt + 1) % 3)
                    {
                        bellhop.ConfigureJob<AttributedAlphaJob>(job =>
                        {
                            _ = queue is null ? job : job.Queue(queue);
                            _ = priority is null ? job : job.Priority(priority.Value);
                            _ = retry is null ? job : job.Retry(retry.Value);
                        });
                    }
                    else if (recurringHour is { } hour)
                    {
                        bellhop.AddRecurring<AttributedAlphaJob>("alpha-nightly", Cron.Daily(hour));
                    }
                }
            });
            var registry = host.Services.GetRequiredService<JobRegistry>();
            registry.TryGet(typeof(AttributedAlphaJob), out var registration).Should().BeTrue();

            var metadata = registry.GetMetadata(registration!);

            metadata.Queue.Should().Be(queue ?? "attribute-queue");
            metadata.Priority.Should().Be(priority ?? 1);
            metadata.MaxAttempts.Should().Be(retry);
            metadata.Recurring["alpha-nightly"].Schedule.ToString().Should().Be(Cron.Daily(recurringHour ?? 3).ToString());
        });
    }

    [Fact]
    [Trait("Req", "TECH-22")]
    public async Task RegisteredJobsWithRecurringDeclarations_Start()
    {
        using var host = HostingTesting.Build(bellhop => bellhop
            .AddJobsFromAssemblyContaining<AlphaJob>()
            .AddJobsFromAssemblyContaining<BetaJob>()
            .AddRecurring<BetaJob>("beta-hourly", "0 * * * *", new BetaJob(1))
            .ConfigureJob<BetaPing>(job => job.Priority(5))
            .AddWorker());

        await host.StartAsync(TestContext.Current.CancellationToken);

        host.WorkerIsRunning().Should().BeTrue();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
