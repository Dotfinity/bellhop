using Bellhop.Notifications;

namespace Bellhop.Redis;

// The members this preview does not support yet: each throws NotSupportedException, naming itself, before any I/O.
internal sealed partial class RedisJobStore
{
    /// <inheritdoc/>
    public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
        throw NotRunningJobs();
}
