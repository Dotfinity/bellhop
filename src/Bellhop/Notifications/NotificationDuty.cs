using System.Globalization;
using Bellhop.Hosting;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Notifications;

/// <summary>
/// The alerts registration's background duty: it holds the store's notification lease while this node has notification
/// rules, and evaluates them only while it holds it. Only a node with <c>AddAlerts</c> runs it, from when the node is
/// marked running until it stops, so a node without the registration, or one still starting, evaluates no rule and
/// takes no lease.
/// </summary>
/// <remarks>
/// <para>
/// A pass runs at once and then every LeaseDuration / 3, the heartbeat interval of a job's lease. It applies a reload of
/// the configured rules, then renews the lease it holds, or takes the lease when none is held unexpired; once it holds
/// it, it publishes its rules to the store when they changed or the lease is new, and evaluates them. A pass whose
/// renewal or take did not succeed evaluates nothing. With no rules it releases the lease it holds, after publishing
/// that it has none, and takes none.
/// </para>
/// <para>
/// The store checks the lease in every write made under it, so a pass that runs on after its lease expired, after a long
/// pause, writes nothing. A renewal the store refuses ends this node's hold, which is logged, and the node takes the lease
/// again, with a new token, once it is free. A failed pass is a warning with the failed passes in a row; passes are
/// LeaseDuration / 3 apart, so an outage does not flood the log. Stopping releases the lease, so another alerts node can
/// take it at once instead of after LeaseDuration.
/// </para>
/// <para>
/// An evaluation asks the store to evaluate each rule in turn (<see cref="IJobStore.EvaluateNotificationRuleAsync"/>),
/// which finds what the rule fires for in every namespace, from what the store records, and creates the deliveries under
/// the lease: an event a worker node recorded is alerted once per rule name whichever node holds the lease, and a rule
/// the store has no record of starts at the store's present. A rule with more to fire is evaluated again, up to
/// <see cref="MaxEvaluationsPerRule"/> times a pass; the rest waits for the next pass. A rule whose evaluation fails is
/// logged and the next one is evaluated. No evaluation starts once LeaseDuration / 3 has passed since the pass renewed
/// or took the lease, so a slow store never holds the next renewal back; the next pass starts with the first rule this
/// one did not reach, or with the rule after this one's first when it reached them all, so no rule waits for good
/// behind the others. The evaluation then ends the rule cooldowns that have ended, creating their digests.
/// </para>
/// <para>
/// The duty starts and stops its <see cref="NotificationSender"/>, which sends the due deliveries while the duty holds
/// the lease, on a loop of its own, so a slow channel never delays a renewal. A stop ends the sender before the lease is
/// released.
/// </para>
/// </remarks>
internal sealed class NotificationDuty(
    NotificationRules rules,
    NotificationChannels channels,
    NotificationSender sender,
    IOptions<BellhopOptions> options,
    NodeIdentity node,
    TimeProvider time,
    ILogger<NotificationDuty> logger) : IDisposable
{
    /// <summary>
    /// The longest a release, or the read after a take whose answer was lost, may take: the lease ends by itself, so a
    /// slow store must not hold up the node's stop.
    /// </summary>
    public static readonly TimeSpan StoreCallLimit = TimeSpan.FromSeconds(5);

    /// <summary>The most events, or subjects, one evaluation of a rule fires.</summary>
    public const int MaxFiringsPerEvaluation = 100;

    /// <summary>The most evaluations of one rule in a pass, while the store finds more to fire.</summary>
    public const int MaxEvaluationsPerRule = 10;

    private StopSignal? _stopping;
    private Task? _loop;
    private IJobStore? _store;

    // The lease this node holds, and the rules it published under it. Only the loop writes them while it runs; the
    // sender reads the lease, so it is written and read with Volatile.
    private NotificationLease? _lease;
    private IReadOnlyList<PublishedNotificationRule>? _published;

    // The place, among the rules, of the rule the next pass evaluates first. Only the loop uses it.
    private int _firstRule;

    // The failures in a row of each rule whose evaluation is failing, by its exact name. Only the loop uses it.
    private readonly Dictionary<string, FailureStreak> _ruleFailures = new(StringComparer.Ordinal);

    /// <summary>The rules the node evaluates while it holds the lease.</summary>
    /// <exception cref="InvalidOperationException">A configured rule is not valid.</exception>
    public IReadOnlyList<PublishedNotificationRule> Rules => rules.Current;

    /// <summary>The channels the node sends through while it holds the lease, by name.</summary>
    /// <exception cref="InvalidOperationException">A channel is not valid.</exception>
    public IReadOnlyDictionary<string, NotificationChannel> Channels => channels.Current;

    /// <summary>The lease this node holds now; null while it holds none.</summary>
    public NotificationLease? HeldLease => Volatile.Read(ref _lease);

    /// <summary>How often a pass runs: the heartbeat interval of a job's lease, LeaseDuration / 3.</summary>
    public TimeSpan Interval => options.Value.LeaseDuration / 3;

    public void Start(IJobStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (_loop is not null)
        {
            return;
        }

        _store = store;
        var stopping = _stopping = new StopSignal();
        _loop = Task.Run(() => RunAsync(store, stopping.Token), CancellationToken.None);
        sender.Start(store, () => HeldLease);
    }

    /// <summary>
    /// Stops the duty and its sender, waits for the pass and the sends in progress, if any, to end, and then releases
    /// the lease it holds, waiting at most <see cref="StoreCallLimit"/> for the store. A second stop, made while the first
    /// is still waiting, waits for the same pass.
    /// </summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _loop) is not { } loop || Volatile.Read(ref _stopping) is not { } stopping)
        {
            return;
        }

        await stopping.SignalAsync().ConfigureAwait(false);
        await Task.WhenAll(loop.WaitAsync(ct), sender.StopAsync(ct)).ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref _loop, null, loop) == loop)
        {
            Interlocked.CompareExchange(ref _stopping, null, stopping);
            stopping.Dispose();
            await ReleaseAsync("because it is stopping", ct).ConfigureAwait(false);
        }
    }

    /// <summary>Ends a duty the host disposes without stopping it first, or while a stop is still running.</summary>
    public void Dispose() => Volatile.Read(ref _stopping)?.Dispose();

    private async Task RunAsync(IJobStore store, CancellationToken stopping)
    {
        var failures = new FailureStreak(time);
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await PassAsync(store, stopping).ConfigureAwait(false);
                if (failures.Succeeded() is > 0 and var failed)
                {
                    BellhopLog.NotificationCheckRecovered(logger, failed);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (failures.Failed())
                {
                    BellhopLog.NotificationCheckFailed(logger, failures.Count, Interval, exception);
                }
                else
                {
                    BellhopLog.NotificationCheckStillFailing(logger, failures.Count, Interval, exception);
                }
            }

            try
            {
                await Task.Delay(Interval, time, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task PassAsync(IJobStore store, CancellationToken stopping)
    {
        rules.Refresh();
        var current = rules.Current;
        var leaseDuration = options.Value.LeaseDuration;
        if (current.Count == 0)
        {
            // Only a node with rules holds the lease: one without lets it go, after publishing that it has none. A refused
            // publication means the lease has already gone, which the release then finds too.
            if (_lease is { } held)
            {
                await store.PublishNotificationRulesAsync(held.Token, [], stopping).ConfigureAwait(false);
                await ReleaseAsync("because it has no notification rules", stopping).ConfigureAwait(false);
            }

            return;
        }

        if (_lease is { } lease)
        {
            if (await store.RenewNotificationLeaseAsync(lease.Token, leaseDuration, stopping).ConfigureAwait(false) is { } expiresAt)
            {
                Volatile.Write(ref _lease, lease with { ExpiresAt = expiresAt });
            }
            else
            {
                Lost();
            }
        }

        if (_lease is null)
        {
            NotificationLease? taken;
            try
            {
                taken = await store.TakeNotificationLeaseAsync(node.Id, leaseDuration, stopping).ConfigureAwait(false);
            }
            catch (Exception)
            {
                await FindLostTakeAsync(store, leaseDuration, current.Count).ConfigureAwait(false);
                throw;
            }

            if (taken is null)
            {
                return;
            }

            Took(taken, leaseDuration, current.Count);
        }

        if (_lease is not { } holding)
        {
            return;
        }

        var heldSince = time.GetTimestamp();

        if (!ReferenceEquals(_published, current))
        {
            if (!await store.PublishNotificationRulesAsync(holding.Token, current, stopping).ConfigureAwait(false))
            {
                Lost();
                return;
            }

            _published = current;
        }

        await EvaluateAsync(store, holding.Token, current, heldSince, stopping).ConfigureAwait(false);
    }

    /// <summary>
    /// Evaluates the rules, on the lease holder only, in the store, each until the store has nothing more to fire or
    /// <see cref="MaxEvaluationsPerRule"/> evaluations were made, starting with the rule the last pass left first and
    /// starting none once <see cref="Interval"/> has passed since <paramref name="heldSince"/>; then creates the digests
    /// of the rule cooldowns that ended. Every call gives the lease's token, so one the lease no longer covers changes
    /// nothing and ends the evaluation; the next pass's renewal finds the lease lost.
    /// </summary>
    private async Task EvaluateAsync(
        IJobStore store, string token, IReadOnlyList<PublishedNotificationRule> current, long heldSince, CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        var settings = options.Value;
        var cap = settings.NotificationMaxDeliveriesPerCooldown;
        var first = _firstRule % current.Count;
        foreach (var gone in _ruleFailures.Keys.Where(name => !current.Any(r => string.Equals(r.Rule.Name, name, StringComparison.Ordinal))).ToList())
        {
            _ruleFailures.Remove(gone);
        }
        var reached = 0;
        while (reached < current.Count && !OverBudget(heldSince))
        {
            var evaluation = new NotificationEvaluation
            {
                Rule = current[(first + reached) % current.Count].Rule,
                MaxDeliveriesPerCooldown = cap,
                NodeLostAfter = settings.NodeLostAfter,
                MaxFirings = MaxFiringsPerEvaluation,
            };
            if (!await EvaluateRuleAsync(store, token, evaluation, heldSince, stopping).ConfigureAwait(false))
            {
                return;
            }

            reached++;
        }

        _firstRule = (reached < current.Count ? first + reached : first + 1) % current.Count;

        if (await store.CreateNotificationDigestsAsync(token, stopping).ConfigureAwait(false) is not { } digests)
        {
            return;
        }

        foreach (var digest in digests)
        {
            var rule = ConfigurationText.Escape(digest.Rule);
            var (deliveries, subjects) = digest.Digest is { } said ? (said.SuppressedDeliveries, said.SuppressedSubjects) : (0, 0);
            BellhopLog.NotificationDigestCreated(logger, rule, digest.Id, deliveries, subjects);
        }

        BellhopLog.NotificationRulesEvaluated(logger, reached);
    }

    /// <summary>Whether a pass whose lease was renewed or taken at <paramref name="heldSince"/> starts no more evaluations.</summary>
    private bool OverBudget(long heldSince) => time.GetElapsedTime(heldSince) >= Interval;

    /// <summary>
    /// Evaluates one rule while the store finds more to fire, at most <see cref="MaxEvaluationsPerRule"/> times, and starts
    /// no evaluation after the first once the pass is over its budget. A failed evaluation is logged and ends this rule's
    /// turn: the store alerts what it has not alerted at the next pass.
    /// </summary>
    /// <returns>False when the store refused an evaluation because the lease is no longer held under the token.</returns>
    private async Task<bool> EvaluateRuleAsync(
        IJobStore store, string token, NotificationEvaluation evaluation, long heldSince, CancellationToken stopping)
    {
        var rule = ConfigurationText.Escape(evaluation.Rule.Name);
        try
        {
            for (var evaluated = 0; evaluated < MaxEvaluationsPerRule && (evaluated == 0 || !OverBudget(heldSince)); evaluated++)
            {
                if (await store.EvaluateNotificationRuleAsync(token, evaluation, stopping).ConfigureAwait(false) is not { } result)
                {
                    return false;
                }

                if (result.Started)
                {
                    BellhopLog.NotificationRuleStarted(logger, rule, evaluation.Rule.Trigger);
                }

                foreach (var created in result.Deliveries)
                {
                    Created(created, evaluation.MaxDeliveriesPerCooldown);
                }

                if (!result.More)
                {
                    break;
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stopping.IsCancellationRequested)
        {
            if (!_ruleFailures.TryGetValue(evaluation.Rule.Name, out var streak))
            {
                _ruleFailures.Add(evaluation.Rule.Name, streak = new FailureStreak(time));
            }

            if (streak.Failed())
            {
                BellhopLog.NotificationRuleEvaluationFailed(logger, rule, streak.Count, exception);
            }
            else
            {
                BellhopLog.NotificationRuleEvaluationStillFailing(logger, rule, streak.Count, exception);
            }

            return true;
        }

        if (_ruleFailures.Remove(evaluation.Rule.Name, out var ended) && ended.Succeeded() is > 0 and var failed)
        {
            BellhopLog.NotificationRuleEvaluationRecovered(logger, rule, failed);
        }

        return true;
    }

    private void Created(NotificationDelivery created, int cap)
    {
        if (!logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        var outcome = created switch
        {
            { State: NotificationDeliveryState.Pending } => "pending, to be sent through the rule's channel",
            { IsCapped: true } => string.Create(
                CultureInfo.InvariantCulture,
                $"suppressed by the rule's cap of {cap} deliveries per cooldown, to be listed in the digest when the rule's cooldown ends"),
            _ => "suppressed as a duplicate within its subject's cooldown",
        };
        var rule = ConfigurationText.Escape(created.Rule);
        var subject = ConfigurationText.Escape(created.Subject);
        BellhopLog.NotificationDeliveryCreated(logger, rule, subject, created.Id, outcome);
    }

    private void Took(NotificationLease lease, TimeSpan leaseDuration, int ruleCount)
    {
        Volatile.Write(ref _lease, lease);
        _published = null;
        BellhopLog.NotificationLeaseTaken(logger, leaseDuration, Interval, ruleCount);
    }

    /// <summary>
    /// After a take that failed or was cancelled, which the store may still have made, finds whether this node holds the
    /// lease after all, so it renews it, or releases it when it stops, rather than leave it unused until it expires. Node
    /// ids are unique to each instance, so a lease under this node's id is this node's.
    /// </summary>
    private async Task FindLostTakeAsync(IJobStore store, TimeSpan leaseDuration, int ruleCount)
    {
        using var limit = new CancellationTokenSource(StoreCallLimit, time);
        try
        {
            if (await store.GetNotificationLeaseAsync(limit.Token).ConfigureAwait(false) is { } found && found.Node == node.Id)
            {
                Took(found, leaseDuration, ruleCount);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The take's own failure is what the pass reports; a lease this read could not find ends by itself.
        }
    }

    private void Lost()
    {
        Volatile.Write(ref _lease, null);
        _published = null;
        BellhopLog.NotificationLeaseLost(logger);
    }

    private async Task ReleaseAsync(string reason, CancellationToken ct)
    {
        if (_lease is not { } lease || _store is not { } store)
        {
            return;
        }

        Volatile.Write(ref _lease, null);
        _published = null;
        using var limit = new CancellationTokenSource(StoreCallLimit, time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            if (await store.ReleaseNotificationLeaseAsync(lease.Token, bounded.Token).ConfigureAwait(false))
            {
                BellhopLog.NotificationLeaseReleased(logger, reason);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The lease ends by itself; only the handover waits for it.
            BellhopLog.NotificationLeaseReleaseFailed(logger, lease.ExpiresAt, exception);
        }
    }
}
