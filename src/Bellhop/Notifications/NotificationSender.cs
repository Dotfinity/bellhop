using Bellhop.Hosting;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Bellhop.Telemetry;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Notifications;

/// <summary>
/// Sends the due notification deliveries, on the notification lease holder only. <see cref="NotificationDuty"/> starts
/// it with the duty and stops it before the duty releases the lease; it runs apart from the duty's lease loop, so a slow
/// or failing channel never delays a renewal or the node's stop.
/// </summary>
/// <remarks>
/// <para>
/// Every <see cref="PollInterval"/>, while the duty holds the lease, it reads up to <see cref="BatchSize"/> due
/// deliveries and sends them, at most <see cref="MaxConcurrentSends"/> at once and each on its own, so one delivery's
/// failure never affects another. Every write is made under the lease's token, which the store checks in the same step,
/// so a node that lost the lease changes nothing.
/// </para>
/// <para>
/// An attempt is claimed, counted and its backoff set, before anything is sent, so a crash after the send still counts
/// it and the next holder waits the backoff: a delivery gets at most NotificationMaxAttempts sends, across lease
/// handovers and crashes too. A delivery is at least once: when the outcome cannot be recorded (the lease was lost
/// mid-delivery, or the node stopped mid-send), the next holder sends it again after the backoff, so receivers dedupe
/// by the delivery id.
/// </para>
/// </remarks>
internal sealed class NotificationSender(
    NotificationRules rules,
    NotificationChannels channels,
    NotificationTransport transport,
    BellhopMetrics metrics,
    IOptions<BellhopOptions> options,
    TimeProvider time,
    ILogger<NotificationSender> logger) : IDisposable
{
    /// <summary>How often the due deliveries are read while the lease is held.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    /// <summary>The most deliveries one read takes.</summary>
    public const int BatchSize = 20;

    /// <summary>The most deliveries sent at once.</summary>
    public const int MaxConcurrentSends = 4;

    private const string _unknownChannel = "(unknown)";
    private const string _noHost = "(none)";

    private StopSignal? _stopping;
    private Task? _loop;

    /// <summary>Starts sending; <paramref name="heldLease"/> gives the lease the duty holds now, null while it holds none.</summary>
    public void Start(IJobStore store, Func<NotificationLease?> heldLease)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(heldLease);
        if (_loop is not null)
        {
            return;
        }

        var stopping = _stopping = new StopSignal();
        _loop = Task.Run(() => RunAsync(store, heldLease, stopping.Token), CancellationToken.None);
    }

    /// <summary>
    /// Stops sending and waits for the sends in progress to end: a send the stop cancels records no outcome and stays as
    /// claimed; an outcome already known is written, waiting at most <see cref="NotificationDuty.StoreCallLimit"/>.
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _loop) is not { } loop || Volatile.Read(ref _stopping) is not { } stopping)
        {
            return;
        }

        await stopping.SignalAsync().ConfigureAwait(false);
        await loop.WaitAsync(ct).ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref _loop, null, loop) == loop)
        {
            Interlocked.CompareExchange(ref _stopping, null, stopping);
            stopping.Dispose();
        }
    }

    /// <summary>Ends a sender the host disposes without stopping it first.</summary>
    public void Dispose() => Volatile.Read(ref _stopping)?.Dispose();

    private async Task RunAsync(IJobStore store, Func<NotificationLease?> heldLease, CancellationToken stopping)
    {
        var failures = new FailureStreak(time);
        while (!stopping.IsCancellationRequested)
        {
            if (heldLease() is { } lease)
            {
                IReadOnlyList<NotificationDelivery> due;
                try
                {
                    due = await store.GetDueNotificationDeliveriesAsync(BatchSize, stopping).ConfigureAwait(false);
                    if (failures.Succeeded() is > 0 and var failed)
                    {
                        BellhopLog.NotificationSendingRecovered(logger, failed);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    due = [];
                    if (failures.Failed())
                    {
                        BellhopLog.NotificationSendingFailed(logger, failures.Count, PollInterval, exception);
                    }
                    else
                    {
                        BellhopLog.NotificationSendingStillFailing(logger, failures.Count, PollInterval, exception);
                    }
                }

                if (due.Count > 0)
                {
                    try
                    {
                        await SendAllAsync(store, heldLease, lease.Token, due, stopping).ConfigureAwait(false);
                    }
                    catch (Exception) when (stopping.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        // The loop must outlive any failure: while it is down this node keeps the lease and nothing is sent.
                        BellhopLog.NotificationSendingError(logger, "the due notification deliveries", exception);
                    }
                }
            }

            try
            {
                await Task.Delay(PollInterval, time, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private Task SendAllAsync(
        IJobStore store, Func<NotificationLease?> heldLease, string token, IReadOnlyList<NotificationDelivery> due, CancellationToken stopping)
    {
        var byName = rules.Current.ToDictionary(r => r.Rule.Name, r => r.Rule, NotificationRule.NameComparer);
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentSends, CancellationToken = stopping };
        return Parallel.ForEachAsync(due, parallel, async (delivery, ct) =>
        {
            // A lease lost, or taken again under a new token, since the read: the next read finds what is due then.
            if (heldLease()?.Token != token)
            {
                return;
            }

            try
            {
                await DeliverAsync(store, token, delivery, byName.GetValueOrDefault(delivery.Rule), ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                // Thrown out of the loop, it would cancel the other deliveries' sends.
                BellhopLog.NotificationSendingError(logger, $"notification delivery {delivery.Id}", exception);
            }
        });
    }

    private async Task DeliverAsync(IJobStore store, string token, NotificationDelivery delivery, NotificationRule? rule, CancellationToken stopping)
    {
        var maxAttempts = options.Value.NotificationMaxAttempts;
        var channel = rule is null ? null : channels.Find(rule.Channel);
        var target = new Target(
            Name: rule is null ? _unknownChannel : ConfigurationText.Escape(rule.Channel),
            MetricName: rule?.Channel ?? _unknownChannel,
            Type: channel?.Type.ToString() ?? "not defined",
            Host: channel?.Host ?? _noHost);

        if (delivery.Attempts >= maxAttempts)
        {
            // A node stopped, crashed or lost the lease after it claimed the last attempt, before recording its outcome.
            var reason = $"The outcome of attempt {delivery.Attempts} is unknown: the node that made it stopped, crashed, lost the " +
                $"notification lease or could not write to the store before it recorded the outcome, and NotificationMaxAttempts ({maxAttempts}) leaves no further attempt.";
            await WriteAsync(store, token, delivery, NotificationDeliveryState.Failed, delivery.Attempts, reason, target, afterSend: false, stopping)
                .ConfigureAwait(false);
            return;
        }

        var attempt = delivery.Attempts + 1;
        NotificationDelivery? claimed;
        try
        {
            claimed = await store.UpdateNotificationDeliveryAsync(
                token,
                new NotificationDeliveryUpdate
                {
                    Id = delivery.Id,
                    State = NotificationDeliveryState.Pending,
                    Attempts = attempt,
                    RetryAfter = NotificationBackoff.After(attempt),
                },
                stopping).ConfigureAwait(false);
        }
        catch (Exception exception) when (!stopping.IsCancellationRequested)
        {
            BellhopLog.NotificationDeliveryWriteFailed(logger, delivery.Id, $"claim attempt {attempt}", exception);
            return;
        }

        // Null: the lease has gone, or another write ended the delivery; nothing is sent.
        if (claimed is null)
        {
            return;
        }

        var result = rule is null
            ? NotificationAttemptResult.Rejected(
                $"No notification rule named {ConfigurationText.Quote(delivery.Rule)} is defined on this node, which holds the " +
                "notification lease, so the delivery has no channel. Define the rule on every node with the alerts registration.")
            : channel is null
                ? NotificationAttemptResult.Rejected(
                    $"No notification channel named {ConfigurationText.Quote(rule.Channel)} is defined on this node, which holds the " +
                    $"notification lease. Define it with AddChannel, or in configuration section {NotificationChannelsConfiguration.SectionPath}, " +
                    "on every node with the alerts registration.")
                : await transport.SendAsync(channel, rule, claimed, attempt, stopping).ConfigureAwait(false);

        // The outcome is known once the send has ended, so it is written even when the stop has come since.
        var state = result.IsAccepted ? NotificationDeliveryState.Sent
            : !result.IsFinal && attempt < maxAttempts ? NotificationDeliveryState.Pending
            : NotificationDeliveryState.Failed;
        await WriteAsync(store, token, claimed, state, attempt, result.Reason, target, afterSend: true, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task WriteAsync(
        IJobStore store,
        string token,
        NotificationDelivery delivery,
        NotificationDeliveryState state,
        int attempts,
        string? reason,
        Target target,
        bool afterSend,
        CancellationToken ct)
    {
        var error = reason is null ? null : Limit(reason);
        var retryAfter = state is NotificationDeliveryState.Pending ? NotificationBackoff.After(attempts) : TimeSpan.Zero;
        var update = new NotificationDeliveryUpdate
        {
            Id = delivery.Id,
            State = state,
            Attempts = attempts,
            RetryAfter = retryAfter,
            LastError = error,
        };

        // A slow store must not hold up the node's stop for long: the delivery is then sent again, as at least once allows.
        using var limit = new CancellationTokenSource(NotificationDuty.StoreCallLimit, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        NotificationDelivery? written;
        try
        {
            written = await store.UpdateNotificationDeliveryAsync(token, update, bounded.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            BellhopLog.NotificationDeliveryWriteFailed(logger, delivery.Id, $"record it as {Describe(state)} after attempt {attempts}", exception);
            return;
        }

        var rule = ConfigurationText.Escape(delivery.Rule);
        if (written is null)
        {
            if (afterSend)
            {
                BellhopLog.NotificationOutcomeUnrecorded(logger, delivery.Id, Describe(state), attempts);
            }

            return;
        }

        switch (state)
        {
            case NotificationDeliveryState.Sent:
                BellhopLog.NotificationDeliverySent(logger, delivery.Id, rule, target.Name, target.Type, attempts);
                break;
            case NotificationDeliveryState.Pending:
                BellhopLog.NotificationDeliveryRetrying(
                    logger, delivery.Id, rule, target.Name, target.Type, target.Host, attempts, options.Value.NotificationMaxAttempts, error!, retryAfter);
                break;
            default:
                BellhopLog.NotificationDeliveryFailed(logger, delivery.Id, rule, attempts, target.Name, target.Type, target.Host, error!);
                metrics.NotificationFailed(delivery.Rule, target.MetricName);
                break;
        }
    }

    private static string Describe(NotificationDeliveryState state) => state switch
    {
        NotificationDeliveryState.Sent => "sent",
        NotificationDeliveryState.Pending => "not accepted, to be retried",
        _ => "failed",
    };

    // A quoted name can make a reason longer than a store keeps; the cut never splits a surrogate pair.
    private static string Limit(string reason)
    {
        if (reason.Length <= NotificationDeliveryUpdate.MaxErrorLength)
        {
            return reason;
        }

        var cut = NotificationDeliveryUpdate.MaxErrorLength - 1;
        if (char.IsHighSurrogate(reason[cut - 1]))
        {
            cut--;
        }

        return string.Concat(reason.AsSpan(0, cut), "…");
    }

    /// <summary>The channel as logs and the metric name it: its name and type, and its host at most.</summary>
    private sealed record Target(string Name, string MetricName, string Type, string Host);
}
