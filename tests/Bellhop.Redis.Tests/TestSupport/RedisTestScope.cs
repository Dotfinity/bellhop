using System.Collections.Concurrent;
using Bellhop.Redis.Scripts;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// One test's share of the server: a key prefix of its own, and client names of its own for every connection the test
/// gives a store, so its commands can be told apart in the server's recording while other tests run. Disposing it
/// disposes what it created, then checks the store's recorded commands (<see cref="RecordingChecks"/>) and the keys under
/// its prefix (<see cref="KeyLayout"/>) with the running counters (<see cref="RunningCounters"/>) and the throttle keys'
/// sets (<see cref="ThrottleIndexes"/>), and removes the keys.
/// </summary>
/// <remarks>
/// A store claims nothing while its namespace's generation marker is missing, and only a worker node writes one, then
/// pauses claims for a LeaseDuration; so a scope seeds the default namespace's marker when it is created, unflagged as a
/// finished reconciliation leaves it, unless it is created without: <see cref="SeedGenerationAsync"/> seeds another
/// namespace's, <see cref="RemoveGenerationAsync"/> takes one away again.
/// </remarks>
internal sealed class RedisTestScope : IAsyncDisposable
{
    /// <summary>The prefix a store uses when none is configured.</summary>
    public const string DefaultPrefix = "bellhop:";

    /// <summary>The end of the client name of an application's multiplexer, which a store borrows.</summary>
    public const string ApplicationSuffix = "-app";

    private readonly RedisServer _server;
    private readonly List<IAsyncDisposable> _owned = [];
    private readonly ConcurrentQueue<long> _offsets = new([0]);
    private readonly ConcurrentDictionary<string, bool> _seeded = new(StringComparer.Ordinal);
    private int _start;
    private int _connections;

    private RedisTestScope(RedisServer server, string prefix, int start)
    {
        _server = server;
        Prefix = prefix;
        Stem = $"bt-{Guid.NewGuid():N}";
        _start = start;
    }

    /// <summary>The key prefix of the test's stores: unique to the test, or <see cref="DefaultPrefix"/>.</summary>
    public string Prefix { get; }

    /// <summary>The start of every client name the scope gives a connection.</summary>
    public string Stem { get; }

    public RedisServer Server => _server;

    /// <summary>The offset every store of the scope adds to the server's clock: time passes for them only through it.</summary>
    public RedisTimeOffset TimeOffset { get; } = new();

    /// <summary>
    /// Lets <paramref name="time"/> pass for every store of the scope, by moving their shared offset; the recording
    /// checks accept ARGV[1] at every offset the scope has used.
    /// </summary>
    public void PassTime(TimeSpan time) => _offsets.Enqueue(TimeOffset.Advance(time));

    /// <summary>
    /// A scope with a prefix of its own, or with the default prefix, whose keys are removed first: a test on the default
    /// prefix runs in <see cref="ServerWideTests"/>, so no other test has keys there.
    /// </summary>
    /// <param name="server">The server.</param>
    /// <param name="defaultPrefix">Whether the scope's stores use the default prefix.</param>
    /// <param name="seedsGeneration">
    /// Whether the default namespace's generation marker is seeded; false for a test of an empty server.
    /// </param>
    public static async Task<RedisTestScope> CreateAsync(RedisServer server, bool defaultPrefix = false, bool seedsGeneration = true)
    {
        var prefix = defaultPrefix ? DefaultPrefix : $"bt-{Guid.NewGuid():N}:";
        if (defaultPrefix)
        {
            await DeleteKeysAsync(server, prefix);
        }

        var scope = new RedisTestScope(server, prefix, server.OpenScope());
        if (seedsGeneration)
        {
            await scope.SeedGenerationAsync();
        }

        return scope;
    }

    /// <summary>
    /// Writes the namespace's generation marker, unflagged, at the server's time, as a worker node leaves it once its
    /// reconciliation ended, so the scope's stores claim at once; on the admin connection, which no store uses. Only the
    /// first call for a namespace writes.
    /// </summary>
    public async Task SeedGenerationAsync(string namespaceName = StoreNamespace.Default)
    {
        if (!_seeded.TryAdd(namespaceName, true))
        {
            return;
        }

        var now = (RedisValue)(await _server.ServerMicrosecondsAsync()).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await _server.AdminDatabase.HashSetAsync(GenerationKey(namespaceName), [new("marker", now), new("last-reset", now)]);
    }

