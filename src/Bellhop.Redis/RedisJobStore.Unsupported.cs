using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Redis;

// The members this preview does not support yet: each throws NotSupportedException, naming itself, before any I/O.
internal sealed partial class RedisJobStore
{
    /// <inheritdoc/>
    public Task<NotificationLease?> TakeNotificationLeaseAsync(string node, TimeSpan leaseDuration, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<DateTimeOffset?> RenewNotificationLeaseAsync(string leaseToken, TimeSpan leaseDuration, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> ReleaseNotificationLeaseAsync(string leaseToken, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationLease?> GetNotificationLeaseAsync(CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<bool> PublishNotificationRulesAsync(string leaseToken, IReadOnlyList<PublishedNotificationRule> rules, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationRuleSet?> GetNotificationRulesAsync(CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateNotificationDeliveryAsync(string leaseToken, NewNotificationDelivery delivery, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationDelivery?> UpdateNotificationDeliveryAsync(string leaseToken, NotificationDeliveryUpdate update, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetNotificationDeliveriesAsync(long after, int maxCount, CancellationToken ct) =>
        throw NotRunningJobs();






    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetDueNotificationDeliveriesAsync(int maxCount, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationDelivery?> RequestNotificationTestAsync(string rule, string node, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>> GetLatestNotificationDeliveriesAsync(NotificationDeliveryState? state, int maxCount, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationDelivery?> CreateRuleNotificationDeliveryAsync(string leaseToken, NotificationFiring firing, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<IReadOnlyList<NotificationDelivery>?> CreateNotificationDigestsAsync(string leaseToken, CancellationToken ct) =>
        throw NotRunningJobs();

    /// <inheritdoc/>
    public Task<NotificationEvaluationResult?> EvaluateNotificationRuleAsync(string leaseToken, NotificationEvaluation evaluation, CancellationToken ct) =>
        throw NotRunningJobs();
}
