using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>What a handler sees of its execution: the JobContext, the accessor, and the test factory.</summary>
public sealed class JobContextTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-16")]
    [Trait("Req", "SCN-100")]
    public async Task Context_ShowsTheJobsIdNameAttemptMaxAttemptsEnqueueTimeAndQueue()
    {
        var gate = new WaitGate();
        gate.ReleaseAll();
        var storeTime = JobNode.Start.AddMinutes(42);
        var store = new InMemoryJobStore(new ManualClock(storeTime));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddWaitJobs(gate));

        var id = (await node.Client.EnqueueAsync(new WaitJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var context = gate.Contexts[1];
        (context.JobId, context.JobName, context.Attempt, context.MaxAttempts).Should().Be((id, "WaitJob", 1, 5));
        (context.EnqueuedAt, context.ScheduledAt, context.Queue).Should().Be((storeTime, (DateTimeOffset?)null, "default"));
        context.Tags.Should().BeEmpty();
        (context.ParentId, context.BatchId).Should().Be(((JobId?)null, (string?)null));
        context.CorrelationId.Should().MatchRegex("^[0-9a-f]{32}$", "a job enqueued with no source to capture from gets a new random id");
        context.TraceContext.Should().Be(default(ActivityContext));
        context.Parameters.TryGet<string>("tenant", out _).Should().BeFalse("a job enqueued without parameters has none");
        await context.ReportProgressAsync(0.5, "half way");
        await FluentActions.Awaiting(() => context.ReportProgressAsync(1.5)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await FluentActions.Awaiting(() => context.ReportProgressAsync(double.NaN)).Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    [Trait("Req", "TECH-16")]
    public async Task Context_OfAScheduledJob_ShowsItsScheduledTime_AndMaxAttemptsFromItsType()
    {
        var gate = new WaitGate();
        gate.ReleaseAll();
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddWaitJobs(gate).ConfigureJob<WaitJob>(j => j.Retry(3)));

        var at = JobNode.Start.AddMinutes(10);
        var id = (await node.Client.ScheduleAsync(new WaitJob(1), at, ct: Ct)).JobId;
        storeClock.Now = at;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the scheduled job ran");

        var context = gate.Contexts[1];
        (context.ScheduledAt, context.EnqueuedAt, context.MaxAttempts).Should().Be(((DateTimeOffset?)at, JobNode.Start, 3));
    }

    [Fact]
    [Trait("Req", "TECH-16")]
    public async Task EntriesWrittenThroughTheContextsLogger_CarryTheJobsId()
    {
        var scoped = new ScopeCapturingLoggerProvider();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(
            store,
            worker: true,
            configure: b =>
            {
                b.Services.AddLogging(logging => logging.AddProvider(scoped));
                b.AddJob<LoggingJob, LoggingJobHandler>();
            });

        var id = (await node.Client.EnqueueAsync(new LoggingJob("hello from the handler"), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var entry = scoped.Entries.Should().ContainSingle(e => e.Message == "hello from the handler").Subject;
        entry.Category.Should().Be(typeof(LoggingJobHandler).FullName);
        entry.Scope.Should().Contain(new KeyValuePair<string, object?>("JobId", id.Value))
            .And.Contain(new KeyValuePair<string, object?>("JobName", "LoggingJob"))
            .And.Contain(new KeyValuePair<string, object?>("Attempt", 1));
    }

    [Fact]
    [Trait("Req", "TECH-34")]
    public async Task ServiceResolvedDuringAnExecution_ReadsTheHandlersContext_AlsoAfterAwaits()
    {
        var log = new AccessorLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddAccessorJobs(log));

        var id = (await node.Client.EnqueueAsync(new AccessorJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var seen = log.Seen[1];
        seen.Handler.Should().NotBeNull();
        seen.InConstructor.Should().BeSameAs(seen.Handler, "the context is current before the handler's services are resolved");
        seen.AfterYield.Should().BeSameAs(seen.Handler);
        seen.AfterDelay.Should().BeSameAs(seen.Handler);
        node.Host.Services.GetRequiredService<IJobContextAccessor>().JobContext.Should().BeNull("outside any execution there is none");
    }

    [Fact]
    [Trait("Req", "TECH-34")]
    public async Task TwoExecutionsAtOnce_EachSeeOnlyTheirOwnContext_AndAnEndedOneIsNotSeenByWorkItLeftBehind()
    {
        var log = new AccessorLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddAccessorJobs(log));

        var first = (await node.Client.EnqueueAsync(new AccessorJob(1, Hold: true), ct: Ct)).JobId;
        var second = (await node.Client.EnqueueAsync(new AccessorJob(2, Hold: true), ct: Ct)).JobId;
        await node.RunUntilAsync(() => log.Holding == 2, "both handlers run at once");
        log.Release();
        await node.RunUntilAsync(
            () => store.Job(first).State == JobState.Succeeded && store.Job(second).State == JobState.Succeeded, "both succeeded");

        log.Seen[1].AfterDelay!.JobId.Should().Be(first);
        log.Seen[2].AfterDelay!.JobId.Should().Be(second);

        log.ReleaseLeftBehind();
        await Eventually.Async(() => log.LeftBehind.Count == 2, "the work left behind ran");
        log.LeftBehind.Should().AllSatisfy(context => context.Should().BeNull("the execution that started it has ended"));
    }

    [Fact]
    [Trait("Req", "TECH-34")]
    [Trait("Req", "NFR-53")]
    public async Task TwoBellhopInstancesInOneProcess_EachAccessorSeesOnlyItsOwnExecutions()
    {
        var logA = new AccessorLog();
        var logB = new AccessorLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var a = await JobNode.StartAsync(store, worker: true, configure: b => b.AddAccessorJobs(logA).AddWorker(o => o.Queues = ["a"]));
        await using var b = await JobNode.StartAsync(store, worker: true, configure: c => c.AddAccessorJobs(logB).AddWorker(o => o.Queues = ["b"]));
        logA.Other = b.Host.Services.GetRequiredService<IJobContextAccessor>();
        logB.Other = a.Host.Services.GetRequiredService<IJobContextAccessor>();

        var onA = (await a.Client.EnqueueAsync(new AccessorJob(1), new EnqueueOptions { Queue = "a" }, Ct)).JobId;
        var onB = (await a.Client.EnqueueAsync(new AccessorJob(2), new EnqueueOptions { Queue = "b" }, Ct)).JobId;
        await Eventually.Async(
            () => store.Job(onA).State == JobState.Succeeded && store.Job(onB).State == JobState.Succeeded,
            "each node ran its job",
            () =>
            {
                a.Clock.Advance(a.PollInterval);
                b.Clock.Advance(b.PollInterval);
            });

        (logA.Seen[1].Handler!.JobId, logA.Seen[1].InOther).Should().Be((onA, (JobContext?)null));
        (logB.Seen[2].Handler!.JobId, logB.Seen[2].InOther).Should().Be((onB, (JobContext?)null));
    }

    [Fact]
    [Trait("Req", "TECH-34")]
    [Trait("Req", "NFR-53")]
    public void Accessor_IsBackedByAnAsyncLocalOfItsOwn_AndHoldsNoStaticState()
    {
        var accessor = typeof(JobContextAccessor);
        var fields = accessor.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        fields.Should().ContainSingle(f => !f.IsStatic && f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(AsyncLocal<>));
        fields.Should().NotContain(f => f.IsStatic);
        typeof(IJobContextAccessor).IsAssignableFrom(accessor).Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "TECH-104")]
    [Trait("Req", "TECH-16")]
    public async Task CreateForTest_BuildsAContextWithoutInfrastructure_ThatAHandlerCanBeCalledWith()
    {
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(logging => logging.AddProvider(logs));
        var logger = factory.CreateLogger("handler-test");
        var progress = new List<(double, string?)>();
        var trace = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        List<string> tags = ["tenant:acme"];
        var context = JobContext.CreateForTest(
            jobId: new JobId("job-7"),
            jobName: "send-welcome-email",
            attempt: 2,
            maxAttempts: 4,
            enqueuedAt: JobNode.Start,
            scheduledAt: JobNode.Start.AddHours(1),
            queue: "mail",
            tags: tags,
            parentId: new JobId("job-1"),
            batchId: "batch-9",
            correlationId: "order-42",
            traceContext: trace,
            logger: logger,
            onProgress: (fraction, message) =>
            {
                progress.Add((fraction, message));
                return Task.CompletedTask;
            });

        await new ProgressReportingHandler().HandleAsync(new SendWelcomeEmail("ada@example.com"), context, Ct);

        (context.JobId, context.JobName, context.Attempt, context.MaxAttempts).Should().Be((new JobId("job-7"), "send-welcome-email", 2, 4));
        (context.EnqueuedAt, context.ScheduledAt, context.Queue).Should().Be((JobNode.Start, (DateTimeOffset?)JobNode.Start.AddHours(1), "mail"));
        context.Tags.Should().Equal(tags);
        (context.ParentId, context.BatchId, context.CorrelationId, context.TraceContext).Should().Be((new JobId("job-1"), "batch-9", "order-42", trace));
        context.Logger.Should().BeSameAs(logger);
        progress.Should().Equal((0.25, "started"), (1.0, null));
        logs.Entries.Should().ContainSingle(e => e.Message == "sending to ada@example.com");
    }

    [Fact]
    [Trait("Req", "TECH-104")]
    public async Task CreateForTest_HasUsableDefaults_AndRejectsAContextNoJobCouldHave()
    {
        var context = JobContext.CreateForTest();

        (context.JobId.Value, context.JobName, context.Attempt, context.MaxAttempts, context.Queue).Should().Be(("test-job-1", "test-job", 1, 5, "default"));
        context.EnqueuedAt.Should().Be(DateTimeOffset.UnixEpoch);
        context.Logger.IsEnabled(LogLevel.Critical).Should().BeFalse("the default logger discards everything");
        await context.ReportProgressAsync(0.5);
        context.Tags.Should().BeEmpty();

        FluentActions.Invoking(() => JobContext.CreateForTest(attempt: 0)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => JobContext.CreateForTest(attempt: 3, maxAttempts: 2)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => JobContext.CreateForTest(jobName: " ")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => JobContext.CreateForTest(queue: "")).Should().Throw<ArgumentException>();
    }

    [Fact]
    [Trait("Req", "TECH-16")]
    public void JobContext_ExposesEveryMemberTheSpecificationNames()
    {
        var members = typeof(JobContext).GetMembers(BindingFlags.Public | BindingFlags.Instance).Select(m => m.Name).ToHashSet(StringComparer.Ordinal);

        members.Should().Contain(
        [
            "JobId", "JobName", "Attempt", "MaxAttempts", "EnqueuedAt", "ScheduledAt", "Queue", "Tags", "ParentId", "BatchId",
            "CorrelationId", "Parameters", "Logger", "ReportProgressAsync", "TraceContext",
        ]);
        typeof(JobContext).GetMethod(nameof(JobContext.ReportProgressAsync))!.GetParameters().Select(p => p.ParameterType)
            .Should().Equal(typeof(double), typeof(string));
        typeof(JobContext).GetProperty(nameof(JobContext.Logger))!.PropertyType.Should().Be<ILogger>();
        typeof(JobContext).GetConstructors().Should().BeEmpty("a context is built by the worker or by CreateForTest");
    }

    private sealed class ProgressReportingHandler : IJobHandler<SendWelcomeEmail>
    {
        public async Task HandleAsync(SendWelcomeEmail job, JobContext ctx, CancellationToken ct)
        {
            await ctx.ReportProgressAsync(0.25, "started");
#pragma warning disable CA1848, CA1873 // A handler written the plain way, as an application's would be.
            ctx.Logger.LogInformation("sending to {Email}", job.Email);
#pragma warning restore CA1848, CA1873
            await ctx.ReportProgressAsync(1);
        }
    }
}

public sealed record LoggingJob(string Message) : IJob;

public sealed class LoggingJobHandler : IJobHandler<LoggingJob>
{
    public Task HandleAsync(LoggingJob job, JobContext ctx, CancellationToken ct)
    {
#pragma warning disable CA1848, CA2254 // The test logs a message it was given, the plain way.
        ctx.Logger.LogInformation(job.Message);
#pragma warning restore CA1848, CA2254
        return Task.CompletedTask;
    }
}

public sealed record AccessorJob(int Number, bool Hold = false) : IJob;

/// <summary>Reads the accessor when it is constructed, before the handler is.</summary>
public sealed class ContextReader(IJobContextAccessor accessor)
{
    public JobContext? AtConstruction { get; } = accessor.JobContext;
}

public sealed class AccessorJobHandler(ContextReader reader, IJobContextAccessor accessor, AccessorLog log) : IJobHandler<AccessorJob>
{
    public async Task HandleAsync(AccessorJob job, JobContext ctx, CancellationToken ct)
    {
        var seen = new AccessorLog.Sighting { Handler = ctx, InConstructor = reader.AtConstruction, InOther = log.Other?.JobContext };
        await Task.Yield();
        seen.AfterYield = accessor.JobContext;
        if (job.Hold)
        {
            await log.HoldAsync();
        }

        await Task.Delay(1, CancellationToken.None);
        seen.AfterDelay = accessor.JobContext;
        log.Seen[job.Number] = seen;

        // Work the execution leaves behind, which reads the accessor only after the execution has ended.
        _ = Task.Run(
            async () =>
            {
                await log.LeftBehindGate;
                log.LeftBehind.Enqueue(accessor.JobContext);
            },
            CancellationToken.None);
    }
}

/// <summary>What accessor handlers saw; one per host.</summary>
public sealed class AccessorLog
{
    private readonly TaskCompletionSource _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _leftBehind = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _holding;

    public ConcurrentDictionary<int, Sighting> Seen { get; } = new();

    public ConcurrentQueue<JobContext?> LeftBehind { get; } = new();

    /// <summary>Another Bellhop instance's accessor, which must see none of this instance's executions.</summary>
    public IJobContextAccessor? Other { get; set; }

    public int Holding => Volatile.Read(ref _holding);

    public Task LeftBehindGate => _leftBehind.Task;

    public Task HoldAsync()
    {
        Interlocked.Increment(ref _holding);
        return _hold.Task;
    }

    public void Release() => _hold.TrySetResult();

    public void ReleaseLeftBehind() => _leftBehind.TrySetResult();

    public sealed class Sighting
    {
        public JobContext? Handler { get; init; }

        public JobContext? InConstructor { get; init; }

        public JobContext? InOther { get; init; }

        public JobContext? AfterYield { get; set; }

        public JobContext? AfterDelay { get; set; }
    }
}

internal static class AccessorTesting
{
    public static BellhopBuilder AddAccessorJobs(this BellhopBuilder bellhop, AccessorLog log)
    {
        bellhop.Services.AddSingleton(log);
        bellhop.Services.AddScoped<ContextReader>();
        return bellhop.AddJob<AccessorJob, AccessorJobHandler>();
    }
}

/// <summary>Captures entries with the values of the scopes they were written in.</summary>
public sealed class ScopeCapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public ConcurrentQueue<ScopedEntry> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new ScopeLogger(categoryName, this);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    public sealed record ScopedEntry(string Category, string Message, IReadOnlyList<KeyValuePair<string, object?>> Scope);

    private sealed class ScopeLogger(string category, ScopeCapturingLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull =>
            provider._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = new List<KeyValuePair<string, object?>>();
            provider._scopes.ForEachScope(
                (scope, collected) =>
                {
                    if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        collected.AddRange(pairs);
                    }
                },
                values);
            provider.Entries.Enqueue(new ScopedEntry(category, formatter(state, exception), values));
        }
    }
}
