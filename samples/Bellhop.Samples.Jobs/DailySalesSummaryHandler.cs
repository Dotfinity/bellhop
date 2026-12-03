using Bellhop.Jobs;

namespace Bellhop.Samples.Jobs;

/// <summary>Runs <see cref="DailySalesSummary"/> through the application's notifier.</summary>
public sealed class DailySalesSummaryHandler(IOrderNotifier notifier) : IJobHandler<DailySalesSummary>
{
    /// <inheritdoc />
    public Task HandleAsync(DailySalesSummary job, JobContext ctx, CancellationToken ct)
    {
        // The day before the occurrence was created, not before now, so a retry tomorrow still reports the same day.
        var day = DateOnly.FromDateTime(ctx.EnqueuedAt.UtcDateTime).AddDays(-1);
        return notifier.SendDailySalesSummaryAsync(day, ct);
    }
}
