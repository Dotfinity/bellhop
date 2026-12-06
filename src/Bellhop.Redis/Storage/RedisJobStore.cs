using System.Data.Common;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Redis.Keys;
using Bellhop.Redis.Notifications;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Scripts;
using Bellhop.Redis.Server;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Bellhop.Redis.Storage;

/// <summary>
/// The job store on Redis and Redis-compatible servers, through StackExchange.Redis: sorted sets, lists, hashes and Lua
/// scripts, in the key layout docs/redis-key-layout.md documents and versions.
/// </summary>
/// <remarks>
/// <para>
/// The store keeps its key layout, which <see cref="MigrateAsync"/> records and upgrades, and runs jobs through their
/// lifecycle: every change of a job's state, and every write of the shared processing controls, throttles and node
/// registry, is one Lua script call, and resolves the continuations and batches of the jobs it finishes in that call; so
/// is every write of a recurring job, with the occurrences it decides, and every write under the notification lease,
/// which checks the lease in the same script; the transitions alert rules watch log their events in the same script.
/// </para>
/// <para>
/// Every decision about time uses the server's clock, read with TIME once per store call and passed to the call's
/// scripts, so nodes whose clocks drift still agree. Times are kept in whole microseconds since the Unix epoch.
/// </para>
/// <para>
/// The layout version is the store's schema version, in the <c>layout</c> field of the store hash. Migrations hold a
/// lock key set with NX and a 30-second expiry, so a node that dies while migrating frees it, and each migration
/// checks that its node still holds the lock before it records its version.
/// </para>
/// <para>
/// Every command the store sends goes through <see cref="RedisReadiness"/>, which checks the server on each connection
/// before the first command on it: HELLO and INFO identify it, and a trivial script probes scripting. The one exception
/// is the wake-up subscriptions (<see cref="RedisWakeups"/>), on the subscription connection, which the client restores
/// by itself. A starting node refuses a server without scripting or with an evicting maxmemory-policy; what else the
/// check finds is logged.
/// </para>
/// </remarks>
internal sealed partial class RedisJobStore : IJobStore, IServerStore, IReseedingStore, IResetRecordingStore, IAsyncDisposable, IDisposable
{
    /// <summary>
    /// The store's default <see cref="BellhopOptions.PayloadHardLimit"/>, 256 KB: Redis keeps every payload in memory.
    /// </summary>
    public const long DefaultPayloadHardLimit = 256 * 1024;

    /// <summary>Where an operator finds the command that records each layout version by hand.</summary>
    public const string MigrationScript = "docs/redis-key-layout.md, under \"Migrating by hand\"";

    /// <summary>
    /// How much longer than its state's retention a finished job's keys live before the server expires them.
    /// </summary>
    /// <remarks>
    /// A running janitor removes the job at its retention, logged, counted and with its continuations cancelled on time;
    /// the expiry is only the safety net for a store no worker cleans.
    /// </remarks>
    internal static readonly TimeSpan ExpiryGrace = TimeSpan.FromHours(1);

    private const string _layoutField = "layout";

    // What a script answers when what the store read to name its keys changed before it ran; the store reads again.
    private const string _staleReply = "STALE";

    // How many times one call reads again before it gives up: only many other nodes changing the same keys at once,
    // call after call, get there.
    private const int _maxReads = 50;

    // Long enough for any migration's few round trips; short enough that a node that died holding it delays a start little.
    private const int _migrationLockExpiryMilliseconds = 30_000;

    private static readonly TimeSpan _migrationLockPoll = TimeSpan.FromMilliseconds(200);

    private readonly RedisConnection _connection;
    private readonly RedisReadiness _readiness;
    private readonly RedisKeys _keys;
    private readonly RedisJobIds _ids;
    private readonly string _namespace;
    private readonly string _keyPrefix;
    private readonly TimeProvider _timeProvider;
    private readonly RedisTimeOffset _timeOffset;
    private readonly Retention _retention;

