using System.Net;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis;

/// <summary>
/// The gate every command of the store passes to reach the server, except the wake-up subscriptions, which the client
/// restores by itself on its subscription connection: a call goes through only once the store has checked the server
/// on the current connection (<see cref="RedisServerProbe"/>), and the first call after every lost connection or change
/// of roles checks it again.
/// </summary>
/// <remarks>
/// <para>
/// The check runs on one server: the multiplexer's first connected primary, or a primary still reconnecting when none is
/// connected, whose commands then wait in the client's backlog as any call's would. The client's view of the roles can be
/// behind, so the check also asks the server: one that answers as a replica, in HELLO's <c>role</c> or else INFO's, is
/// an outage, as if no primary were reachable, which logs nothing and leaves the last passing check as it was. The store
/// is ready on that server while it stays a connected primary.
/// </para>
/// <para>
/// On a Cluster (a server the client reports as <see cref="ServerType.Cluster"/>), the first primary may be a shard that
/// holds none of the store's keys, so the check runs on the primary that owns the store's hash slot, where every script
/// of the store goes: the server the client routes the slot to, once a CLUSTER NODES reply the client holds names it the
/// slot's primary, as the client routes a slot whose owner it cannot reach to any other connected primary. An owner the
/// client reports disconnected or as a replica, or a routed server no reply names, is an outage, as above. The store is
/// ready on the owner while it stays a connected primary, named so, and the slot still routes to it: a slot that moved,
/// after a resharding or a failover the client learned of with no event, is another connection, checked in full.
/// </para>
/// <para>
/// Each connection is a generation: a lost or restored interactive connection, a change of the multiplexer's
/// configuration (a failover), a new multiplexer, and a checked server found disconnected or demoted to a replica, which
/// the client reports with no event after a REPLICAOF, each start the next one, and make the store Connecting, also from
/// Reconciling. A check passes for its own generation only, so one that a change overtook marks nothing and the call
/// checks again. What the overtaken check found is kept, though: when the next check's HELLO shows the same connection,
/// it decides on that, refusing or logging as the overtaken check would have, without sending INFO or the script again,
/// so the server is checked once per connection.
/// </para>
/// <para>
/// The client raises its events on other threads and in no fixed order, so one reconnection can start several
/// generations, and a call between the events would check the same connection twice. Each check therefore starts with
/// the bare HELLO, whose <c>id</c> is the server's id for the connection: on the server the last check passed on, with
/// the same id, the same role and the same count of sockets the client has opened to it, the store is ready again with
/// nothing else sent and nothing logged. The socket count tells a reconnection from the same id handed out again after a
/// server restart, and the role a REPLICAOF and back on a connection that stayed open. A server that answers HELLO with
/// no id or no role gets the full check, and so does the first check after the store found its server demoted or
/// disconnected, as that is a change of roles.
/// </para>
/// <para>
/// One window stays open: a call sent between a new connection and the first event the client raises for it reaches
/// the server before any check. Closing it would cost a round trip on every call; the event comes within milliseconds,
/// and the next call checks.
/// </para>
/// <para>
/// One check runs at a time for all the calls of a generation; a caller's token ends only its own wait. A check that fails
/// is tried again by the next call. What it finds is logged once per connection, when it passes and before the store is
/// marked ready: a starting node refuses
/// a server without scripting or with an evicting maxmemory-policy (<see cref="StoreServerRefusedException"/>, which the
/// host logs), and a running node logs an evicting server as an error and keeps working on it. A running node whose
/// server stops running scripts logs it once per generation, and every call fails until one does.
/// </para>
/// <para>
/// Once the store is Ready, a call costs one field read and two property reads of the server, and no round trip; on a
/// Cluster also the client's route for the slot and a look for the slot's owner in the CLUSTER NODES replies it holds.
/// Thread-safe; the event handlers never throw or block. The store's <see cref="RedisGeneration"/> switches Reconciling
/// under its own lock, which is taken before this one: nothing here calls into it.
/// </para>
/// </remarks>
internal sealed class RedisReadiness : IReconcilingState, IDisposable
{
    // Each check overtaken by another change of the connection costs its round trips, so a call waits for a few only.
    private const int MaxChecks = 10;

