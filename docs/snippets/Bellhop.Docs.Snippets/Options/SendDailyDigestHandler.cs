using Bellhop.Jobs;

namespace Bellhop.Docs.Snippets.Options;

/// <summary>Sends the daily digest; the snippet's application would email it here.</summary>
public sealed class SendDailyDigestHandler : IJobHandler<SendDailyDigest>
{
    /// <inheritdoc />
    public Task HandleAsync(SendDailyDigest job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