    // How long, in microseconds, a node may go without a heartbeat before its registration is removed.
    private readonly long _staleNodeAge;
    private readonly ILogger _logger;
    private readonly RedisWakeups _wakeups;
    private readonly double _memoryDegradedShare;
    private readonly RedisGeneration _generation;
    private readonly RedisRuns _runs = new();
    private int _disposed;

    /// <summary>Creates the store for a namespace. Does no I/O: the first call connects.</summary>
    /// <param name="connection">The connection, which the store disposes with itself.</param>
    /// <param name="options">The store's options.</param>
    /// <param name="timeProvider">Paces the wait for the migration lock.</param>
    /// <param name="loggerFactory">Creates the store's logger.</param>
    /// <param name="namespaceName">The namespace the store works in.</param>
    /// <param name="bellhop">The node's options, for the retention of finished jobs; the defaults when null.</param>
    /// <param name="timeOffset">What the store adds to the server's clock: none when null, as in production.</param>
    /// <exception cref="ArgumentException"><paramref name="namespaceName"/> is not a valid namespace.</exception>
    /// <exception cref="OptionsValidationException">An option is not valid.</exception>
    public RedisJobStore(
        RedisConnection connection,
        RedisStoreOptions options,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        string namespaceName = StoreNamespace.Default,
        BellhopOptions? bellhop = null,
        RedisTimeOffset? timeOffset = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(loggerFactory);
        StoreNamespace.Validate(namespaceName, nameof(namespaceName));
        if (!RedisKeyPrefix.IsValid(options.KeyPrefix))
        {
            var value = options.KeyPrefix is null ? "null" : $"\"{options.KeyPrefix}\"";
            throw new OptionsValidationException(
                nameof(RedisStoreOptions),
                typeof(RedisStoreOptions),
                [
                    $"{nameof(RedisStoreOptions)}.{nameof(RedisStoreOptions.KeyPrefix)} is {value}; {RedisKeyPrefix.Rule}. " +
                    $"Set it in UseRedis to a prefix such as \"{RedisKeyPrefix.Default}\", or leave it unset for the default.",
                ]);
        }

        if (options.StaleNodeAge is { } staleNodeAge && staleNodeAge <= TimeSpan.Zero)
        {
            throw new OptionsValidationException(
                nameof(RedisStoreOptions),
                typeof(RedisStoreOptions),
                [
                    $"{nameof(RedisStoreOptions)}.{nameof(RedisStoreOptions.StaleNodeAge)} is {staleNodeAge.ToString("c", CultureInfo.InvariantCulture)}; " +
                    "it must be positive. Set it in UseRedis to how long a node may go without a heartbeat before its " +
                    "registration is removed, or leave it unset for three heartbeat intervals.",
                ]);
        }

        if (options.RecurringReconcileInterval <= TimeSpan.Zero)
        {
            throw new OptionsValidationException(
                nameof(RedisStoreOptions),
                typeof(RedisStoreOptions),
                [
                    $"{nameof(RedisStoreOptions)}.{nameof(RedisStoreOptions.RecurringReconcileInterval)} is " +
                    $"{options.RecurringReconcileInterval.ToString("c", CultureInfo.InvariantCulture)}; it must be positive. Set it in " +
                    "UseRedis to how long the generation marker goes unchanged before a worker node advances it, or leave it " +
                    "unset for 5 minutes.",
                ]);
        }

        // Not above 0 and at most 1, NaN included.
        if (!(options.MemoryDegradedShare > 0 && options.MemoryDegradedShare <= 1))
        {
            throw new OptionsValidationException(
                nameof(RedisStoreOptions),
                typeof(RedisStoreOptions),
                [
                    $"{nameof(RedisStoreOptions)}.{nameof(RedisStoreOptions.MemoryDegradedShare)} is " +
                    $"{options.MemoryDegradedShare.ToString(CultureInfo.InvariantCulture)}; it must be above 0 and at most 1. " +
                    "Set it in UseRedis to the share of the server's maxmemory above which the health check reports " +
                    $"Degraded, such as 0.9 for 90%, or leave it unset for {RedisStoreOptions.DefaultMemoryDegradedShare.ToString(CultureInfo.InvariantCulture)}.",
                ]);
        }

        _connection = connection;
        _memoryDegradedShare = options.MemoryDegradedShare;
        _keyPrefix = options.KeyPrefix;
        _keys = new RedisKeys(options.KeyPrefix, namespaceName);
        _ids = new RedisJobIds(namespaceName);
        _namespace = namespaceName;
        _timeProvider = timeProvider;
        _timeOffset = timeOffset ?? new RedisTimeOffset();
        bellhop ??= new BellhopOptions();
        _retention = new Retention(bellhop.RetentionSucceeded, bellhop.RetentionCancelled, bellhop.RetentionDeadLettered);

        // Three heartbeat intervals: a node sends one every LeaseDuration / 3.
        _staleNodeAge = RedisText.Microseconds(options.StaleNodeAge ?? bellhop.LeaseDuration);
        _logger = loggerFactory.CreateLogger<RedisJobStore>();
        _readiness = new RedisReadiness(connection, _keys.StoreRoute, _logger);
        _wakeups = new RedisWakeups(connection, _keys, _logger);
        _generation = new RedisGeneration(_logger, namespaceName, bellhop.LeaseDuration, options.RecurringReconcileInterval, _readiness);
    }

