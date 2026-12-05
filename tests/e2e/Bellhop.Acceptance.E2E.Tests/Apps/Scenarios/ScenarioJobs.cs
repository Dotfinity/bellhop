using Bellhop;
using Bellhop.Attributes;
using Bellhop.Jobs;

namespace AcceptanceScenarios;

/// <summary>Succeeds at once.</summary>
[JobName("scenario-step")]
public sealed record PlainStep(string Tag) : IJob;

/// <summary>The job of the code-defined recurring job scenario-tick (Program.cs).</summary>
[JobName("scenario-tick")]
public sealed record Tick : IJob;

/// <summary>Returns the square of its value, which is stored as the job's result.</summary>
[JobName("scenario-square")]
public sealed record Square(int Value) : IJob<int>;

/// <summary>Holds its run for <see cref="TenantWorkHandler.Hold"/>, under the concurrency key of its tenant.</summary>
[JobName("scenario-tenant-work")]
[Concurrency("tenant:{TenantId}")]
public sealed record TenantWork(string TenantId, string Tag) : IJob;

/// <summary>Succeeds at once, under the rate-limit key scenario-rate, whose limit the run sets.</summary>
[JobName("scenario-rated")]
[RateLimit("scenario-rate")]
public sealed record Rated(string Tag) : IJob;

/// <summary>Carries the tag scenario from its type, adds handled:yes as it runs, and enqueues a child job.</summary>
[JobName("scenario-tagged")]
[Tag("scenario")]
public sealed record Tagged(string Tag) : IJob;

/// <summary>Writes log lines at several levels and reports its progress twice.</summary>
[JobName("scenario-reporter")]
public sealed record Reporter(string Tag) : IJob;

/// <summary>A payload of the size the run asks for; its handler logs only the tag.</summary>
[JobName("scenario-sized")]
public sealed record Sized(string Tag, string Padding) : IJob;

/// <summary>Runs until the run releases its tag on the node that runs it (<see cref="HoldGate"/>), whatever its token says.</summary>
[JobName("scenario-hold")]
public sealed record Hold(string Tag) : IJob;

/// <summary>A <see cref="Hold"/> under the concurrency key held:&lt;Key&gt;, a mutex while no operator sets its Max.</summary>
[JobName("scenario-keyed-hold")]
[Concurrency("held:{Key}")]
public sealed record KeyedHold(string Key, string Tag) : IJob;

/// <summary>Fails every attempt before its last, retried a second later, and holds its last as a <see cref="Hold"/> does.</summary>
[JobName("scenario-last-attempt-hold")]
[Retry(2, DelaySeconds = [1])]
public sealed record LastAttemptHold(string Tag) : IJob;

/// <summary>Fails at its only attempt, so it is dead-lettered.</summary>
[JobName("scenario-doomed")]
[Retry(1)]
public sealed record Doomed(string Tag) : IJob;

public sealed class PlainStepHandler(ILogger<PlainStepHandler> logger) : IJobHandler<PlainStep>
{
    public Task HandleAsync(PlainStep job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        return Task.CompletedTask;
    }
}

public sealed class TickHandler(ILogger<TickHandler> logger) : IJobHandler<Tick>
{
    public Task HandleAsync(Tick job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, "tick");
        return Task.CompletedTask;
    }
}

public sealed class SquareHandler(ILogger<SquareHandler> logger) : IJobHandler<Square, int>
{
    public Task<int> HandleAsync(Square job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, "square");
        return Task.FromResult(job.Value * job.Value);
    }
}

public sealed class TenantWorkHandler(ILogger<TenantWorkHandler> logger) : IJobHandler<TenantWork>
{
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(1.5);

    public async Task HandleAsync(TenantWork job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        await Task.Delay(Hold, ct);
    }
}

public sealed class RatedHandler(ILogger<RatedHandler> logger) : IJobHandler<Rated>
{
    public Task HandleAsync(Rated job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        return Task.CompletedTask;
    }
}

public sealed class TaggedHandler(IJobClient jobs, ILogger<TaggedHandler> logger) : IJobHandler<Tagged>
{
    public async Task HandleAsync(Tagged job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        await ctx.AddTagAsync("handled:yes", ct);
        var child = await jobs.EnqueueAsync(new PlainStep(job.Tag + "-child"), ct: ct);
        RunLog.ChildEnqueued(logger, child.JobId.Value, ctx.JobId.Value);
    }
}

public sealed class ReporterHandler(ILogger<ReporterHandler> logger) : IJobHandler<Reporter>
{
    public async Task HandleAsync(Reporter job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        RunLog.Reporting(ctx.Logger, job.Tag);
        await ctx.ReportProgressAsync(0.5, "half");
        RunLog.Detail(ctx.Logger, job.Tag);
        RunLog.Halfway(logger, job.Tag);
        await ctx.ReportProgressAsync(1.0, "done");
    }
}

public sealed class SizedHandler(ILogger<SizedHandler> logger) : IJobHandler<Sized>
{
    public Task HandleAsync(Sized job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        return Task.CompletedTask;
    }
}

public sealed class HoldHandler(HoldGate gate, ILogger<HoldHandler> logger) : IJobHandler<Hold>
{
    // The token is ignored, as a handler stuck in a call that takes none would: a shutdown or a lost lease leaves it running.
    public async Task HandleAsync(Hold job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        await gate.WaitAsync(job.Tag);
    }
}

public sealed class KeyedHoldHandler(HoldGate gate, ILogger<KeyedHoldHandler> logger) : IJobHandler<KeyedHold>
{
    public async Task HandleAsync(KeyedHold job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        await gate.WaitAsync(job.Tag);
    }
}

public sealed class LastAttemptHoldHandler(HoldGate gate, ILogger<LastAttemptHoldHandler> logger) : IJobHandler<LastAttemptHold>
{
    public async Task HandleAsync(LastAttemptHold job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        if (ctx.Attempt < ctx.MaxAttempts)
        {
            throw new InvalidOperationException($"Attempt {ctx.Attempt} of {job.Tag} fails, so that its last attempt is the one the run kills.");
        }

        await gate.WaitAsync(job.Tag);
    }
}

public sealed class DoomedHandler(ILogger<DoomedHandler> logger) : IJobHandler<Doomed>
{
    public Task HandleAsync(Doomed job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        throw new InvalidOperationException($"The doomed job {job.Tag} fails, as the run asks.");
    }
}
