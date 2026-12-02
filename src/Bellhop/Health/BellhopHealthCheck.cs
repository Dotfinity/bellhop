using System.Globalization;
using Bellhop.Hosting;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Health;

/// <summary>
/// The Bellhop health check that AddBellhopHealthCheck registers. Each time the health check service runs it is one
/// run: it checks the node, its store and its worker, and moves the node's health on by <see cref="HealthState.Next"/>.
/// </summary>
/// <remarks>
/// <para>
/// Unhealthy while the node is not running, the store cannot be reached, the stored schema is neither the expected
/// version nor the one before it, or, on a worker node, the worker's loops are not running, a loop has failed
/// <see cref="StallWatch.StalledAfterFailedPasses"/> passes in a row, or fewer than MinNodesAlive worker nodes have
/// sent a heartbeat within NodeLostAfter. Degraded while scheduling lag, this node's dead letters or its failed attempts
/// pass their thresholds, or while a store that checks its server (<see cref="IServerStore"/>) gives a reason, such as a
/// Redis server near its maxmemory; such a store's data about its server is the result's data. A run that reads the
/// store's clock also measures this node's clock skew (<see cref="ClockSkewMonitor"/>), which is logged and does not
/// change the health.
/// </para>
/// <para>
/// One instance holds the node's health, however many registrations or endpoints run it. Passing runs that overlap each
/// count. A run that finishes after a later-started run has counted is overtaken: it still counts if it passed and no
/// failing run started after it, and otherwise changes nothing and reports the latest result, so a slow run cannot
/// overwrite what newer runs saw. The description never holds an exception's message, since it may reach an HTTP
/// response; a counted run's store failure is the result's exception and is logged.
/// </para>
/// </remarks>
internal sealed class BellhopHealthCheck(
    BellhopRegistration registration,
    HealthSignals signals,
    IServiceProvider services,
    IOptions<BellhopOptions> options,
    ClockSkewMonitor skew,
    TimeProvider time,
    ILogger<BellhopHealthCheck> logger) : IHealthCheck
{
    private readonly Lock _gate = new();
    private readonly FailureStreak _storeFailures = new(time);
    private HealthState _state = HealthState.Initial;
    private long _started;
    private long _counted;
    private long _lastFailed;
    private HealthCheckResult _latest;
    private BellhopHostedService? _node;
    private BellhopWorker? _worker;

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        CheckHealthAsync(Timeout.InfiniteTimeSpan, cancellationToken);

    /// <summary>One run, which waits at most <paramref name="timeout"/> for the store.</summary>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="ct"/> was cancelled; the run then does not count, since it learnt nothing about the node.
    /// </exception>
    public async Task<HealthCheckResult> CheckHealthAsync(TimeSpan timeout, CancellationToken ct)
    {
        long run;
        lock (_gate)
        {
            run = ++_started;
        }

        var settings = options.Value;
        var unhealthy = new List<string>();
        var degraded = new List<string>();
        Exception? storeFailure = null;
        IReadOnlyDictionary<string, object>? data = null;
        var storeChecked = false;

        var node = FindNode();
        if (node?.State is not NodeState.Running)
        {
            unhealthy.Add(DescribeNotRunning(node?.State));
        }
        else
        {
            // A running node has connected, so it always has a store.
            var store = node.Store ?? throw new InvalidOperationException("The Bellhop node is running without a store.");
            storeChecked = true;
            using var deadline = timeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(timeout, time);
            using var calls = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            try
            {
                data = await CheckStoreAsync(store, settings, unhealthy, degraded, calls.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Past the deadline the store did not answer in time: reported, not thrown, so the run still counts.
                storeFailure = exception;
                unhealthy.Add(
                    deadline.IsCancellationRequested ? $"the store did not answer within {Text(timeout)}"
                    : exception is StoreServerRefusedException ? "the store refuses its server"
                    : $"the store could not be reached ({exception.GetType().Name})");
            }

            CheckWorker(unhealthy);
            CheckSignals(settings, degraded);
        }

        HealthState previous, next;
        HealthCheckResult result;
        string reasons;
        var failedRuns = 0;
        var warn = false;
        var failed = unhealthy.Count > 0 || degraded.Count > 0;
        lock (_gate)
        {
            if (run < _counted && (failed || run < _lastFailed))
            {
                return _latest;
            }

            _counted = Math.Max(_counted, run);
            if (failed)
            {
                _lastFailed = run;
            }

            previous = _state;
            next = previous.Next(unhealthy.Count > 0, degraded.Count > 0, settings.HealthyAfterPasses);
            _state = next;
            if (storeFailure is not null)
            {
                warn = _storeFailures.Failed();
                failedRuns = _storeFailures.Count;
            }
            else if (storeChecked)
            {
                _storeFailures.Succeeded();
            }

            reasons = Describe(next, unhealthy, degraded, settings.HealthyAfterPasses);
            result = new HealthCheckResult(next.Status, $"Bellhop is {next.Status}: {reasons}.", storeFailure, data);
            _latest = result;
        }

        Log(previous.Status, next.Status, reasons, storeFailure, failedRuns, warn);
        return result;
    }

    private static string DescribeNotRunning(NodeState? state) => state switch
    {
        NodeState.Starting => "the Bellhop node is starting",
        NodeState.StartupFailed => "the Bellhop node failed to start",
        NodeState.Draining => "the Bellhop node is shutting down, finishing the jobs it runs",
        NodeState.Stopped => "the Bellhop node has stopped",
        NodeState.NotStarted => "the Bellhop node has not started",
        _ => "the Bellhop node is not registered",
    };

    private static string Describe(HealthState state, List<string> unhealthy, List<string> degraded, int healthyAfterPasses)
    {
        if (unhealthy.Count > 0)
        {
            return string.Join("; ", unhealthy);
        }

        if (degraded.Count > 0)
        {
            return string.Join("; ", degraded);
        }

        return state.Status == HealthStatus.Healthy
            ? "every check passed"
            : $"every check passed, {state.Passes.ToString(CultureInfo.InvariantCulture)} of the " +
                $"{healthyAfterPasses.ToString(CultureInfo.InvariantCulture)} runs in a row it needs to report Healthy";
    }

    private static string Text(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

    /// <returns>The data the store reports about its server (<see cref="IServerStore"/>); null for a store without one.</returns>
    private async Task<IReadOnlyDictionary<string, object>?> CheckStoreAsync(
        IJobStore store, BellhopOptions settings, List<string> unhealthy, List<string> degraded, CancellationToken ct)
    {
        var before = time.GetUtcNow();
        var now = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
        skew.Record(before, now, time.GetUtcNow());

        var schema = await store.GetSchemaAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
            $"The store {store.GetType().FullName} returned no schema from GetSchemaAsync; it must report its schema versions.");
        if (!BellhopHostedService.IsAccepted(schema))
        {
            unhealthy.Add(
                $"the store's schema is version {schema.StoredVersion}, and this node runs on version {BellhopHostedService.AcceptedVersions(schema)}");
        }

        // A test harness's worker sends no heartbeat.
        if (registration.HasWorker && !registration.IsDrivenByCaller)
        {
            var nodes = await store.GetNodesAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from GetNodesAsync; it must return its node records.");
            var alive = nodes.Count(record => record.BelongsTo(settings.Namespace) && record.IsAliveAt(now, settings.NodeLostAfter));
            if (alive < settings.MinNodesAlive)
            {
                unhealthy.Add(
                    $"{alive} worker nodes have sent a heartbeat within {Text(settings.NodeLostAfter)}, fewer than " +
                    $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.MinNodesAlive)} ({settings.MinNodesAlive})");
            }
        }

        var lag = await store.GetSchedulingLagAsync(ct).ConfigureAwait(false);
        if (lag > settings.SchedulingLagThreshold)
        {
            degraded.Add(
                $"a job has waited {Text(lag)} to be claimed, longer than " +
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.SchedulingLagThreshold)} ({Text(settings.SchedulingLagThreshold)})");
        }

        if (store is not IServerStore server)
        {
            return null;
        }

        var reading = await server.ReadServerAsync(ct).ConfigureAwait(false);
        if (reading.Degraded is { } reason)
        {
            degraded.Add(reason);
        }

        return reading.Data;
    }

    private void CheckWorker(List<string> unhealthy)
    {
        // A test harness's worker runs no loop.
        if (!registration.HasWorker || registration.IsDrivenByCaller)
        {
            return;
        }

        _worker ??= services.GetRequiredService<BellhopWorker>();
        if (!_worker.IsAlive)
        {
            unhealthy.Add("the worker's loops are not running");
        }

        foreach (var loop in signals.StalledLoops())
        {
            unhealthy.Add($"{loop.Activity} failed {loop.FailedPasses.ToString(CultureInfo.InvariantCulture)} times in a row, stalling processing");
        }
    }

    private void CheckSignals(BellhopOptions settings, List<string> degraded)
    {
        if (signals.DeadLettersExceeded())
        {
            degraded.Add(
                $"this node dead-lettered more than {settings.DeadLetterGrowthThreshold.ToString(CultureInfo.InvariantCulture)} jobs " +
                $"within {Text(settings.DeadLetterGrowthWindow)} ({BellhopOptions.SectionName}:{nameof(BellhopOptions.DeadLetterGrowthThreshold)})");
        }

        if (signals.FailuresExceeded())
        {
            degraded.Add(
                $"more than {settings.FailureThreshold.ToString(CultureInfo.InvariantCulture)} attempts failed on this node " +
                $"within {Text(settings.FailureWindow)} ({BellhopOptions.SectionName}:{nameof(BellhopOptions.FailureThreshold)})");
        }
    }

    private BellhopHostedService? FindNode() =>
        _node ??= services.GetServices<IHostedService>().OfType<BellhopHostedService>().FirstOrDefault();

    private void Log(HealthStatus previous, HealthStatus status, string reasons, Exception? storeFailure, int failedRuns, bool warn)
    {
        if (storeFailure is not null)
        {
            if (warn)
            {
                BellhopLog.HealthCheckStoreFailed(logger, failedRuns, storeFailure);
            }
            else
            {
                BellhopLog.HealthCheckStoreStillFailing(logger, failedRuns, storeFailure);
            }
        }

        // HealthStatus orders Unhealthy, Degraded, Healthy from worst to best.
        if (status < previous)
        {
            BellhopLog.NodeHealthWorsened(logger, status, previous, reasons);
        }
        else if (status > previous)
        {
            BellhopLog.NodeHealthImproved(logger, status, previous, reasons);
        }
    }
}
