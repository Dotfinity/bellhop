using System.Collections.Concurrent;
using Bellhop.Attributes;
using Bellhop.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.TestSupport;

/// <summary>A login nested in a payload, whose password is marked through the <c>property:</c> target.</summary>
public sealed record SensitiveLogin(string User, [property: Sensitive] string Password);

/// <summary>
/// A job with [Sensitive] members at the top, one of them a number, and in a nested record; stored under its own name,
/// with an earlier one as alias.
/// </summary>
[JobName(StoredName, Aliases = [Alias])]
public sealed record SensitiveJob(string Label, string Name, [Sensitive] string ApiKey, [Sensitive] long AccountNumber, SensitiveLogin Login) : IJob
{
    public const string StoredName = "billing.sensitive-job";

    public const string Alias = "billing.sensitive-job-v0";
}

/// <summary>The same shape as <see cref="SensitiveJob"/>, with no member marked.</summary>
public sealed record OpenJob(string Label, string Name, string ApiKey) : IJob;

/// <summary>
/// What the sensitive jobs' handlers do: each run records the job it received under its label, then runs the step set
/// for that label, given the job, the context and an <see cref="ILogger{TCategoryName}"/> injected into the handler.
/// </summary>
public sealed class SensitiveScript
{
    private readonly ConcurrentDictionary<string, Func<IJob, JobContext, ILogger, CancellationToken, Task>> _steps = new(StringComparer.Ordinal);

    /// <summary>The job each label's runs received, in the order they ran.</summary>
    public ConcurrentDictionary<string, ConcurrentQueue<IJob>> Received { get; } = new(StringComparer.Ordinal);

    /// <summary>The step of every label that has none of its own.</summary>
    public Func<IJob, JobContext, ILogger, CancellationToken, Task>? Default { get; set; }

    public SensitiveScript On(string label, Func<IJob, JobContext, ILogger, CancellationToken, Task> step)
    {
        _steps[label] = step;
        return this;
    }

    public Task RunAsync(string label, IJob job, JobContext ctx, ILogger injected, CancellationToken ct)
    {
        Received.GetOrAdd(label, _ => new ConcurrentQueue<IJob>()).Enqueue(job);
        return _steps.TryGetValue(label, out var step) ? step(job, ctx, injected, ct)
            : Default is { } any ? any(job, ctx, injected, ct)
            : Task.CompletedTask;
    }
}

public sealed class SensitiveJobHandler(SensitiveScript script, ILogger<SensitiveScript> injected) : IJobHandler<SensitiveJob>
{
    public Task HandleAsync(SensitiveJob job, JobContext ctx, CancellationToken ct) => script.RunAsync(job.Label, job, ctx, injected, ct);
}

public sealed class OpenJobHandler(SensitiveScript script, ILogger<SensitiveScript> injected) : IJobHandler<OpenJob>
{
    public Task HandleAsync(OpenJob job, JobContext ctx, CancellationToken ct) => script.RunAsync(job.Label, job, ctx, injected, ct);
}

/// <summary>The lines the sensitive jobs' handlers write.</summary>
internal static partial class SensitiveLines
{
    [LoggerMessage(EventId = 1, EventName = "SensitivePayload", Level = LogLevel.Information, Message = "running {Payload}")]
    public static partial void Payload(ILogger logger, object payload);

    [LoggerMessage(EventId = 2, EventName = "SensitiveText", Level = LogLevel.Information, Message = "value {Value}")]
    public static partial void Text(ILogger logger, string value);

    [LoggerMessage(EventId = 3, EventName = "SensitiveNumber", Level = LogLevel.Information, Message = "number {Number}")]
    public static partial void Number(ILogger logger, long number);

    [LoggerMessage(EventId = 4, EventName = "SensitiveFailure", Level = LogLevel.Error, Message = "{What} failed")]
    public static partial void Failed(ILogger logger, Exception exception, string what);
}

internal static class SensitiveTesting
{
    /// <summary>Registers the sensitive jobs on a node, with the script their handlers run.</summary>
    public static BellhopBuilder AddSensitiveJobs(this BellhopBuilder bellhop, SensitiveScript script)
    {
        bellhop.Services.AddSingleton(script);
        return bellhop.AddJob<SensitiveJob, SensitiveJobHandler>().AddJob<OpenJob, OpenJobHandler>();
    }
}