    /// <summary>Deletes the namespace's generation marker, for a test that starts from a server without one.</summary>
    public async Task RemoveGenerationAsync(string namespaceName = StoreNamespace.Default) =>
        await _server.AdminDatabase.KeyDeleteAsync(GenerationKey(namespaceName));

    /// <summary>The namespace's generation hash as the server holds it now, read on the admin connection.</summary>
    public async Task<GenerationHash> GenerationAsync(string namespaceName = StoreNamespace.Default) =>
        await GenerationHash.ReadAsync(_server.AdminDatabase, GenerationKey(namespaceName));

    /// <summary>
    /// Writes the namespace's generation hash as given, on the admin connection, as a restore or a failover would bring it
    /// back; a field given null is removed.
    /// </summary>
    public async Task WriteGenerationAsync(long marker, long? reconciling, long lastReset, string namespaceName = StoreNamespace.Default)
    {
        var key = GenerationKey(namespaceName);
        await _server.AdminDatabase.KeyDeleteAsync(key);
        HashEntry[] fields = reconciling is { } flag
            ? [new("marker", marker), new("reconciling", flag), new("last-reset", lastReset)]
            : [new("marker", marker), new("last-reset", lastReset)];
        await _server.AdminDatabase.HashSetAsync(key, fields);
    }

    /// <summary>The namespace's generation hash under the scope's prefix.</summary>
    public RedisKey GenerationKey(string namespaceName = StoreNamespace.Default) => $"{Prefix}{{_shared}}{{{namespaceName}}}:generation";

    /// <summary>The namespace's reset record under the scope's prefix.</summary>
    public RedisKey ResetKey(string namespaceName = StoreNamespace.Default) => $"{Prefix}{{_shared}}{{{namespaceName}}}:reset";

    /// <summary>The namespace's reset record as the server holds it now, read on the admin connection.</summary>
    public async Task<ResetHash> ResetAsync(string namespaceName = StoreNamespace.Default) =>
        await ResetHash.ReadAsync(_server.AdminDatabase, ResetKey(namespaceName));

    /// <summary>
    /// Writes the namespace's reset record as given, on the admin connection, as a restore or a later reset would leave
    /// it; <see cref="ResetHash.None"/> removes it.
    /// </summary>
    public async Task WriteResetAsync(ResetHash record, string namespaceName = StoreNamespace.Default)
    {
        var key = ResetKey(namespaceName);
        await _server.AdminDatabase.KeyDeleteAsync(key);
        var fields = new List<HashEntry>();
        if (record.State is { } state)
        {
            fields.Add(new("state", state));
        }

        if (record.Reset is { } reset)
        {
            fields.Add(new("reset", reset));
        }

        if (record.AcknowledgedAt is { } at)
        {
            fields.Add(new("acknowledged-at", at));
        }

        if (fields.Count > 0)
        {
            await _server.AdminDatabase.HashSetAsync(key, [.. fields]);
        }
    }

    /// <summary>The server's connection string with a client name of the scope's own, new at each call.</summary>
    /// <param name="settings">More settings, such as <c>defaultDatabase=0</c>, appended as they are.</param>
    public string ConnectionString(string? settings = null) => ConnectionString(settings, "");

    private string ConnectionString(string? settings, string suffix)
    {
        var name = $"{Stem}-{Interlocked.Increment(ref _connections)}{suffix}";
        return $"{_server.ConnectionString},name={name}{(settings is null ? "" : "," + settings)}";
    }

    /// <summary>
    /// A multiplexer of the scope, as an application opens one, which a store may borrow; disposed with the scope. Its
    /// client name ends in <see cref="ApplicationSuffix"/>.
    /// </summary>
    public async Task<ConnectionMultiplexer> ConnectAsync(string? settings = null)
    {
        var multiplexer = await ConnectionMultiplexer.ConnectAsync(ConnectionString(settings, ApplicationSuffix));
        _owned.Add(multiplexer);
        return multiplexer;
    }