    private readonly RedisConnection _connection;
    private readonly RedisKey _route;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private IConnectionMultiplexer? _watched;

    // The connection while its current generation's check has passed; null otherwise. Read without the lock by every call.
    private CheckedConnection? _ready;

    // The connection the last check passed on, kept across generations to recognise it when a later event names it again.
    private CheckedConnection? _lastPassed;
    private long _generation;
    private long _passedGeneration = -1;
    private long _scriptingLoggedGeneration = -1;
    private Check? _check;

    // What a check that a change overtook found, for the next check to use when its HELLO shows the same connection.
    private Candidate? _candidate;
    private DetectedServer? _server;
    private bool _reconciling;
    private bool _running;
    private bool _disposed;

    /// <summary>Creates the gate of a store's connection.</summary>
    /// <param name="connection">The store's connection.</param>
    /// <param name="route">A name in the store's hash slot: on a Cluster, the check runs on the primary that owns it.</param>
    /// <param name="logger">Where what the check finds is logged.</param>
    public RedisReadiness(RedisConnection connection, RedisKey route, ILogger logger)
    {
        _connection = connection;
        _route = route;
        _logger = logger;
    }

    /// <summary>Whether the connection opened its multiplexer itself, and so disposes it.</summary>
    public bool OwnsMultiplexer => _connection.OwnsMultiplexer;

    /// <summary>Where the store stands on the current connection.</summary>
    public RedisStoreState State
    {
        get
        {
            lock (_gate)
            {
                return _passedGeneration != _generation ? RedisStoreState.Connecting
                    : _reconciling ? RedisStoreState.Reconciling
                    : RedisStoreState.Ready;
            }
        }
    }

    /// <summary>The server the last passing check found, kept while the store checks again; null before the first.</summary>
    public DetectedServer? Server
    {
        get
        {
            lock (_gate)
            {
                return _server;
            }
        }
    }

    /// <summary>The node is running: from now on an evicting server is logged rather than refused.</summary>
    public void NodeRunning()
    {
        lock (_gate)
        {
            _running = true;
        }
    }

    /// <summary>Ready becomes Reconciling; false, and nothing changes, from any other state.</summary>
    public bool EnterReconciling()
    {
        lock (_gate)
        {
            if (_passedGeneration != _generation || _reconciling)
            {
                return false;
            }

            _reconciling = true;
            return true;
        }
    }

    /// <summary>Reconciling becomes Ready again, without a check and without logging; false, and nothing changes, from any other state.</summary>
    public bool LeaveReconciling()
    {
        lock (_gate)
        {
            if (_passedGeneration != _generation || !_reconciling)
            {
                return false;
            }

            _reconciling = false;
            return true;
        }
    }

    /// <summary>Database 0, once the store is ready on the current connection.</summary>
    /// <param name="ct">Ends this call's wait for the connect or the check, which go on for the next call.</param>
    /// <exception cref="StoreServerRefusedException">The store refuses the server.</exception>
    public async Task<IDatabase> GetDatabaseAsync(CancellationToken ct) =>
        (await GetReadyAsync(ct).ConfigureAwait(false)).Multiplexer.GetDatabase(RedisConnection.Database);

    /// <summary>The multiplexer, once the store is ready on the current connection.</summary>
    /// <param name="ct">Ends this call's wait for the connect or the check, which go on for the next call.</param>
    /// <exception cref="StoreServerRefusedException">The store refuses the server.</exception>
    /// <exception cref="ObjectDisposedException">The store was disposed.</exception>
    public async Task<IConnectionMultiplexer> GetMultiplexerAsync(CancellationToken ct) =>
        (await GetReadyAsync(ct).ConfigureAwait(false)).Multiplexer;

    /// <summary>The server the store checked, once it is ready on it: the health check reads that server.</summary>
    /// <param name="ct">Ends this call's wait for the connect or the check, which go on for the next call.</param>
    /// <exception cref="StoreServerRefusedException">The store refuses the server.</exception>
    public async Task<IServer> GetServerAsync(CancellationToken ct) =>
        (await GetReadyAsync(ct).ConfigureAwait(false)).Server;

    /// <summary>Stops following the multiplexer's events; the multiplexer is the connection's to dispose. Every call after the first does nothing.</summary>
    public void Dispose()
    {
        IConnectionMultiplexer? watched;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            watched = _watched;
            _watched = null;
            Volatile.Write(ref _ready, null);
        }