    /// <summary>The store's key names.</summary>
    internal RedisKeys Keys => _keys;

    /// <summary>The connection, for the checks of which multiplexer the store uses.</summary>
    internal RedisConnection Connection => _connection;

    /// <summary>The gate every command but the wake-up subscriptions passes, which checks the server on each connection.</summary>
    internal RedisReadiness Readiness => _readiness;

    /// <summary>What this node knows of the generation marker, and the reconciliation it runs after a reset.</summary>
    internal RedisGeneration Generation => _generation;

    /// <summary>The runs this store claimed and has not seen end, which a reset may have erased the records of.</summary>
    internal RedisRuns Runs => _runs;

    /// <inheritdoc/>
    /// <remarks>Read with TIME from the server the store checked, which runs its scripts; microsecond precision.</remarks>
    public async Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
        return DateTimeOffset.UnixEpoch.AddTicks(now * TimeSpan.TicksPerMicrosecond);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The stored version is the layout version in the store hash, 0 when the server holds no Bellhop keys under the
    /// prefix. <see cref="StoreSchema.MigrationScript"/> points to the layout document's commands for migrating by hand.
    /// </remarks>
    public async Task<StoreSchema> GetSchemaAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var stored = await ReadStoredVersionAsync(database).ConfigureAwait(false);
        return new StoreSchema(stored, LayoutMigrations.ExpectedVersion, MigrationScript);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The lock is the key <c>{_shared}:migration-lock</c> under the prefix, set to a token of this call with NX and a
    /// 30-second expiry; while another node holds it, the call tries again every 200 ms. Each migration runs the
    /// migrate-layout script, which records its version only while the call's token still holds the lock; the lock is
    /// released by a script that deletes it only then.
    /// </remarks>
    public async Task<IReadOnlyList<SchemaMigration>> MigrateAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var database = await _readiness.GetDatabaseAsync(ct).ConfigureAwait(false);
        var token = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        long? now = null;
        try
        {
            // Inside the try: a SET whose reply was lost may still have taken the lock, and releasing a lock this call
            // never took deletes nothing, as the release compares the token.
            await TakeMigrationLockAsync(database, token, ct).ConfigureAwait(false);
            now = await ReadServerTimeAsync(ct).ConfigureAwait(false);
            var stored = await ReadStoredVersionAsync(database).ConfigureAwait(false);
            var applied = new List<SchemaMigration>();
            foreach (var migration in LayoutMigrations.After(stored))
            {
                ct.ThrowIfCancellationRequested();
                var recorded = await RecordLayoutVersionAsync(database, token, now.Value, migration).ConfigureAwait(false);
                if (recorded != migration.Version)
                {
                    // Only a change made by hand while the lock was held gets here: the next call starts from what it left.
                    break;
                }

                applied.Add(new SchemaMigration(migration.Version, migration.Description));
            }

            return applied;
        }
        finally
        {
            await ReleaseMigrationLockAsync(database, token, now).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Push notifications, through pub/sub; results, kept in the job's hash; and namespaces, each in braces of its own in its keys.
    /// No Redis server can join the application's database transaction, so there is no transactional enqueue. No option
    /// changes these.
    /// </remarks>
    public Task<StoreCapabilities> GetCapabilitiesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(StoreCapabilities.PushNotifications | StoreCapabilities.ResultStorage | StoreCapabilities.Namespaces);
    }

