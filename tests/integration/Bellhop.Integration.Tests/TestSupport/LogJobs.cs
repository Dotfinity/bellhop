using System.Collections.Concurrent;
using Bellhop.Attributes;
using Bellhop.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.TestSupport;

/// <summary>A job whose handler runs the step its <see cref="LogScript"/> holds for its label.</summary>
public sealed record LogJob(string Label) : IJob;

/// <summary>A <see cref="LogJob"/> whose type turns the capture of its lines off with the attribute.</summary>
[CaptureLogs(false)]
public sealed record UncapturedLogJob(string Label) : IJob;

/// <summary>A <see cref="LogJob"/> stored under a name of its own.</summary>
[JobName("billing.export-log")]
public sealed record NamedLogJob(string Label) : IJob;

/// <summary>
/// What the log jobs' handlers do: each run records its context under the job's label, then runs the step set for that
/// label, given the context and an <see cref="ILogger{TCategoryName}"/> injected into the handler, whose category is
/// this type's.
/// </summary>
public sealed class LogScript
{
    private readonly ConcurrentDictionary<string, Func<JobContext, ILogger, CancellationToken, Task>> _steps = new(StringComparer.Ordinal);

    /// <summary>The context of each label's last run.</summary>
    public ConcurrentDictionary<string, JobContext> Contexts { get; } = new(StringComparer.Ordinal);

    public LogScript On(string label, Func<JobContext, ILogger, CancellationToken, Task> step)
    {
        _steps[label] = step;
        return this;
    }

    public Task RunAsync(string label, JobContext ctx, ILogger injected, CancellationToken ct)
    {
        Contexts[label] = ctx;
        return _steps.TryGetValue(label, out var step) ? step(ctx, injected, ct) : Task.CompletedTask;
    }
}

public sealed class LogJobHandler(LogScript script, ILogger<LogScript> injected) : IJobHandler<LogJob>
{
    public Task HandleAsync(LogJob job, JobContext ctx, CancellationToken ct) => script.RunAsync(job.Label, ctx, injected, ct);
}

public sealed class UncapturedLogJobHandler(LogScript script, ILogger<LogScript> injected) : IJobHandler<UncapturedLogJob>
{
    public Task HandleAsync(UncapturedLogJob job, JobContext ctx, CancellationToken ct) => script.RunAsync(job.Label, ctx, injected, ct);
}

public sealed class NamedLogJobHandler(LogScript script, ILogger<LogScript> injected) : IJobHandler<NamedLogJob>
{
    public Task HandleAsync(NamedLogJob job, JobContext ctx, CancellationToken ct) => script.RunAsync(job.Label, ctx, injected, ct);
}

/// <summary>The lines the log jobs' handlers write.</summary>
internal static partial class LogLines
{
    [LoggerMessage(EventId = 1, EventName = "TestLine", Message = "{Label} line {Number} via {Via}")]
    public static partial void Line(ILogger logger, LogLevel level, string label, int number, string via);

    [LoggerMessage(EventId = 2, EventName = "TestText", Level = LogLevel.Information, Message = "{Text}")]
    public static partial void Text(ILogger logger, string text);

    [LoggerMessage(EventId = 3, EventName = "TestFailure", Level = LogLevel.Error, Message = "{What} failed")]
    public static partial void Failed(ILogger logger, Exception exception, string what);

    [LoggerMessage(EventId = 4, EventName = "TestItems", Level = LogLevel.Information, Message = "items {Items}")]
    public static partial void Items(ILogger logger, IEnumerable<int?> items);
}

internal static class LogTesting
{
    /// <summary>Registers the log jobs on a node, with the script their handlers run.</summary>
    public static BellhopBuilder AddLogJobs(this BellhopBuilder bellhop, LogScript script)
    {
        bellhop.Services.AddSingleton(script);
        return bellhop
            .AddJob<LogJob, LogJobHandler>()
            .AddJob<UncapturedLogJob, UncapturedLogJobHandler>()
            .AddJob<NamedLogJob, NamedLogJobHandler>();
    }
}