    /// <summary>A store under the scope's prefix that opens its own multiplexer; disposed with the scope. Does no I/O.</summary>
    /// <param name="bellhop">The node's options, for the retention of finished jobs and LeaseDuration; the defaults when null.</param>
    /// <param name="recurringReconcileInterval">How long the generation marker goes unchanged before a worker advances it.</param>
    public RedisJobStore CreateStore(
        string namespaceName = StoreNamespace.Default,
        TimeProvider? clock = null,
        ILoggerFactory? loggerFactory = null,
        string? settings = null,
        TimeSpan? staleNodeAge = null,
        BellhopOptions? bellhop = null,
        TimeSpan? recurringReconcileInterval = null) =>
        Own(new RedisJobStore(
            new RedisConnection(ConnectionString(settings)),
            new RedisStoreOptions
            {
                KeyPrefix = Prefix,
                StaleNodeAge = staleNodeAge,
                RecurringReconcileInterval = recurringReconcileInterval ?? RedisStoreOptions.DefaultRecurringReconcileInterval,
            },
            clock ?? new FakeTimeProvider(),
            loggerFactory ?? NullLoggerFactory.Instance,
            namespaceName,
            bellhop,
            TimeOffset));

    /// <summary>A store under the scope's prefix on the given multiplexer, which it borrows; disposed with the scope.</summary>
    public RedisJobStore CreateStore(
        IConnectionMultiplexer multiplexer, string namespaceName = StoreNamespace.Default, TimeProvider? clock = null, ILoggerFactory? loggerFactory = null) =>
        Own(new RedisJobStore(
            new RedisConnection(multiplexer), Options(), clock ?? new FakeTimeProvider(), loggerFactory ?? NullLoggerFactory.Instance, namespaceName, timeOffset: TimeOffset));

    /// <summary>The store options with the scope's prefix.</summary>
    public RedisStoreOptions Options() => new() { KeyPrefix = Prefix };

    /// <summary>Disposes <paramref name="disposable"/> with the scope, before the checks.</summary>
    public T Own<T>(T disposable)
        where T : IAsyncDisposable
    {
        _owned.Add(disposable);
        return disposable;
    }

    /// <summary>
    /// Deletes every key under the scope's prefix, the shared tag's included, as FLUSHALL would for the scope's stores; a
    /// real FLUSHALL would empty the server under the tests that run alongside.
    /// </summary>
    public Task FlushAsync() => DeleteKeysAsync(_server, Prefix);

    /// <summary>Every key under the scope's prefix, read with SCAN.</summary>
    public async Task<IReadOnlyList<string>> KeysAsync() => await KeysAsync(_server, Prefix);

    /// <summary>The recorded commands of the scope's connections so far, with the commands their scripts ran.</summary>
    public async Task<IReadOnlyList<MonitorLine>> RecordedAsync()
    {
        var end = await _server.SyncAsync();
        return [.. RecordingChecks.Attribute(Window(end), await ListedNamesAsync(end)).Where(l => IsScopes(l.Name)).Select(l => l.Line)];
    }

    /// <summary>Every client's recorded commands since the scope began, each with its client's name.</summary>
    public async Task<IReadOnlyList<AttributedLine>> AllRecordedAsync()
    {
        var end = await _server.SyncAsync();
        return RecordingChecks.Attribute(Window(end), await ListedNamesAsync(end));
    }

    /// <summary>
    /// What the scope's stores did against the rules: their recorded commands, then the keys under the prefix, then the
    /// running counters against the Processing jobs they count, and the throttle keys' sets against the jobs they list.
    /// Without a recording, only the keys, the counters and the sets.
    /// </summary>
    public async Task<IReadOnlyList<string>> ViolationsAsync()
    {
        var violations = new List<string>();
        if (_server.Records)
        {
            var end = await _server.SyncAsync();
            violations.AddRange(RecordingChecks.Violations(Window(end), IsScopes, Rules(Prefix, [.. _offsets]), await ListedNamesAsync(end)));
        }

        var keys = new List<(string, string)>();
        foreach (var key in await KeysAsync())
        {
            keys.Add((key, TypeName(await _server.AdminDatabase.KeyTypeAsync(key))));
        }

        violations.AddRange(KeyLayout.Document.Violations(keys, Prefix));
        violations.AddRange(await RunningCounters.ViolationsAsync(_server.AdminDatabase, keys, Prefix));
        violations.AddRange(await ThrottleIndexes.ViolationsAsync(_server.AdminDatabase, keys, Prefix));
        return violations;
    }

