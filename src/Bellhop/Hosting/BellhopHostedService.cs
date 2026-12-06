using System.Globalization;
using Bellhop.Logging;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Hosting;

/// <summary>
/// The Bellhop node, as the one hosted service AddBellhop registers. Nothing touches the store before the host starts
/// it: the store is created here, not when services are registered or the host is built.
/// </summary>
/// <remarks>
/// <para>
/// The start runs in a fixed order, so a node that will fail a check never writes to the shared store first: the
/// checks that need no store, the mapped dashboards' among them (the host has already validated the options), the
/// store connection, the schema check, the store's support of the node's namespace, the checks that read stored data,
/// the migration, the check for live nodes that record no namespace, the reconciliation on a worker node, and only then
/// running and the worker. The two namespace checks apply only to a namespace other than the default. The host's start
/// waits for all of it, so any failure fails the host's start.
/// </para>
/// <para>
/// Except when the store cannot be reached: then the host's start completes, so a store outage does not keep the
/// application down, and the node keeps trying in the background, with waits that double up to
/// <see cref="LongestRetryDelay"/>. It stays Starting meanwhile, so it claims no job and its health check reports
/// Unhealthy. The store counts as unreachable when it does not answer the schema read, or when a later step fails and
/// the store then does not answer it; each attempt runs every step from the schema read on again. A store that reaches
/// its server and refuses it (<see cref="StoreServerRefusedException"/>) has no outage: that fails the start. Once the
/// store answers, the rest of the start runs in the same order, and a failure then stops the application with exit code
/// 1, as the failed start of its host would have.
/// </para>
/// <para>
/// A host stop while the node is starting, in the host's start or in the background, ends the start: the node is
/// Stopped and never starts its worker. A running node drains when the host stops: it stops claiming, becomes Draining,
/// and stops once its jobs have finished, or once ShutdownTimeout has passed and those still running were handed back.
/// </para>
/// </remarks>
internal sealed class BellhopHostedService(
    BellhopRegistration registration,
    BuildTooling buildTooling,
    NodeStore nodeStore,
    IServiceProvider services,
    IOptions<BellhopOptions> options,
    TimeProvider time,
    ILogger<BellhopHostedService> logger,
    IHostEnvironment? environment = null,
    IHostApplicationLifetime? lifetime = null) : IHostedService, IDisposable
{
    /// <summary>The wait after the first failed attempt to reach the store at startup; each further failure doubles it.</summary>
    public static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest wait between attempts to reach the store at startup, which bounds how long a node stays Starting
    /// after the store is back.
    /// </summary>
    public static readonly TimeSpan LongestRetryDelay = TimeSpan.FromSeconds(30);

    private const int _maxListed = 10;

    private readonly StopSignal _stopping = new();
    private int _state;
    private Task? _stop;
    private BellhopWorker? _worker;
    private NotificationDuty? _alerts;
    private NodeSampler? _sampler;
    private Task? _background;

    /// <summary>The store the node works against, once it has connected.</summary>
    public IJobStore? Store { get; private set; }

    public NodeState State => (NodeState)Volatile.Read(ref _state);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (buildTooling.Tool is { } tool)
        {
            BellhopLog.BuildToolingDetected(logger, tool);
            return;
        }

        if (Interlocked.CompareExchange(ref _state, (int)NodeState.Starting, (int)NodeState.NotStarted) != (int)NodeState.NotStarted)
        {
            throw new InvalidOperationException("The Bellhop node has already been started; a host starts it once.");
        }

        BellhopLog.NodeStarting(logger);
        Startup startup;
        try
        {
            startup = await PrepareAsync(cancellationToken).ConfigureAwait(false);
            if (await TryUseStoreAsync(startup, cancellationToken).ConfigureAwait(false) is { } schema)
            {
                await RunAsync(startup, schema, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception exception)
        {
            Fail(exception, cancellationToken);
            throw;
        }

        var stopping = _stopping.Token;
        _background = Task.Run(() => KeepStartingAsync(startup, stopping), CancellationToken.None);
    }

    /// <summary>
    /// Stops the node. One still starting gives up and stops without starting its worker. A running one stops claiming,
    /// becomes Draining, gives the jobs it runs ShutdownTimeout to finish, hands back those still running, and stops.
    /// A stop made while another is under way waits for that one to end.
    /// </summary>
    /// <param name="cancellationToken">
    /// The host's shutdown limit. When it runs out before ShutdownTimeout has passed, the jobs still running are handed
    /// back at once. A second stop's limit only ends its own wait.
    /// </param>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _stop, stop.Task, null) is { } underWay)
        {
            // Returning early would let this stop's host dispose the node while the first stop still drains it.
            await underWay.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await StopNodeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // A stop that found the node not yet running stopped nothing, so a later stop still has its work to do.
            if (State is NodeState.NotStarted or NodeState.Starting)
            {
                _ = Interlocked.CompareExchange(ref _stop, null, stop.Task);
            }

            // The first stop reports its own failure; a second one only waits for it to end.
            stop.SetResult();
        }
    }

    /// <summary>Ends a background start the host disposes without stopping it first.</summary>
    public void Dispose() => _stopping.Dispose();

    private async Task StopNodeAsync(CancellationToken cancellationToken)
    {
        // A node still trying to reach the store gives up first, so it never starts a worker after the host has stopped.
        if (_background is { } background)
        {
            await _stopping.SignalAsync().ConfigureAwait(false);
            await background.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (State != NodeState.Running)
        {
            // Also after a start that failed once the worker or the alerts had started; stopping a stopped one does nothing.
            try
            {
                await StopSamplingAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (_alerts is not null)
                    {
                        await _alerts.StopAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (_worker is not null)
                    {
                        await _worker.StopAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            return;
        }

        BellhopLog.NodeStopping(logger);

        // A node that is no longer running samples nothing, so sampling is told to stop first; the stop is waited for at
        // the end, so a slow one cannot hold up the drain.
        var sampling = StopSamplingAsync(cancellationToken);
        try
        {
            // Claiming stops before the node is Draining, so a draining node never claims, not even with a claim already sent.
            if (_worker is not null)
            {
                await _worker.StopClaimingAsync(cancellationToken).ConfigureAwait(false);
            }

            // Notification checks run only on a running node, so they stop, and the lease is let go, before it drains. A
            // stop of the alerts that fails, or runs out of time, still lets the worker drain.
            try
            {
                if (_alerts is not null)
                {
                    await _alerts.StopAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                Volatile.Write(ref _state, (int)NodeState.Draining);
                BellhopLog.NodeDraining(logger, options.Value.ShutdownTimeout);
                if (_worker is not null)
                {
                    await _worker.StopAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                await sampling.ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _state, (int)NodeState.Stopped);
                BellhopLog.NodeStopped(logger);
            }
        }
    }

    /// <summary>
    /// The wait before the next attempt to reach the store at startup: <see cref="FirstRetryDelay"/> after the first
    /// failure, doubling with each further one up to <see cref="LongestRetryDelay"/>.
    /// </summary>
    internal static TimeSpan RetryDelay(int failedAttempts)
    {
        var delay = FirstRetryDelay * (1 << Math.Clamp(failedAttempts - 1, 0, 5));
        return delay < LongestRetryDelay ? delay : LongestRetryDelay;
    }

    /// <summary>
    /// Decides whether the node can run on the stored schema: true when a migration is due first, false when it runs
    /// on the schema as it is. A node accepts the expected version, or with AutoMigrate off any from the store's minimum
    /// version; a store with no Bellhop schema is never accepted, so a first release never runs on an empty database.
    /// </summary>
    /// <exception cref="InvalidOperationException">The schema is newer, or too old with AutoMigrate off.</exception>
    internal static bool IsMigrationDue(StoreSchema schema, bool autoMigrate)
    {
        ThrowIfNewer(schema);
        var (stored, expected) = (schema.StoredVersion, schema.ExpectedVersion);
        if (stored == expected)
        {
            return false;
        }

        if (autoMigrate)
        {
            return true;
        }

        if (IsAccepted(schema))
        {
            return false;
        }

        var found = stored == 0 ? "The store has no Bellhop schema" : $"The store's schema is version {stored}";
        var script = schema.MigrationScript is { } path ? $"the migration script from {path}" : "the store's migration script";
        throw new InvalidOperationException(
            $"{found}, but this version of Bellhop needs version {AcceptedVersions(schema)}" +
            $", and {BellhopOptions.SectionName}:{nameof(BellhopOptions.AutoMigrate)} is false. Apply {script}, then " +
            $"restart; or set {BellhopOptions.SectionName}:{nameof(BellhopOptions.AutoMigrate)} to true to migrate at startup.");
    }

    /// <summary>
    /// Whether a node runs on the stored schema as it is: the expected version, or one from the store's minimum version,
    /// by default the one before, during a rolling deploy. A store with no Bellhop schema (version 0) is never accepted.
    /// </summary>
    internal static bool IsAccepted(StoreSchema schema) =>
        schema.StoredVersion > 0 && schema.StoredVersion >= schema.MinimumVersion && schema.StoredVersion <= schema.ExpectedVersion;

    /// <summary>The stored versions a node accepts, as messages name them: "11", "11 or 10", or "9 to 11".</summary>
    internal static string AcceptedVersions(StoreSchema schema)
    {
        var (minimum, expected) = (schema.MinimumVersion, schema.ExpectedVersion);
        return minimum == expected ? expected.ToString(CultureInfo.InvariantCulture)
            : minimum == expected - 1 ? $"{expected} or {minimum}"
            : $"{minimum} to {expected}";
    }

    private static void ThrowIfNewer(StoreSchema schema)
    {
        if (schema.StoredVersion > schema.ExpectedVersion)
        {
            throw new InvalidOperationException(
                $"The store's schema is version {schema.StoredVersion}, newer than version {schema.ExpectedVersion}, " +
                "which this version of Bellhop expects: the library is older than the schema. A newer node has migrated " +
                "the store; run this application with that node's Bellhop version or later.");
        }
    }

    private void Fail(Exception exception, CancellationToken ct)
    {
        // The host's start is cancelled when the application stops: that is a stop of a starting node, not a failed start.
        if (IsCancelledBy(exception, ct) && lifetime?.ApplicationStopping.IsCancellationRequested == true)
        {
            StoppedWhileStarting();
            return;
        }

        Volatile.Write(ref _state, (int)NodeState.StartupFailed);
        nodeStore.StartFailed();

        if (!IsCancelledBy(exception, ct))
        {
            BellhopLog.NodeStartFailed(logger, exception);
        }
    }

    /// <summary>
    /// Marks a node the host stopped before it was running as stopped. Its worker was never started: a start checks the
    /// stop before it marks the node running, and a migration has released its lock by the time the start returns.
    /// </summary>
    private void StoppedWhileStarting()
    {
        Volatile.Write(ref _state, (int)NodeState.Stopped);
        nodeStore.StartFailed();
        BellhopLog.NodeStoppedWhileStarting(logger);
    }

    /// <summary>Everything before the store connection: the checks that need no store, then the store's creation.</summary>
    private async Task<Startup> PrepareAsync(CancellationToken ct)
    {
        var steps = services.GetServices<INodeStartupStep>().ToList();
        var dashboards = registration.TakeDashboards();

        var problems = registration.Jobs.FindConfigurationProblems();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Bellhop's jobs are not registered correctly: {string.Join(" ", problems)}");
        }

        if (registration.RunsJobsInline && registration.HasWorker && !registration.IsDrivenByCaller)
        {
            throw new InvalidOperationException(
                "Bellhop is configured with both Inline execution and the worker. Inline execution runs a job in the call " +
                "that enqueues it, and the worker's claim loop could claim the job first and run it in the background " +
                "instead. Remove AddWorker from this node, or test with BellhopTestHarness, which runs the worker's work in " +
                "its own calls.");
        }

        // Described before the store is touched: describing can fail (a custom schedule's ToString), and a node that
        // fails must not have migrated or reconciled first.
        var worker = registration.HasWorker ? services.GetRequiredService<BellhopWorker>() : null;

        // Describing reads the rules, which checks them, so a configured rule that is not valid fails the start here; the
        // channels are read and checked here too, once.
        var alerts = registration.HasAlerts ? services.GetRequiredService<NotificationDuty>() : null;
        _ = alerts?.Channels;
        var summary = Describe(worker, alerts, dashboards.Count > 0);

        await RunStepsAsync(steps, NodeStartupStage.NeedsNoStore, null, ct).ConfigureAwait(false);
        var dashboardText = await CheckDashboardsAsync(dashboards, ct).ConfigureAwait(false);

        var store = services.GetRequiredService<IJobStore>();
        registration.RequireDecorated(store);
        Store = store;
        return new Startup(steps, dashboards, worker, alerts, summary, dashboardText, store, new FailureStreak(time));
    }

    /// <summary>
    /// One attempt at every step that uses the store: the schema read and check, the checks that read stored data, the
    /// migration and, on a worker node, the reconciliation.
    /// </summary>
    /// <returns>The schema the node runs on, or null when the store could not be reached, which is logged.</returns>
    private async Task<StoreSchema?> TryUseStoreAsync(Startup startup, CancellationToken ct)
    {
        var (steps, _, _, _, _, _, store, failures) = startup;
        StoreSchema? read;
        try
        {
            read = await store.GetSchemaAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCancelledBy(exception, ct) && exception is not StoreServerRefusedException)
        {
            LogUnreachable(failures, exception);
            return null;
        }

        if (failures.Count > 0)
        {
            BellhopLog.StoreReachedAtStartup(logger, failures.Count);
        }

        var schema = RequireSchema(store, read);
        var migrationDue = IsMigrationDue(schema, options.Value.AutoMigrate);
        try
        {
            await RequireNamespacesAsync(store, ct).ConfigureAwait(false);
            await RunStepsAsync(steps, NodeStartupStage.ReadsStoredData, store, ct).ConfigureAwait(false);
            if (migrationDue)
            {
                schema = await MigrateAsync(store, schema, ct).ConfigureAwait(false);
            }

            // After the migration, which gives the node records their namespace, and before the reconciliation, the
            // first write a node of this namespace makes to the shared store.
            await RefuseBesideNodesWithoutNamespaceAsync(store, ct).ConfigureAwait(false);
            if (registration.HasWorker)
            {
                await RunStepsAsync(steps, NodeStartupStage.Reconcile, store, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (!IsCancelledBy(exception, ct) && exception is not StoreServerRefusedException)
        {
            // The exception cannot tell a dropped connection from a failed check, so the store is asked once more: one
            // that no longer answers had an outage, retried like the first read; the steps are safe to run again.
            if (await AnswersAsync(store, ct).ConfigureAwait(false))
            {
                throw;
            }

            LogUnreachable(failures, exception);
            return null;
        }

        failures.Succeeded();
        return schema;
    }

    /// <summary>
    /// Fails the start of a node with another namespace than the default on a store that keeps one namespace only, as
    /// it would see and claim every application's jobs there.
    /// </summary>
    private async Task RequireNamespacesAsync(IJobStore store, CancellationToken ct)
    {
        var name = options.Value.Namespace;
        if (IsDefaultNamespace(name) ||
            (await store.GetCapabilitiesAsync(ct).ConfigureAwait(false)).HasFlag(StoreCapabilities.Namespaces))
        {
            return;
        }

        throw new InvalidOperationException(
            $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.Namespace)} is \"{name}\", but the store " +
            $"{store.GetType().FullName} does not keep namespaces ({nameof(StoreCapabilities)}." +
            $"{nameof(StoreCapabilities.Namespaces)}), so this node would see and claim the jobs of every application " +
            $"sharing it. Use a store that keeps namespaces, or remove {BellhopOptions.SectionName}:" +
            $"{nameof(BellhopOptions.Namespace)} to work in the \"{StoreNamespace.Default}\" namespace.");
    }

    /// <summary>
    /// Fails the start of a node with another namespace than the default while a node that records no namespace, of a
    /// release before namespaces, is alive on the store: such a node sees and claims every namespace's jobs.
    /// </summary>
    private async Task RefuseBesideNodesWithoutNamespaceAsync(IJobStore store, CancellationToken ct)
    {
        var settings = options.Value;
        if (IsDefaultNamespace(settings.Namespace))
        {
            return;
        }

        var nodes = await store.GetNodesAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
            $"The store {store.GetType().FullName} returned no list from GetNodesAsync; it must return its node records.");
        var now = await store.GetUtcNowAsync(ct).ConfigureAwait(false);
        var unaware = nodes
            .Where(record => record.Namespace is null && record.IsAliveAt(now, settings.NodeLostAfter))
            .Select(record => record.Node)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (unaware.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.Namespace)} is \"{settings.Namespace}\", but " +
            $"{Count(unaware.Count, "node")} of an earlier Bellhop release, which records no namespace and claims the jobs " +
            $"of every namespace, {(unaware.Count == 1 ? "is" : "are")} alive on the store: {Bounded(unaware, unaware.Count)}. " +
            $"Set {BellhopOptions.SectionName}:{nameof(BellhopOptions.Namespace)} only once every node of every application " +
            "sharing the store runs this release: upgrade or stop those nodes, then start this one again.");
    }

    private static bool IsDefaultNamespace(string name) => string.Equals(name, StoreNamespace.Default, StringComparison.Ordinal);

    private void LogUnreachable(FailureStreak failures, Exception exception)
    {
        var warn = failures.Failed();
        var retryIn = RetryDelay(failures.Count);
        if (warn)
        {
            BellhopLog.StoreUnreachableAtStartup(logger, failures.Count, retryIn, LongestRetryDelay, exception);
        }
        else
        {
            BellhopLog.StoreStillUnreachableAtStartup(logger, failures.Count, retryIn, exception);
        }
    }

    private static async Task<bool> AnswersAsync(IJobStore store, CancellationToken ct)
    {
        try
        {
            await store.GetSchemaAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (StoreServerRefusedException)
        {
            // A store that refuses its server has reached it.
            return true;
        }
        catch (Exception exception) when (!IsCancelledBy(exception, ct))
        {
            return false;
        }
    }

    // Only a cancellation the host asked for is not a failure; a client's own timeout also surfaces as one.
    private static bool IsCancelledBy(Exception exception, CancellationToken ct) =>
        exception is OperationCanceledException && ct.IsCancellationRequested;

    /// <summary>Keeps trying the store after the host's start has completed, then finishes the start.</summary>
    private async Task KeepStartingAsync(Startup startup, CancellationToken stopping)
    {
        try
        {
            StoreSchema? schema = null;
            while (schema is null)
            {
                await Task.Delay(RetryDelay(startup.Failures.Count), time, stopping).ConfigureAwait(false);
                schema = await TryUseStoreAsync(startup, stopping).ConfigureAwait(false);
            }

            await RunAsync(startup, schema, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            StoppedWhileStarting();
        }
        catch (Exception exception)
        {
            Fail(exception, stopping);
            BellhopLog.StoppingApplication(logger);

            // A graceful stop exits 0, which a supervisor reads as success; a code the application set is its own.
            if (Environment.ExitCode == 0)
            {
                Environment.ExitCode = 1;
            }

            lifetime?.StopApplication();
        }
    }

    private Task StopSamplingAsync(CancellationToken ct) => _sampler?.StopAsync(ct) ?? Task.CompletedTask;

    /// <summary>Marks the node running and starts the worker, once every step that uses the store has passed.</summary>
    private async Task RunAsync(Startup startup, StoreSchema schema, CancellationToken ct)
    {
        var (_, dashboards, worker, alerts, summary, dashboardText, store, _) = startup;

        // A start cancelled meanwhile, such as one that waited for the migration lock, never becomes running.
        ct.ThrowIfCancellationRequested();
        LogConfigurationWarnings(store, dashboards.Count > 0);
        foreach (var dashboard in dashboards)
        {
            dashboard.Open();
        }

        var server = store as IServerStore;
        server?.NodeRunning();
        Volatile.Write(ref _state, (int)NodeState.Running);
        nodeStore.Running(store);
        if (worker is not null && !registration.IsDrivenByCaller)
        {
            // A caller-driven worker sends no heartbeat, so it could never re-seed what a reset lost: it stays a client.
            (store as IReseedingStore)?.WorkerStarting();
            _worker = worker;
            await worker.StartAsync(store, ct).ConfigureAwait(false);
        }

        if (alerts is not null)
        {
            _alerts = alerts;
            alerts.Start(store);
        }

        var sampler = services.GetRequiredService<NodeSampler>();
        _sampler = sampler;
        sampler.Start(store, _worker);

        var storeText = server?.DescribeServer() is { } described ? $"{store.GetType().Name} on {described}" : store.GetType().Name;
        BellhopLog.NodeRunning(
            logger,
            storeText,
            options.Value.Namespace,
            schema.StoredVersion,
            schema.ExpectedVersion,
            summary.Registered,
            summary.Worker,
            summary.JobCount,
            summary.Recurring,
            dashboardText);
    }

    private static async Task RunStepsAsync(List<INodeStartupStep> steps, NodeStartupStage stage, IJobStore? store, CancellationToken ct)
    {
        foreach (var step in steps.Where(s => s.Stage == stage))
        {
            await step.RunAsync(store, ct).ConfigureAwait(false);
        }
    }

    private static async Task<string> CheckDashboardsAsync(IReadOnlyList<IMappedDashboard> dashboards, CancellationToken ct)
    {
        var described = new List<string>(dashboards.Count);
        foreach (var dashboard in dashboards)
        {
            described.Add(await dashboard.CheckAsync(ct).ConfigureAwait(false));
        }

        return described.Count == 0 ? "not mapped" : string.Join("; ", described);
    }

    private static async Task<StoreSchema> ReadSchemaAsync(IJobStore store, CancellationToken ct) =>
        RequireSchema(store, await store.GetSchemaAsync(ct).ConfigureAwait(false));

    private static StoreSchema RequireSchema(IJobStore store, StoreSchema? schema) =>
        schema ?? throw new InvalidOperationException(
            $"The store {store.GetType().FullName} returned no schema from GetSchemaAsync; it must report its schema versions.");

    private async Task<StoreSchema> MigrateAsync(IJobStore store, StoreSchema before, CancellationToken ct)
    {
        IReadOnlyList<SchemaMigration>? applied;
        try
        {
            applied = await store.MigrateAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCancelledBy(exception, ct) && exception is not StoreServerRefusedException)
        {
            throw new InvalidOperationException(
                $"Bellhop could not migrate the store's schema from version {before.StoredVersion} to version " +
                $"{before.ExpectedVersion}. Migrations applied before the failure stay applied, and the next start applies " +
                "the rest. Fix the cause given by the inner exception, such as missing permissions, and restart.",
                exception);
        }

        if (applied is null)
        {
            throw new InvalidOperationException(
                $"The store {store.GetType().FullName} returned no list from MigrateAsync; it must return the migrations it applied.");
        }

        // Logged before the schema is read again, so a migration is recorded even when that read fails. The version
        // reached is what this node applied, not the store's, which another node may have moved on meanwhile.
        if (applied.Count > 0)
        {
            var reached = applied.Max(m => m.Version);
            var migrations = DescribeMigrations(applied);
            BellhopLog.SchemaMigrated(logger, before.StoredVersion, reached, migrations);
        }

        // A newer node may have migrated past this node's version meanwhile: a newer schema, not a short migration.
        var after = await ReadSchemaAsync(store, ct).ConfigureAwait(false);
        ThrowIfNewer(after);
        if (after.StoredVersion < after.ExpectedVersion)
        {
            var migrated = applied.Count > 0 ? "Bellhop migrated the store's schema" : "Bellhop's migration applied nothing";
            throw new InvalidOperationException(
                $"{migrated}, but the store reports version {after.StoredVersion} afterwards, " +
                $"not the expected version {after.ExpectedVersion}. The node does not run on a schema it did not finish migrating.");
        }

        // Applying nothing is not a migration: operators find the node that migrated by SchemaMigrated alone, so a node
        // that another node or a script beat to it, typically while it waited for the migration lock, says what it found.
        if (applied.Count == 0)
        {
            BellhopLog.SchemaFoundMigrated(logger, after.StoredVersion, before.StoredVersion);
        }

        return after;
    }

    private static string DescribeMigrations(IReadOnlyList<SchemaMigration> applied) =>
        "applied " + string.Join(", ", applied.Select(m => $"{m.Version.ToString(CultureInfo.InvariantCulture)} ({m.Description})"));

    private void LogConfigurationWarnings(IJobStore store, bool hasDashboard)
    {
        if (!registration.HasConfiguredStore && (store is InMemoryJobStore || registration.WrapsInMemoryStore(store))
            && environment?.IsDevelopment() != true)
        {
            BellhopLog.InMemoryStoreInUse(logger, environment?.EnvironmentName ?? "unknown");
        }

        var recurring = DeclaredRecurringJobs();
        if (recurring.Count > 0 && !registration.HasWorker)
        {
            BellhopLog.RecurringJobsWithoutWorker(logger, recurring.Count, ListRecurringNames(recurring));
        }

        if (!registration.HasClient && !registration.HasWorker && !registration.HasAlerts && !hasDashboard)
        {
            BellhopLog.NothingRegistered(logger);
        }
    }

    /// <summary>
    /// The parts of the startup summary that need no store, except the dashboards, which their checks describe. The
    /// store is added by its type name when the summary is logged, with the server it describes when it is an
    /// <see cref="IServerStore"/>: its ToString or connection details may hold a secret.
    /// </summary>
    private NodeSummary Describe(BellhopWorker? worker, NotificationDuty? alerts, bool hasDashboard)
    {
        var alertsText = alerts is null ? "no" : $"yes ({Count(alerts.Rules.Count, "notification rule")})";
        var registered =
            $"client {YesNo(registration.HasClient)}, worker {YesNo(registration.HasWorker)}, alerts {alertsText}, dashboard {YesNo(hasDashboard)}";

        var workerText = "not registered";
        if (worker is not null)
        {
            workerText = registration.IsDrivenByCaller
                ? "driven by a test harness, which runs every job in its own calls; no loop runs"
                : $"queues {worker.DescribeQueues()}; concurrency {worker.DescribeConcurrency()}";
        }

        var recurring = DeclaredRecurringJobs();
        var recurringText = recurring.Count == 0
            ? "none declared"
            : $"{recurring.Count} declared: {ListRecurring(recurring)}" + (registration.HasWorker ? string.Empty : "; not kept by this node, which has no worker");

        return new NodeSummary(
            registered,
            workerText,
            registration.Jobs.Registrations.Count,
            recurringText);
    }

    private List<(string Name, ISchedule Schedule)> DeclaredRecurringJobs() =>
        registration.Jobs.Registrations
            .SelectMany(r => registration.Jobs.GetMetadata(r).Recurring.Select(d => (d.Key, d.Value.Schedule)))
            .OrderBy(d => d.Key, StringComparer.Ordinal)
            .ToList();

    private static string ListRecurring(List<(string Name, ISchedule Schedule)> recurring) =>
        Bounded(recurring.Select(r => $"{r.Name} ({r.Schedule})"), recurring.Count);

    private static string ListRecurringNames(List<(string Name, ISchedule Schedule)> recurring) =>
        Bounded(recurring.Select(r => r.Name), recurring.Count);

    // Keeps a summary or a message to one screen however many recurring jobs or nodes it lists.
    private static string Bounded(IEnumerable<string> items, int count) =>
        string.Join(", ", items.Take(_maxListed)) +
        (count > _maxListed ? $", and {count - _maxListed} more" : string.Empty);

    private static string YesNo(bool value) => value ? "yes" : "no";

    private static string Count(int count, string what) =>
        $"{count.ToString(CultureInfo.InvariantCulture)} {what}{(count == 1 ? string.Empty : "s")}";

    private sealed record NodeSummary(
        string Registered,
        string Worker,
        int JobCount,
        string Recurring);

    /// <summary>What the start has gathered before it connects, kept for the attempts that follow.</summary>
    private sealed record Startup(
        List<INodeStartupStep> Steps,
        IReadOnlyList<IMappedDashboard> Dashboards,
        BellhopWorker? Worker,
        NotificationDuty? Alerts,
        NodeSummary Summary,
        string DashboardText,
        IJobStore Store,
        FailureStreak Failures);
}
