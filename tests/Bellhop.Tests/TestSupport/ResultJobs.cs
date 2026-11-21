using Bellhop.Jobs;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A job whose result is <paramref name="Count"/> copies of <paramref name="Unit"/> followed by <paramref name="Tail"/>,
/// so a test asks for a result of a size its small payload does not have; a negative count returns null.
/// </summary>
public sealed record TextResultJob(int Count, string Unit = "x", string Tail = "") : IJob<string?>;

/// <summary>A job whose result is a point.</summary>
public sealed record PointResultJob(int X, int Y) : IJob<ResultPoint>;

public sealed record ResultPoint(int X, int Y);

/// <summary>A job whose result no serializer can write.</summary>
public sealed record UnwritableResultJob : IJob<UnwritableResult>;

/// <summary>A result whose serialization fails with its own content in the exception's message and its inner one's.</summary>
public sealed class UnwritableResult
{
    /// <summary>Application data the result carries, which no log may show.</summary>
    public const string Content = "iban DE89370400440532013000";

    private readonly string _content = Content;

    public int Value => throw new InvalidOperationException(
        $"cannot write {_content}", new FormatException($"bad value {_content}"));
}

/// <summary>A job that fails its first <paramref name="FailingAttempts"/> attempts, then returns its text and attempt.</summary>
public sealed record FlakyResultJob(int FailingAttempts, string Text) : IJob<string>;

public sealed class TextResultJobHandler : IJobHandler<TextResultJob, string?>
{
    public Task<string?> HandleAsync(TextResultJob job, JobContext ctx, CancellationToken ct) =>
        Task.FromResult(job.Count < 0 ? null : string.Concat(Enumerable.Repeat(job.Unit, job.Count)) + job.Tail);
}

public sealed class PointResultJobHandler : IJobHandler<PointResultJob, ResultPoint>
{
    public Task<ResultPoint> HandleAsync(PointResultJob job, JobContext ctx, CancellationToken ct) => Task.FromResult(new ResultPoint(job.X, job.Y));
}

public sealed class UnwritableResultJobHandler : IJobHandler<UnwritableResultJob, UnwritableResult>
{
    public Task<UnwritableResult> HandleAsync(UnwritableResultJob job, JobContext ctx, CancellationToken ct) => Task.FromResult(new UnwritableResult());
}

public sealed class FlakyResultJobHandler : IJobHandler<FlakyResultJob, string>
{
    public async Task<string> HandleAsync(FlakyResultJob job, JobContext ctx, CancellationToken ct)
    {
        await Task.Yield();
        return ctx.Attempt <= job.FailingAttempts
            ? throw new InvalidOperationException($"attempt {ctx.Attempt} fails")
            : $"{job.Text} at attempt {ctx.Attempt}";
    }
}

public static class ResultJobs
{
    /// <summary>Registers the result jobs on a node.</summary>
    public static BellhopBuilder AddResultJobs(this BellhopBuilder bellhop) => bellhop
        .AddJob<TextResultJob, TextResultJobHandler>()
        .AddJob<PointResultJob, PointResultJobHandler>()
        .AddJob<UnwritableResultJob, UnwritableResultJobHandler>()
        .AddJob<FlakyResultJob, FlakyResultJobHandler>();
}