    /// <summary>The type as the server's TYPE command names it, as the layout check compares it.</summary>
    private static string TypeName(RedisType type) => type == RedisType.SortedSet ? "zset" : type.ToString().ToLowerInvariant();

    /// <summary>
    /// The rules of the store's scripts and layout, for keys under <paramref name="prefix"/>, with the time offsets the
    /// stores used: zero only when none are given.
    /// </summary>
    public static RecordingRules Rules(string prefix, IReadOnlyCollection<long>? timeOffsets = null) =>
        new(
            prefix,
            KeyLayout.Document,
            RedisScripts.All.ToDictionary(s => s.Sha1, s => s.Source, StringComparer.Ordinal),
            name => name.EndsWith(ApplicationSuffix, StringComparison.Ordinal),
            RedisScripts.All.Where(s => s.SpansStoreWideKeys).Select(s => s.Sha1).ToHashSet(StringComparer.Ordinal),
            timeOffsets);

    public async ValueTask DisposeAsync()
    {
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            await _owned[i].DisposeAsync();
        }

        try
        {
            var violations = await ViolationsAsync();
            if (violations.Count > 0)
            {
                throw new InvalidOperationException(
                    $"The test's store broke {violations.Count} rule(s) of the Redis store:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
            }
        }
        finally
        {
            await DeleteKeysAsync(_server, Prefix);
            _server.CloseScope(_start);
        }
    }

    /// <summary>
    /// Starts the window over on the server's new recorder, after the server restarted: what was recorded before is
    /// gone with the old recorder, so a test checks it before the restart.
    /// </summary>
    public void RecorderRestarted() => _start = _server.ReopenScope(_start);

    /// <summary>
    /// The names of the scope's open connections by address, as the server lists them after the window that ends at
    /// <paramref name="end"/>. An address a connection started on after the window is left out: the connection there may
    /// have taken it from a closed one whose lines are in the window.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> ListedNamesAsync(int end)
    {
        var listed = await _server.AdminServer.ClientListAsync();
        var started = _server.Recorder.Range(end, await _server.SyncAsync())
            .Where(RecordingChecks.StartsConnection)
            .Select(l => l.Client)
            .ToHashSet(StringComparer.Ordinal);
        return listed
            .Where(c => IsScopes(c.Name) && c.Address is not null && !started.Contains(Format(c.Address)))
            .ToDictionary(c => Format(c.Address!), c => c.Name!, StringComparer.Ordinal);
    }

    private static string Format(System.Net.EndPoint address) => address switch
    {
        System.Net.IPEndPoint ip => $"{ip.Address}:{ip.Port}",
        _ => address.ToString() ?? "",
    };

    private bool IsScopes(string? name) => name is not null && name.StartsWith(Stem + "-", StringComparison.Ordinal);

    private IReadOnlyList<MonitorLine> Window(int end) => _server.Recorder.Range(_start, end);

    // SCAN may return a key more than once, when the server resizes its key table during the scan.
    private static async Task<IReadOnlyList<string>> KeysAsync(RedisServer server, string prefix)
    {
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var key in server.AdminServer.KeysAsync(0, prefix + "*", pageSize: 500))
        {
            if (seen.Add(key.ToString()))
            {
                keys.Add(key.ToString());
            }
        }

        return keys;
    }

    private static async Task DeleteKeysAsync(RedisServer server, string prefix)
    {
        var keys = await KeysAsync(server, prefix);
        if (keys.Count > 0)
        {
            await server.AdminDatabase.KeyDeleteAsync([.. keys.Select(k => (RedisKey)k)]);
        }
    }
}
