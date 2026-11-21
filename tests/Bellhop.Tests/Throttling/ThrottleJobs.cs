using System.Text.Json.Serialization;
using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Tests.Throttling;

/// <summary>A job whose handler reports to a <see cref="WaitGate"/> by number and waits there until the test releases it.</summary>
public interface IGateJob
{
    int Number { get; }

    bool Fails { get; }
}

/// <summary>A wait job whose rate-limit key is "api".</summary>
[RateLimit(Key)]
public sealed record RatedJob(int Number, bool Fails = false) : IJob, IGateJob
{
    public const string Key = "api";
}

/// <summary>A wait job that is LongRunning.</summary>
[LongRunning]
public sealed record LongJob(int Number, bool Fails = false) : IJob, IGateJob;

/// <summary>A wait job whose concurrency key is filled from its tenant.</summary>
[Concurrency("tenant:{TenantId}")]
public sealed record TenantJob(int Number, int TenantId, bool Fails = false) : IJob, IGateJob;

public sealed class GateJobHandler<TJob>(WaitGate gate) : IJobHandler<TJob>
    where TJob : IJob, IGateJob
{
    public async Task HandleAsync(TJob job, JobContext ctx, CancellationToken ct)
    {
        gate.Enter(job.Number, ctx);
        try
        {
            await gate.WaitAsync(job.Number);
            if (job.Fails)
            {
                throw new InvalidOperationException($"wait job {job.Number} fails");
            }
        }
        finally
        {
            gate.Exit(job.Number);
        }
    }
}

[Concurrency("tenant:{TenantId}")]
public sealed record TenantTemplateJob(int TenantId) : IJob;

[Concurrency("user:{Name}:{Admin}")]
public sealed record NamedTemplateJob(string? Name, bool Admin) : IJob;

[Concurrency("tenant:{Missing}")]
public sealed record MissingPropertyTemplateJob(int TenantId) : IJob;

[Concurrency("owner:{Owner}")]
public sealed record ObjectPropertyTemplateJob(Animal Owner) : IJob;

[Concurrency("tags:{Tags}")]
public sealed record ArrayPropertyTemplateJob(string[] Tags) : IJob;

[Concurrency("tenant:{TenantId}")]
public sealed record AmbiguousTemplateJob([property: JsonPropertyName("tenantid")] int Lower, [property: JsonPropertyName("TENANTID")] int Upper) : IJob;

[Concurrency("tenant:{TenantId}")]
public sealed record ExactTemplateJob([property: JsonPropertyName("tenantid")] int Lower, int TenantId) : IJob;

[Concurrency("tenant:{TenantId")]
public sealed record UnclosedTemplateJob(int TenantId) : IJob;

[Concurrency("tenant:}")]
public sealed record StrayBraceTemplateJob : IJob;

[Concurrency("tenant:{}")]
public sealed record EmptyPlaceholderTemplateJob : IJob;

[RateLimit("api:{TenantId}")]
public sealed record BracedRateLimitJob(int TenantId) : IJob;

[RateLimit(" api")]
public sealed record PaddedRateLimitJob : IJob;

[Concurrency("smtp")]
[RateLimit("mail")]
[LongRunning]
public sealed record ThrottledJob : IJob;

internal static class ThrottleJobs
{
    /// <summary>Registers the gate jobs on a node whose <see cref="WaitGate"/> AddWaitJobs already registered.</summary>
    public static BellhopBuilder AddGateJobs(this BellhopBuilder bellhop) =>
        bellhop
            .AddJob<RatedJob, GateJobHandler<RatedJob>>()
            .AddJob<LongJob, GateJobHandler<LongJob>>()
            .AddJob<TenantJob, GateJobHandler<TenantJob>>();

    /// <summary>Registers the template jobs, which no worker runs.</summary>
    public static BellhopBuilder AddTemplateJobs(this BellhopBuilder bellhop) =>
        bellhop
            .AddJob<TenantTemplateJob, NoopHandler<TenantTemplateJob>>()
            .AddJob<NamedTemplateJob, NoopHandler<NamedTemplateJob>>()
            .AddJob<MissingPropertyTemplateJob, NoopHandler<MissingPropertyTemplateJob>>()
            .AddJob<ObjectPropertyTemplateJob, NoopHandler<ObjectPropertyTemplateJob>>()
            .AddJob<ArrayPropertyTemplateJob, NoopHandler<ArrayPropertyTemplateJob>>()
            .AddJob<AmbiguousTemplateJob, NoopHandler<AmbiguousTemplateJob>>()
            .AddJob<ExactTemplateJob, NoopHandler<ExactTemplateJob>>()
            .AddJob<ThrottledJob, NoopHandler<ThrottledJob>>();
}
