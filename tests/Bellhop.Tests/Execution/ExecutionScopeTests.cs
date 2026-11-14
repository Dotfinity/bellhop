using System.Collections.Concurrent;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Execution;

/// <summary>Each execution resolves its handler in a scope of its own, which is disposed when the execution ends.</summary>
public sealed class ExecutionScopeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-122")]
    [Trait("Req", "TECH-35")]
    public async Task EachExecution_GetsItsOwnScopedServices_SharedWithinIt_AndDisposedWhenItEnds()
    {
        var log = new ScopeLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddScopeJobs(log));

        // Two at once, then one after them, one of which throws.
        var first = (await node.Client.EnqueueAsync(new ScopeJob(1, Hold: true), ct: Ct)).JobId;
        var second = (await node.Client.EnqueueAsync(new ScopeJob(2, Hold: true, Throw: true), ct: Ct)).JobId;
        await node.RunUntilAsync(() => log.Holding == 2, "two executions run at once");
        log.Release();
        await node.RunUntilAsync(() => store.Job(first).State == JobState.Succeeded, "the first succeeded");
        await node.RunUntilAsync(() => node.Logged("JobExecutionFailed").Count == 1, "the second failed");
        var third = (await node.Client.EnqueueAsync(new ScopeJob(3), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(third).State == JobState.Succeeded, "the third succeeded");
        await Eventually.Async(() => log.Disposed.Count == 6, "every scope was disposed");

        var executions = new[] { log.Executions[1], log.Executions[2], log.Executions[3] };
        executions.Select(e => e.AsyncProbe).Should().OnlyHaveUniqueItems("each execution has its own scoped instance");
        executions.Select(e => e.SyncProbe).Should().OnlyHaveUniqueItems();
        executions.Should().AllSatisfy(e =>
        {
            e.AsyncProbeResolvedAgain.Should().Be(e.AsyncProbe, "within one execution everything shares the scope's instance");
            e.SyncProbeResolvedAgain.Should().Be(e.SyncProbe);
        });
        foreach (var execution in executions)
        {
            log.Disposed.Should().Contain($"DisposeAsync {execution.AsyncProbe}", "an IAsyncDisposable service is disposed asynchronously");
            log.Disposed.Should().Contain($"Dispose {execution.SyncProbe}", "an IDisposable-only service is disposed");
            log.Disposed.Should().NotContain($"Dispose {execution.AsyncProbe}");
        }
    }

    [Fact]
    [Trait("Req", "INV-122")]
    public async Task ServiceThatThrowsWhileItsScopeIsDisposed_IsLogged_AndTheHandlersSuccessStands()
    {
        var log = new ScopeLog { DisposeFailure = new InvalidOperationException("cannot close") };
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddScopeJobs(log));

        var id = (await node.Client.EnqueueAsync(new ScopeJob(1), ct: Ct)).JobId;
        await node.RunUntilAsync(() => store.Job(id).State == JobState.Succeeded, "the job succeeded");

        var entry = node.Logged("ExecutionScopeDisposalFailed").Should().ContainSingle().Subject;
        (entry.EventId.Id, entry.Level).Should().Be((2035, LogLevel.Error));
        entry.Message.Should().Contain(id.Value);
        entry.Exception.Should().BeSameAs(log.DisposeFailure);
    }

    [Fact]
    [Trait("Req", "TECH-13")]
    [Trait("Req", "SCN-100")]
    [Trait("Req", "INV-122")]
    public async Task FireAndForget_RunsOnAThirdPartyContainer_ThroughItsServiceProviderFactory()
    {
        var log = new ScopeLog();
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var clock = new FakeTimeProvider(JobNode.Start);
        var builder = HostingTesting.Builder();
        builder.ConfigureContainer(new AutofacServiceProviderFactory(), autofac => autofac.RegisterInstance(log).ExternallyOwned());
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddBellhop(b =>
        {
            b.UseStore(store).AddWorker().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>();
            b.Services.AddScoped<AsyncProbe>().AddScoped<SyncProbe>();
            b.AddJob<ScopeJob, ScopeJobHandler>();
        });
        using var host = builder.Build();
        host.Services.Should().BeOfType<AutofacServiceProvider>("the host runs on Autofac");
        await host.StartAsync(Ct);
        try
        {
            var client = host.Services.GetRequiredService<IJobClient>();
            var email = (await client.EnqueueAsync(new SendWelcomeEmail("ada@example.com"), ct: Ct)).JobId;
            var scoped = (await client.EnqueueAsync(new ScopeJob(1), ct: Ct)).JobId;
            await Eventually.Async(
                () => store.Job(email).State == JobState.Succeeded && store.Job(scoped).State == JobState.Succeeded,
                "both jobs succeeded on Autofac",
                () => clock.Advance(TimeSpan.FromSeconds(1)));

            store.Job(email).Attempt.Should().Be(1);
            store.History(email).Select(t => t.To).Should().Equal(JobState.Enqueued, JobState.Processing, JobState.Succeeded);
            var execution = log.Executions[1];
            execution.AsyncProbeResolvedAgain.Should().Be(execution.AsyncProbe);
            await Eventually.Async(() => log.Disposed.Count == 2, "Autofac disposed the execution's scope");
            log.Disposed.Should().Contain($"DisposeAsync {execution.AsyncProbe}").And.Contain($"Dispose {execution.SyncProbe}");
        }
        finally
        {
            await host.StopAsync(Ct);
        }
    }

    [Fact]
    [Trait("Req", "TECH-13")]
    public void Core_ResolvesThroughIServiceProviderAlone_AndCallsNoContainerSpecificApi()
    {
        var referenced = CoreAssembly.ReferencedMembers();

        referenced.Should().Contain("Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateAsyncScope");
        referenced.Should().Contain("Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService");
        typeof(IJob).Assembly.GetReferencedAssemblies().Select(a => a.Name)
            .Should().OnlyContain(name => name!.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) || name == "netstandard");
    }
}

