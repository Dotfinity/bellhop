using System.Collections.Concurrent;
using Bellhop.Execution;
using Bellhop.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Execution;

/// <summary>
/// A job whose handler records that it ran, reads <paramref name="ReadKey"/> from its parameters, sets
/// <paramref name="WriteKey"/> to <paramref name="WriteValue"/>, and throws when asked.
/// </summary>
public sealed record PipeJob(int Number, string? ReadKey = null, string? WriteKey = null, int WriteValue = 0, bool Throw = false) : IJob;

/// <summary>A second job type, for middleware filtered to <see cref="PipeJob"/>.</summary>
public sealed record OtherPipeJob(int Number) : IJob;

/// <summary>A scoped service, so a test sees which instance middleware and the handler of one execution got.</summary>
public sealed class ExecutionProbe
{
    public Guid Id { get; } = Guid.NewGuid();
}

/// <summary>What the pipeline's middleware and handlers did, in order. One per host.</summary>
public sealed class PipelineLog
{
    public ConcurrentQueue<string> Steps { get; } = new();

    /// <summary>The probe each step saw, by "who number", such as "handler 1" or "ProbeMiddleware 1".</summary>
    public ConcurrentDictionary<string, Guid> Probes { get; } = new();

    /// <summary>What each step read from the parameters, by "who number".</summary>
    public ConcurrentDictionary<string, object?> Reads { get; } = new();

    public IReadOnlyList<string> StepsOf(int number) =>
        [.. Steps.Where(s => s.EndsWith($" {number}", StringComparison.Ordinal)).Select(s => s[..s.LastIndexOf(' ')])];

    internal static int NumberOf(JobExecutionContext ctx) => ctx.Job switch
    {
        PipeJob job => job.Number,
        OtherPipeJob job => job.Number,
        _ => -1,
    };
}

public sealed class PipeJobHandler(PipelineLog log, ExecutionProbe probe) : IJobHandler<PipeJob>
{
    public Task HandleAsync(PipeJob job, JobContext ctx, CancellationToken ct)
    {
        log.Steps.Enqueue($"handler {job.Number}");
        log.Probes[$"handler {job.Number}"] = probe.Id;
        if (job.ReadKey is { } readKey)
        {
            log.Reads[$"handler {job.Number}"] = ctx.Parameters.TryGet<string>(readKey, out var value) ? value : null;
        }

        if (job.WriteKey is { } writeKey)
        {
            ctx.Parameters.Set(writeKey, job.WriteValue);
        }

        return job.Throw ? throw new InvalidOperationException($"pipe job {job.Number} fails") : Task.CompletedTask;
    }
}

public sealed class OtherPipeJobHandler(PipelineLog log) : IJobHandler<OtherPipeJob>
{
    public Task HandleAsync(OtherPipeJob job, JobContext ctx, CancellationToken ct)
    {
        log.Steps.Enqueue($"handler {job.Number}");
        return Task.CompletedTask;
    }
}

/// <summary>Records its name before and after the rest of the pipeline.</summary>
public abstract class StepMiddleware(PipelineLog log) : IJobMiddleware
{
    public async Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next)
    {
        var number = PipelineLog.NumberOf(ctx);
        log.Steps.Enqueue($"{GetType().Name} before {number}");
        await next(ctx);
        log.Steps.Enqueue($"{GetType().Name} after {number}");
    }
}

public sealed class MiddlewareA(PipelineLog log) : StepMiddleware(log);

public sealed class MiddlewareB(PipelineLog log) : StepMiddleware(log);

public sealed class OnlyPipeJobsMiddleware(PipelineLog log) : StepMiddleware(log);

/// <summary>Records the scoped probe it was given and the one the scope resolves when it runs.</summary>
public sealed class ProbeMiddleware(PipelineLog log, ExecutionProbe probe) : IJobMiddleware
{
    public Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next)
    {
        var number = PipelineLog.NumberOf(ctx);
        log.Probes[$"ProbeMiddleware {number}"] = probe.Id;
        log.Probes[$"ProbeMiddleware services {number}"] = ctx.Services.GetRequiredService<ExecutionProbe>().Id;
        return next(ctx);
    }
}

/// <summary>Sets "tenant" before the handler and reads "handled" after it.</summary>
public sealed class ParameterMiddleware(PipelineLog log) : IJobMiddleware
{
    public async Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next)
    {
        var number = PipelineLog.NumberOf(ctx);
        log.Reads[$"middleware before {number}"] = ctx.Parameters.TryGet<string>("tenant", out var stored) ? stored : null;
        ctx.Parameters.Set("tenant", $"acme-{number}");
        await next(ctx);
        log.Reads[$"middleware after {number}"] = ctx.Parameters.TryGet<int>("handled", out var handled) ? handled : null;
    }
}

/// <summary>Ends every execution without calling the rest of the pipeline.</summary>
public sealed class ShortCircuitMiddleware(PipelineLog log) : IJobMiddleware
{
    public Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next)
    {
        log.Steps.Enqueue($"short-circuit {PipelineLog.NumberOf(ctx)}");
        return Task.CompletedTask;
    }
}

/// <summary>Throws before the rest of the pipeline.</summary>
public sealed class ThrowingMiddleware : IJobMiddleware
{
    public Task InvokeAsync(JobExecutionContext ctx, JobExecutionDelegate next) =>
        throw new InvalidOperationException("the middleware fails");
}

internal static class PipelineTesting
{
    /// <summary>Registers the pipe jobs, the scoped probe and the node's own log.</summary>
    public static BellhopBuilder AddPipeJobs(this BellhopBuilder bellhop, PipelineLog log)
    {
        bellhop.Services.AddSingleton(log).AddScoped<ExecutionProbe>();
        return bellhop.AddJob<PipeJob, PipeJobHandler>().AddJob<OtherPipeJob, OtherPipeJobHandler>();
    }
}