    /// <inheritdoc/>
    /// <remarks>Always throws: Redis cannot take part in the application's database transaction. Nothing is sent to the server.</remarks>
    public Task<JobCreation> CreateJobInTransactionAsync(NewJob job, DbTransaction transaction, string node, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(transaction);
        JobTransition.RequireNode(node, nameof(node));
        ct.ThrowIfCancellationRequested();
        throw new NotSupportedException(
            $"The store {GetType().FullName} does not support transactional enqueue " +
            $"({nameof(StoreCapabilities)}.{nameof(StoreCapabilities.TransactionalEnqueue)}): Redis cannot take part in the " +
            "application's database transaction, so a job cannot be created inside one on it, and nothing was stored.");
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The first call subscribes, with SUBSCRIBE, to the controls channel and to the wake channels of the queues this
    /// store has claimed from, or to its namespace's wake channel until its first claim; every script that makes a job
    /// Enqueued publishes on its queue's channel and its namespace's, and every change that may admit claims on the
    /// controls channel. The first subscription completes a wait, as work may have arrived before it. A lost subscription
    /// keeps the call waiting, is logged (4302) and returns by itself; its return completes a wait too.
    /// </remarks>
    public Task WaitForWorkAsync(CancellationToken ct) => _wakeups.WaitAsync(ct);

    /// <summary>
    /// Disposes the connection, and with it the multiplexer the store opened; one the application gave is left open.
    /// Every call after the first does nothing.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _wakeups.DisposeAsync().ConfigureAwait(false);
            _readiness.Dispose();
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>As <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _wakeups.Dispose();
            _readiness.Dispose();
            _connection.Dispose();
        }
    }

    /// <summary>
    /// The store's time in microseconds since the Unix epoch: the server's clock, read with one TIME from the server the
    /// store checked (on a Cluster the owner of its hash slot), which runs every script of the store, plus the time
    /// offset, which is zero but in tests.
    /// </summary>
    private async Task<long> ReadServerTimeAsync(CancellationToken ct)
    {
        var server = await _readiness.GetServerAsync(ct).ConfigureAwait(false);
        var reply = await server.ExecuteAsync("TIME").ConfigureAwait(false);
        var parts = (RedisResult[]?)reply;
        if (parts is not { Length: 2 }
            || !long.TryParse((string?)parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || !long.TryParse((string?)parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var microseconds))
        {
            throw new InvalidOperationException(
                $"The Redis server answered TIME with {reply}, not with its time in seconds and microseconds, so the store cannot read its clock.");
        }

        return (seconds * 1_000_000) + microseconds + _timeOffset.Microseconds;
    }

    /// <summary>The layout version in the store hash; 0 when it holds none.</summary>
    private async Task<int> ReadStoredVersionAsync(IDatabaseAsync database)
    {
        var value = await database.HashGetAsync(_keys.Store, _layoutField).ConfigureAwait(false);
        if (value.IsNull)
        {
            return 0;
        }

        return ParseVersion(value.ToString());
    }

    private int ParseVersion(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            ? version
            : throw new InvalidOperationException(
                $"The field {_layoutField} of the Redis hash {_keys.Store} holds \"{value}\", which is not a key-layout version. " +
                $"Set it to the layout version the keys under the prefix \"{_keyPrefix}\" follow, as {MigrationScript} says.");

    /// <summary>Waits for the migration lock, logging once when another node holds it.</summary>
    private async Task TakeMigrationLockAsync(IDatabaseAsync database, string token, CancellationToken ct)
    {
        var logged = false;
        // Sent as written: StringSetAsync turns a whole number of seconds into EX, and the store sets keys with NX PX only.
        while ((await database.ExecuteAsync("SET", _keys.MigrationLock, token, "NX", "PX", _migrationLockExpiryMilliseconds)
            .ConfigureAwait(false)).IsNull)
        {
            if (!logged)
            {
                RedisLog.LayoutMigrationLockWaiting(_logger, _keyPrefix);
                logged = true;
            }

            // The wait has no limit of its own: it ends when the holder releases the lock or it expires, or ct cancels it.
            await Task.Delay(_migrationLockPoll, _timeProvider, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Releases the migration lock when this call holds it, also when the call failed or was cancelled, so the next node
    /// need not wait for it to expire. A release that fails is logged and not thrown, so it never hides the call's own
    /// outcome: the lock then expires on its own.
    /// </summary>
    /// <param name="database">Database 0.</param>
    /// <param name="token">The call's lock token.</param>
    /// <param name="now">The call's time, when it was read; otherwise the release reads it.</param>
    private async Task ReleaseMigrationLockAsync(IDatabaseAsync database, string token, long? now)
    {
        try
        {
            var time = now ?? await ReadServerTimeAsync(CancellationToken.None).ConfigureAwait(false);
            await RedisScripts.ReleaseMigrationLock.EvaluateAsync(database, [_keys.MigrationLock], time, token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RedisLog.LayoutMigrationLockNotReleased(_logger, _keyPrefix, exception);
        }
    }

    /// <summary>Runs one migration's script; returns the version the store hash holds afterwards.</summary>
    private async Task<int> RecordLayoutVersionAsync(IDatabaseAsync database, string token, long now, LayoutMigration migration)
    {
        RedisResult reply;
        try
        {
            reply = await RedisScripts.MigrateLayout.EvaluateAsync(
                database,
                [_keys.Store, _keys.MigrationLock],
                now,
                token,
                migration.Version - 1,
                migration.Version).ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (exception.Message.StartsWith("LOCKLOST", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The migration lock of the Bellhop keys under the prefix \"{_keyPrefix}\" expired before this node recorded " +
                $"key-layout version {migration.Version}, so it recorded nothing. The next start applies the migration again.",
                exception);
        }

        return ParseVersion((string?)reply);
    }

    /// <summary>How long a job is kept in each finished state: the expiry its keys get when it enters one.</summary>
    private sealed record Retention(TimeSpan Succeeded, TimeSpan Cancelled, TimeSpan DeadLettered);

    private static bool IsStale(RedisResult reply) =>
        !reply.IsNull && reply.Resp2Type is ResultType.BulkString or ResultType.SimpleString && (string?)reply == _staleReply;

    /// <summary>Throws when a call has read <paramref name="reads"/> times, each made stale by other calls before its script ran.</summary>
    private static void RequireAnotherRead(int reads, string what)
    {
        if (reads >= _maxReads)
        {
            throw new InvalidOperationException(
                $"The Redis store could not {what}: {reads} times in a row, other calls changed the keys it read before its " +
                "script ran. Nothing was changed; try again.");
        }
    }
}