        if (watched is not null)
        {
            Unfollow(watched);
        }
    }

    private async Task<CheckedConnection> GetReadyAsync(CancellationToken ct)
    {
        var multiplexer = await _connection.GetMultiplexerAsync(ct).ConfigureAwait(false);
        var ready = Volatile.Read(ref _ready);
        return ready is not null && ReferenceEquals(ready.Multiplexer, multiplexer) && StillServes(ready)
            ? ready
            : await BecomeReadyAsync(multiplexer, ct).ConfigureAwait(false);
    }

    private async Task<CheckedConnection> BecomeReadyAsync(IConnectionMultiplexer multiplexer, CancellationToken ct)
    {
        for (var checks = 1; ; checks++)
        {
            Task<CheckedConnection?> check;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                Follow(multiplexer);
                if (_passedGeneration == _generation)
                {
                    if (_ready is { } ready && StillServes(ready))
                    {
                        return ready;
                    }

                    // Demoted or disconnected with no event yet, as after a REPLICAOF, or no longer the owner of the store's
                    // slot: another connection, checked in full again, since a server promoted back on the same open
                    // connection answers HELLO as it did before.
                    NextGeneration();
                    _lastPassed = null;
                }

                if (_check is not { } current || current.Generation != _generation || current.Task.IsFaulted || current.Task.IsCanceled)
                {
                    var generation = _generation;
                    current = new Check(generation, Task.Run(() => CheckAsync(multiplexer, generation), CancellationToken.None));
                    ObserveFailure(current.Task);
                    _check = current;
                }

                check = current.Task;
            }

            if (await check.WaitAsync(ct).ConfigureAwait(false) is { } passed)
            {
                return passed;
            }

            if (checks == MaxChecks)
            {
                throw new RedisConnectionException(
                    ConnectionFailureType.SocketFailure,
                    CommandFlags.None,
                    $"The connection to the Redis server changed {MaxChecks} times while the store checked the server on it, " +
                    "so the store could not finish a check; the next call checks again.",
                    null,
                    CommandStatus.Unknown);
            }
        }
    }

    /// <summary>Follows a multiplexer the gate has not seen yet, which is a new connection; under the lock.</summary>
    private void Follow(IConnectionMultiplexer multiplexer)
    {
        if (ReferenceEquals(_watched, multiplexer))
        {
            return;
        }

        if (_watched is not null)
        {
            Unfollow(_watched);
        }

        _watched = multiplexer;
        multiplexer.ConnectionFailed += OnConnectionChanged;
        multiplexer.ConnectionRestored += OnConnectionChanged;
        multiplexer.ConfigurationChanged += OnConfigurationChanged;
        NextGeneration();
    }

    private void Unfollow(IConnectionMultiplexer multiplexer)
    {
        multiplexer.ConnectionFailed -= OnConnectionChanged;
        multiplexer.ConnectionRestored -= OnConnectionChanged;
        multiplexer.ConfigurationChanged -= OnConfigurationChanged;
    }

    /// <summary>Under the lock.</summary>
    private void NextGeneration()
    {
        _generation++;
        _reconciling = false;
        Volatile.Write(ref _ready, null);
    }

    // The subscription connection carries only the wake-ups, which RedisWakeups follows.
    private void OnConnectionChanged(object? sender, ConnectionFailedEventArgs e)
    {
        if (e.ConnectionType == ConnectionType.Interactive)
        {
            OnChanged();
        }
    }

    private void OnConfigurationChanged(object? sender, EndPointEventArgs e) => OnChanged();

    private void OnChanged()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                NextGeneration();
            }
        }
    }

    /// <summary>
    /// Checks the server for <paramref name="generation"/>: the connection the store is ready on, or null when a change of
    /// the connection overtook the check.
    /// </summary>
    private async Task<CheckedConnection?> CheckAsync(IConnectionMultiplexer multiplexer, long generation)
    {
        var clustered = IsCluster(multiplexer);
        var target = clustered ? SlotOwner(multiplexer) : Primary(multiplexer);
        var hello = await RedisServerProbe.ReadHelloAsync(target).ConfigureAwait(false);
        RequirePrimary(RedisServerProbe.Field(hello, "role"));

        // Read after HELLO: a reconnection between the two shows as another count, and the full check follows.
        var connection = new CheckedConnection(
            multiplexer,
            target,
            RedisServerProbe.Field(hello, "id"),
            RedisServerProbe.Field(hello, "role"),
            target.GetCounters().Interactive.SocketCount,
            clustered);
        Candidate? found;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Overtaken(multiplexer, generation, clustered))
            {
                return null;
            }

            if (connection.IsSameAs(_lastPassed))
            {
                // A late or repeated event for the connection the last check passed on: nothing about it changed.
                _passedGeneration = generation;
                Volatile.Write(ref _ready, connection);
                return connection;
            }

            found = _candidate is { } kept && connection.IsSameAs(kept.Connection) ? kept : null;
            _candidate = null;
        }

        var server = found?.Server ?? await RedisServerProbe.DetectAsync(target, hello).ConfigureAwait(false);
        var logged = found?.Logged ?? false;
        RequirePrimary(server.Role);
        bool running;
        var logScripting = false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Overtaken(multiplexer, generation, clustered))
            {
                _candidate = new Candidate(connection, server, logged);
                return null;
            }

            running = _running;
            if (server.ScriptingError is not null)
            {
                logScripting = running && _scriptingLoggedGeneration != generation;
                if (logScripting)
                {
                    _scriptingLoggedGeneration = generation;
                }
            }
        }

        if (server.ScriptingError is { } error)
        {
            var advice = ScriptingAdvice(server, error);
            if (logScripting)
            {
                RedisLog.ScriptingUnavailable(_logger, server.Describe(), error, advice);
            }

            throw new StoreServerRefusedException(
                error == RedisServerProbe.EvalDisabledByClient
                    ? "The multiplexer the application gave the Bellhop Redis store disables EVAL in its CommandMap, so the " +
                        "store can send neither the trivial script it checks scripting with nor any of its own: it makes every " +
                        $"change with a script, so it cannot work through this multiplexer{(running ? "" : " and the node does not start")}. {advice}"
                    : $"The Redis server {server.Describe()} refused the trivial script (EVAL \"{RedisServerProbe.ProbeScript}\" 0) " +
                        $"the Bellhop Redis store sends to check that it runs scripts: {error}. The store makes every change with a " +
                        $"script, so it cannot work on this server{(running ? "" : " and the node does not start")}. {advice}");
        }

        if (!running && server.MayEvict)
        {
            throw new StoreServerRefusedException(
                $"The Redis server {server.Describe()} has maxmemory-policy {server.MaxMemoryPolicy}. Under any policy other " +
                "than noeviction the server evicts keys when it reaches maxmemory, and eviction can silently delete job data " +
                "without any reset being detected, so the node does not start on it. Set maxmemory-policy to noeviction on " +
                "the server (CONFIG SET maxmemory-policy noeviction, and in its configuration so that a restart keeps it), " +
                "then start the node again.");
        }

        // Logged before the store is marked ready, so a logger that throws leaves it Connecting rather than failing the
        // callers of a store that is already ready.
        if (!logged)
        {
            LogConnected(server, running);
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Overtaken(multiplexer, generation, clustered))
            {
                _candidate = new Candidate(connection, server, Logged: true);
                return null;
            }

            _passedGeneration = generation;
            _server = server;
            _lastPassed = connection;
            _candidate = null;
            Volatile.Write(ref _ready, connection);
        }

        return connection;
    }

    /// <summary>
    /// Whether a change overtook the check of <paramref name="generation"/>, under the lock: another generation, or the
    /// client now reports the servers as a Cluster's, or no longer, which chooses another server to check. A check that
    /// starts before the client's handshake has set the server type takes the type it then gives, so that change starts
    /// the next generation here, for the call to check again.
    /// </summary>
    private bool Overtaken(IConnectionMultiplexer multiplexer, long generation, bool clustered)
    {
        if (generation != _generation)
        {
            return true;
        }

        if (IsCluster(multiplexer) == clustered)
        {
            return false;
        }

        NextGeneration();
        return true;
    }

    /// <summary>
    /// The multiplexer's first connected primary; else a primary still reconnecting, whose commands wait in the client's
    /// backlog for the connection to return.
    /// </summary>
    /// <exception cref="RedisConnectionException">The multiplexer knows no primary.</exception>
    private static IServer Primary(IConnectionMultiplexer multiplexer)
    {
        IServer? reconnecting = null;
        foreach (var server in multiplexer.GetServers())
        {
            if (server.IsReplica)
            {
                continue;
            }

            if (server.IsConnected)
            {
                return server;
            }

            reconnecting ??= server;
        }

        return reconnecting ?? throw NoPrimary("found no primary among the servers its multiplexer knows");
    }

    /// <summary>The primary that owns the store's hash slot on a Cluster, as the client's slot map gives it.</summary>
    /// <exception cref="RedisConnectionException">The client knows no connected primary that owns the slot.</exception>
    private IServer SlotOwner(IConnectionMultiplexer multiplexer)
    {
        IServer routed;
        try
        {
            routed = multiplexer.GetServer(_route, flags: CommandFlags.DemandMaster);
        }
        catch (InvalidOperationException exception)
        {
            // The client throws when it can select no server at all for the slot.
            throw NoPrimary("found no server the client can route its hash slot to on the Cluster", exception);
        }

        return IsConnectedPrimary(routed) && IsNamedSlotOwner(multiplexer, routed)
            ? routed
            : throw NoPrimary(
                $"found no connected primary that owns its hash slot on the Cluster (the client routes the slot to {routed.EndPoint}, " +
                "which is disconnected, a replica or not the slot's owner in the Cluster's replies to CLUSTER NODES)");
    }

    /// <summary>
    /// Whether a CLUSTER NODES reply the client holds, the ones its slot map is built from, names
    /// <paramref name="server"/> as the primary of the store's slot.
    /// </summary>
    /// <remarks>
    /// The client's routing alone does not tell the owner: for a slot whose owner it cannot select, it hands out any other
    /// connected primary instead. A reply is a server's view as of the client's last read of it, so the server's own
    /// reply is asked first and then any other's, as after a failover the promoted server's own may still be its view as a
    /// replica; only a server that owned the slot before a resharding can be named by a stale reply.
    /// </remarks>
    private bool IsNamedSlotOwner(IConnectionMultiplexer multiplexer, IServer server)
    {
        var slot = multiplexer.HashSlot(_route);
        var own = server.ClusterConfiguration;
        if (own?.GetBySlot(slot) is { IsMyself: true })
        {
            return true;
        }

        var self = own?.Nodes.FirstOrDefault(static node => node.IsMyself)?.NodeId;
        foreach (var known in multiplexer.GetServers())
        {
            if (known.ClusterConfiguration?.GetBySlot(slot) is { } owner
                && (self is not null ? owner.NodeId == self : Equals(owner.EndPoint, server.EndPoint)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCluster(IConnectionMultiplexer multiplexer) =>
        multiplexer.GetServers().Any(static server => server.ServerType == ServerType.Cluster);

    /// <summary>
    /// Whether the store is still ready on the connection a check passed on: its server is a connected primary and, on a
    /// Cluster, still the owner of the store's slot, to which the client also still routes it.
    /// </summary>
    private bool StillServes(CheckedConnection ready) =>
        IsConnectedPrimary(ready.Server)
        && (!ready.Clustered
            || (Equals(RoutedEndPoint(ready.Multiplexer), ready.Server.EndPoint) && IsNamedSlotOwner(ready.Multiplexer, ready.Server)));

    /// <summary>The server the client routes the store's slot to; null when it can select none, which it throws for.</summary>
    private EndPoint? RoutedEndPoint(IConnectionMultiplexer multiplexer)
    {
        try
        {
            return multiplexer.GetServer(_route, flags: CommandFlags.DemandMaster).EndPoint;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Throws the outage of <see cref="NoPrimary"/> when the server answered with a role other than a primary's.</summary>
    private static void RequirePrimary(string? role)
    {
        if (!DetectedServer.IsPrimaryRole(role))
        {
            throw NoPrimary($"reached a server that answers as a {role}, not as a primary, as during a failover or a REPLICAOF");
        }
    }

    // An outage, not a refusal: a starting node keeps trying, and the next call looks for the primary again.
    private static RedisConnectionException NoPrimary(string what, Exception? inner = null) =>
        new(
            ConnectionFailureType.UnableToConnect,
            CommandFlags.None,
            $"The Redis store {what}, so it cannot check the server or send a call; the next call looks for the primary again.",
            inner,
            CommandStatus.Unknown);

    private static bool IsConnectedPrimary(IServer server) => !server.IsReplica && server.IsConnected;

    private void LogConnected(DetectedServer server, bool running)
    {
        var described = server.Describe();
        RedisLog.ServerDetected(_logger, described);
        if (!server.IsIdentified)
        {
            RedisLog.ServerNotIdentified(_logger);
        }
        else if (server.Family is null)
        {
            RedisLog.ServerFamilyNotRecognised(_logger, server.Name, server.Version);
        }

        if (server.Aof == false)
        {
            RedisLog.PersistenceWithoutAof(_logger, described, DurabilityAdvice(server));
        }
        else if (server.Aof is null)
        {
            RedisLog.PersistenceUnknown(_logger, described, DurabilityAdvice(server));
        }

        if (server.Replicas is int replicas and > 0)
        {
            RedisLog.ReplicationAsynchronous(_logger, described, replicas);
        }

        if (server.MaxMemoryPolicy is null)
        {
            RedisLog.EvictionPolicyUnknown(_logger, described);
        }
        else if (running && server.MayEvict)
        {
            RedisLog.ServerMayEvict(_logger, described, server.MaxMemoryPolicy);
        }
    }

    // An ACL user without EVAL is not a server without scripting, so it names no server flag.
    private static string ScriptingAdvice(DetectedServer server, string error) =>
        error == RedisServerProbe.EvalDisabledByClient
            ? "Remove EVAL and EVALSHA from the commands the multiplexer's CommandMap disables, or pass UseRedis a " +
                "connection string so that the store opens a multiplexer of its own."
        : error.Contains("NOPERM", StringComparison.OrdinalIgnoreCase) || error.Contains("no permissions", StringComparison.OrdinalIgnoreCase)
            ? "The ACL user the store connects as may not run scripts: allow it EVAL and EVALSHA (+eval +evalsha)."
        : server.Family?.ScriptingAdvice is { } flag
            ? $"To run scripts, {flag}."
        : "Turn on Lua scripting on the server.";

    private static string DurabilityAdvice(DetectedServer server) =>
        server.Family?.DurabilityAdvice is { } flag
            ? $"To keep every acknowledged write, {flag}."
            : "Bellhop knows no setting of this server that keeps every acknowledged write.";

    // A check whose callers all stopped waiting has no one to see its failure; the next call checks again.
    private static void ObserveFailure(Task<CheckedConnection?> check) =>
        _ = check.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>What an overtaken check found on its connection, and whether it already logged it.</summary>
    private sealed record Candidate(CheckedConnection Connection, DetectedServer Server, bool Logged);

    /// <summary>The check that runs for a generation.</summary>
    private sealed record Check(long Generation, Task<CheckedConnection?> Task);

    /// <summary>
    /// A connection a check ran on, named by its server, the server's id for it, the role HELLO gave and the client's
    /// socket count.
    /// </summary>
    /// <param name="Multiplexer">The multiplexer the connection belongs to.</param>
    /// <param name="Server">The server the check ran on.</param>
    /// <param name="ConnectionId">HELLO's <c>id</c>; null when the server gave none.</param>
    /// <param name="Role">HELLO's <c>role</c>; null when the server gave none.</param>
    /// <param name="Sockets">How many sockets the client had opened to the server, reconnections included.</param>
    /// <param name="Clustered">Whether the multiplexer is a Cluster's, so the server was chosen as the store's slot owner.</param>
    private sealed record CheckedConnection(
        IConnectionMultiplexer Multiplexer, IServer Server, string? ConnectionId, string? Role, long Sockets, bool Clustered)
    {
        public bool IsSameAs(CheckedConnection? other) =>
            ConnectionId is not null
            && Role is not null
            && other is not null
            && ReferenceEquals(Multiplexer, other.Multiplexer)
            && Equals(Server.EndPoint, other.Server.EndPoint)
            && ConnectionId == other.ConnectionId
            && string.Equals(Role, other.Role, StringComparison.OrdinalIgnoreCase)
            && Sockets == other.Sockets;
    }
}