public sealed record ScopeJob(int Number, bool Hold = false, bool Throw = false) : IJob;

public sealed class AsyncProbe(ScopeLog log) : IAsyncDisposable, IDisposable
{
    public Guid Id { get; } = Guid.NewGuid();

    public ValueTask DisposeAsync()
    {
        log.Disposed.Enqueue($"DisposeAsync {Id}");
        return log.DisposeFailure is { } failure ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
    }

    // Also IDisposable, so the test sees that the asynchronous form is the one chosen.
    public void Dispose() => log.Disposed.Enqueue($"Dispose {Id}");
}

public sealed class SyncProbe(ScopeLog log) : IDisposable
{
    public Guid Id { get; } = Guid.NewGuid();

    public void Dispose() => log.Disposed.Enqueue($"Dispose {Id}");
}

public sealed class ScopeJobHandler(AsyncProbe asyncProbe, SyncProbe syncProbe, IServiceProvider services, ScopeLog log) : IJobHandler<ScopeJob>
{
    public async Task HandleAsync(ScopeJob job, JobContext ctx, CancellationToken ct)
    {
        log.Executions[job.Number] = new ScopeLog.Execution(
            asyncProbe.Id,
            syncProbe.Id,
            services.GetRequiredService<AsyncProbe>().Id,
            services.GetRequiredService<SyncProbe>().Id);
        if (job.Hold)
        {
            await log.HoldAsync();
        }

        if (job.Throw)
        {
            throw new InvalidOperationException($"scope job {job.Number} fails");
        }
    }
}

public sealed class ScopeLog
{
    private readonly TaskCompletionSource _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _holding;

    public ConcurrentDictionary<int, Execution> Executions { get; } = new();

    public ConcurrentQueue<string> Disposed { get; } = new();

    public Exception? DisposeFailure { get; init; }

    public int Holding => Volatile.Read(ref _holding);

    public Task HoldAsync()
    {
        Interlocked.Increment(ref _holding);
        return _hold.Task;
    }

    public void Release() => _hold.TrySetResult();

    public sealed record Execution(Guid AsyncProbe, Guid SyncProbe, Guid AsyncProbeResolvedAgain, Guid SyncProbeResolvedAgain);
}

internal static class ScopeTesting
{
    public static BellhopBuilder AddScopeJobs(this BellhopBuilder bellhop, ScopeLog log)
    {
        bellhop.Services.AddSingleton(log).AddScoped<AsyncProbe>().AddScoped<SyncProbe>();
        return bellhop.AddJob<ScopeJob, ScopeJobHandler>();
    }
}
