using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Bellhop.Dashboard.Tests.Browser;
using Microsoft.Playwright;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// One scenario test's store, empty at the start, and the nodes of the scenario app (Apps/Scenarios) that run on it,
/// each a process of its own: on PostgreSQL, SQL Server and Redis two worker nodes, a dashboard node and an alerts
/// node; on SQLite and the in-memory store one node with every role. Each process's output, and the run's
/// <see cref="RunRecord"/>, are kept in artifacts/acceptance/&lt;test&gt;-&lt;store&gt;/, with the image's name after it
/// for a Redis image other than the default. Disposing it kills what still runs and removes the store's container,
/// also when the test was cancelled.
/// </summary>
/// <remarks>
/// Tests read results through the app's own commands (<see cref="ScenarioNode"/>), on IJobClient and IJobStore, so a check
/// works the same on every store.
/// </remarks>
internal sealed class ScenarioCluster : IAsyncDisposable
{
    /// <summary>The address on the allowlist of every node: the test's loopback HTTP server listens there.</summary>
    public const string AllowedHost = "127.0.0.1";

    /// <summary>Every node's LeaseDuration: short, as a Redis store pauses claims for one lease when it starts on a new server.</summary>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(10);

    private static readonly string _leaseOption = $"Bellhop:LeaseDuration={LeaseDuration:c}";

    private static readonly string[] _options = [$"--{_leaseOption}", $"--Bellhop:DestinationAllowlist:0={AllowedHost}"];

    private static readonly (string Name, ScenarioRoles Roles)[] _clustered =
    [
        ("worker-1", ScenarioRoles.Worker),
        ("worker-2", ScenarioRoles.Worker),
        ("dashboard", ScenarioRoles.Dashboard),
        ("alerts", ScenarioRoles.Alerts),
    ];

    private static readonly (string Name, ScenarioRoles Roles)[] _oneNode = [("node", ScenarioRoles.Worker | ScenarioRoles.Dashboard | ScenarioRoles.Alerts)];

    private readonly BuiltApp _app;
    private readonly UpgradeStore _store;
    private readonly List<NodeProcess> _nodes = [];
    private readonly Stopwatch _clock;
    private readonly string? _settings;
    private readonly IReadOnlyList<string> _dashboard;
    private readonly IReadOnlyDictionary<string, string> _dashboardEnvironment;
    private RunRecord? _record;

    private ScenarioCluster(
        ScenarioStore store,
        BuiltApp app,
        UpgradeStore server,
        string records,
        string? settings,
        IReadOnlyList<string> dashboard,
        IReadOnlyDictionary<string, string> dashboardEnvironment,
        Stopwatch clock)
    {
        Store = store;
        _app = app;
        _store = server;
        Records = records;
        _settings = settings;
        _dashboard = dashboard;
        _dashboardEnvironment = dashboardEnvironment;
        _clock = clock;
    }

    public ScenarioStore Store { get; }

    public string Records { get; }

    public RunRecord Record => _record ?? throw new InvalidOperationException("The cluster has not started.");

    /// <summary>The bearer token the dashboard signs its Admins in with: random for each cluster.</summary>
    public string AdminToken { get; } = RandomNumberGenerator.GetHexString(32, lowercase: true);

    /// <summary>The bearer token of a user in the Operators role, which only Scenario:Dashboard:Access=Roles grants anything.</summary>
    public string OperatorToken { get; } = RandomNumberGenerator.GetHexString(32, lowercase: true);

    /// <summary>The bearer token of a user in the Viewers role, which only Scenario:Dashboard:Access=Roles grants anything.</summary>
    public string ViewerToken { get; } = RandomNumberGenerator.GetHexString(32, lowercase: true);

    public IReadOnlyList<NodeProcess> Nodes => _nodes;

    public IReadOnlyList<NodeProcess> Workers { get; private set; } = [];

    /// <summary>The node the tests create jobs on: the dashboard node, which runs no worker, or the one node.</summary>
    public NodeProcess Client { get; private set; } = null!;

    /// <summary>A node other than <see cref="Client"/> to read results on: the alerts node, or the one node.</summary>
    public NodeProcess Reader { get; private set; } = null!;

    public bool IsClustered => ScenarioStores.IsClustered(Store);

    /// <summary>
    /// Starts the store and the nodes, the first worker alone so that it migrates the store, and writes the record's
    /// header. <paramref name="settings"/>, when given, is the JSON of a settings file every node reads with reload on
    /// change (see <see cref="ChangeSettingsAsync"/>). <paramref name="simultaneous"/> starts every node at once instead,
    /// on the empty store. <paramref name="dashboard"/> are further command-line arguments of the nodes that map the
    /// dashboard, such as its Scenario:Dashboard settings, and <paramref name="dashboardEnvironment"/> further environment
    /// variables of theirs, for a setting that must not show on a command line, such as a password hash.
    /// </summary>
    public static async Task<ScenarioCluster> StartAsync(
        DemoApps apps,
        ScenarioStore store,
        string test,
        string? settings = null,
        bool simultaneous = false,
        IReadOnlyList<string>? dashboard = null,
        IReadOnlyDictionary<string, string>? dashboardEnvironment = null)
    {
        AcceptanceRun.RequireEnabled();
        var clock = Stopwatch.StartNew();
        // Another Redis image's records go beside the default image's, which keep their names.
        var suffix = store == ScenarioStore.Redis && UpgradeStore.RedisImageSuffix is { } image ? "-" + image : "";
        var records = AcceptanceRun.RecordsDirectory($"{test}-{store.ToString().ToLowerInvariant()}{suffix}");
        var app = await apps.GetScenariosAsync();
        string? settingsFile = null;
        if (settings is not null)
        {
            settingsFile = Path.Combine(records, "settings.json");
            await File.WriteAllTextAsync(settingsFile, settings, AcceptanceRun.Ct);
        }

        // Nothing that can fail runs between the server's start and the try that removes it.
        var server = store switch
        {
            ScenarioStore.InMemory => UpgradeStore.InMemory(),
            ScenarioStore.Postgres => await UpgradeStore.StartPostgresAsync(),
            ScenarioStore.SqlServer => await UpgradeStore.StartSqlServerAsync(),
            ScenarioStore.Sqlite => await UpgradeStore.StartSqliteAsync(records),
            ScenarioStore.Redis => await UpgradeStore.StartRedisAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(store), store, null),
        };

        var cluster = new ScenarioCluster(store, app, server, records, settingsFile, dashboard ?? [], dashboardEnvironment ?? new Dictionary<string, string>(), clock);
        try
        {
            await cluster.StartNodesAsync(apps.Version, test, simultaneous);
            return cluster;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    /// <summary>Whether <see cref="StopStoreAsync"/> can make the store unreachable: not the in-memory store.</summary>
    public bool CanStopStore => _store.CanStop;

    /// <summary>Makes the store unreachable until <see cref="StartStoreAgainAsync"/> (see <see cref="UpgradeStore.StopAsync"/>).</summary>
    public Task StopStoreAsync() => _store.StopAsync();

    public Task StartStoreAgainAsync() => _store.StartAgainAsync();

    /// <summary>The store's server, for what a test does to it directly, such as a Redis FLUSHALL.</summary>
    public UpgradeStore Server => _store;

    /// <summary>Starts one more node of the app on the store, and waits until its Bellhop node runs.</summary>
    public Task<NodeProcess> StartNodeAsync(string name, ScenarioRoles roles, params string[] arguments) => StartAsync(name, roles, arguments, environment: null);

    /// <summary>Starts one more node of the app on the store, and waits only until its host has started.</summary>
    public Task<NodeProcess> LaunchNodeAsync(string name, ScenarioRoles roles, params string[] arguments) => LaunchAsync(name, roles, ready: true, arguments, environment: null);

    /// <summary>Starts one more node of the app on the store and returns at once, for a node whose start is expected to fail.</summary>
    public Task<NodeProcess> SpawnNodeAsync(string name, ScenarioRoles roles, params string[] arguments) => LaunchAsync(name, roles, ready: false, arguments, environment: null);

    /// <summary>The node of that name, started or killed.</summary>
    public NodeProcess Node(string name) => _nodes.Single(n => n.Name == name);

    /// <summary>A client of the dashboard at <paramref name="path"/> on <see cref="Client"/>, signed in with the bearer token, when given.</summary>
    public HttpClient DashboardClient(string? token, string path = "jobs")
    {
        var http = new HttpClient { BaseAddress = new Uri(Client.BaseAddress, $"/{path}/") };
        if (token is not null)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return http;
    }

    /// <summary>A browser context of the test's own that signs every request in with the bearer token, the Admins' by default.</summary>
    public Task<IBrowserContext> NewBrowserContextAsync(BrowserFixture browser, BrowserNewContextOptions? options = null, string? token = null)
    {
        options ??= new BrowserNewContextOptions();
        options.ExtraHTTPHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token ?? AdminToken}" };
        return browser.NewContextAsync(options);
    }

    private async Task<NodeProcess> StartAsync(string name, ScenarioRoles roles, string[] arguments, IReadOnlyDictionary<string, string>? environment)
    {
        var node = await LaunchAsync(name, roles, ready: true, arguments, environment);
        await node.WaitForEventAsync(1004, "logs that its Bellhop node runs");
        return node;
    }

    private async Task<NodeProcess> LaunchAsync(string name, ScenarioRoles roles, bool ready, string[] arguments, IReadOnlyDictionary<string, string>? environment)
    {
        var variables = new Dictionary<string, string>
        {
            ["Scenario__Store"] = _store.Kind,
            ["Scenario__AdminToken"] = AdminToken,
            ["Scenario__OperatorToken"] = OperatorToken,
            ["Scenario__ViewerToken"] = ViewerToken,
            ["Logging__LogLevel__Bellhop"] = "Debug",
        };
        if (_store.ConnectionString.Length > 0)
        {
            variables["ConnectionStrings__Bellhop"] = _store.ConnectionString;
        }

        foreach (var (key, value) in environment ?? new Dictionary<string, string>())
        {
            variables[key] = value;
        }

        string[] settings = _settings is null ? [] : [$"--Scenario:Settings={_settings}"];
        var node = await NodeProcess.StartAsync(
            _app,
            name,
            Records,
            variables,
            [
                "--urls", "http://127.0.0.1:0",
                $"--Scenario:Worker={roles.HasFlag(ScenarioRoles.Worker)}",
                $"--Scenario:Dashboard={roles.HasFlag(ScenarioRoles.Dashboard)}",
                $"--Scenario:Alerts={roles.HasFlag(ScenarioRoles.Alerts)}",
                .. _options,
                .. settings,
                .. arguments,
            ],
            ready);
        // Nodes start concurrently.
        lock (_nodes)
        {
            _nodes.Add(node);
        }

        return node;
    }

    /// <summary>Replaces the settings file every node reads with reload on change.</summary>
    public Task ChangeSettingsAsync(string settings) =>
        File.WriteAllTextAsync(_settings ?? throw new InvalidOperationException("The cluster was started without a settings file."), settings, AcceptanceRun.Ct);

    /// <summary>Every handler run the worker nodes logged so far, with the node that ran it.</summary>
    public IReadOnlyList<(string Node, string Job, int Attempt, string Tag)> Runs() =>
        [.. _nodes.SelectMany(n => n.ScenarioRuns().Select(r => (n.Name, r.Job, r.Attempt, r.Tag)))];

    /// <summary>The runs of the job the nodes logged, as "node attempt n", for the record.</summary>
    public string RunsOf(string job) => string.Join(", ", Runs().Where(r => r.Job == job).Select(r => $"{r.Node} attempt {r.Attempt}"));

    /// <summary>The node that logged the job's run with that attempt, once one has.</summary>
    public async Task<NodeProcess> RunOfAsync(string job, int attempt = 1, TimeSpan? timeout = null) =>
        Node((await Poll.UntilAsync(
            () => Task.FromResult(Runs().FirstOrDefault(r => r.Job == job && r.Attempt == attempt)),
            r => r.Node is not null,
            $"a node runs attempt {attempt} of job {job}",
            timeout)).Node);

    /// <summary>Every line of the Bellhop events every node logged so far, with the node that logged it.</summary>
    public List<(string Node, LogLine Line)> Logged(params int[] eventIds) =>
        [.. _nodes.SelectMany(n => n.Logs.Where(l => l.IsBellhop && eventIds.Contains(l.EventId)).Select(l => (n.Name, l)))];

    /// <summary>Waits until any node logged a line that <paramref name="match"/> accepts, and returns the first.</summary>
    public Task<(string Node, LogLine Line)> WaitForLogAsync(Func<LogLine, bool> match, string what, TimeSpan? timeout = null) =>
        Poll.UntilAsync(
            () => Task.FromResult(_nodes.SelectMany(n => n.Logs.Where(match).Select(l => (n.Name, Line: l))).FirstOrDefault()),
            found => found.Line is not null,
            what,
            timeout);

    /// <summary>Waits until any node logged the Bellhop event, one that <paramref name="match"/> accepts, and returns the first.</summary>
    public Task<(string Node, LogLine Line)> WaitForEventAsync(int eventId, string what, Func<LogLine, bool>? match = null, TimeSpan? timeout = null) =>
        WaitForLogAsync(l => l.IsBellhop && l.EventId == eventId && (match?.Invoke(l) ?? true), what, timeout);

    /// <summary>The Bellhop events every node logged about the job, as "node: id id ...", for the record.</summary>
    public string EventsOf(string job) => string.Join(
        ", ",
        _nodes.Select(n => (n.Name, Ids: n.Logs.Where(l => l.IsBellhop && l.State.TryGetValue("JobId", out var id) && id == job).Select(l => l.EventId).ToList()))
            .Where(n => n.Ids.Count > 0)
            .Select(n => $"{n.Name}: {string.Join(' ', n.Ids)}"));

    /// <summary>Fails the test if any node wrote the store's password or one of the cluster's bearer tokens.</summary>
    public void ShouldNotHaveLeakedSecrets()
    {
        foreach (var node in _nodes)
        {
            if (_store.Password is { } password)
            {
                node.ShouldNeverHaveWritten(password, $"{node.Name} must never write its connection string's password");
            }

            node.ShouldNeverHaveWritten(AdminToken, $"{node.Name} must never write the admin token it was given");
            node.ShouldNeverHaveWritten(OperatorToken, $"{node.Name} must never write the operator token it was given");
            node.ShouldNeverHaveWritten(ViewerToken, $"{node.Name} must never write the viewer token it was given");
        }
    }

    /// <summary>
    /// Kills what still runs, ends the record, and removes the store's container even when the test was cancelled. A node
    /// that could not be killed is reported once every other node is killed and the container removed, as it may still
    /// run and hold its records' files.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        var unkilled = new List<Exception>();
        try
        {
            foreach (var node in _nodes)
            {
                try
                {
                    await node.DisposeAsync();
                }
                catch (Exception exception) when (exception is Win32Exception or NotSupportedException)
                {
                    unkilled.Add(new InvalidOperationException($"The node {node.Name} could not be killed: {exception.Message}", exception));
                }
            }

            _record?.End(_clock.Elapsed);
        }
        finally
        {
            await _store.DisposeAsync();
        }

        if (unkilled.Count > 0)
        {
            throw new AggregateException("Some of the cluster's nodes could not be killed and may still run.", unkilled);
        }
    }

    private async Task StartNodesAsync(string version, string test, bool simultaneous)
    {
        var topology = IsClustered ? _clustered : _oneNode;
        NodeProcess[] nodes;
        if (simultaneous)
        {
            nodes = await Task.WhenAll(topology.Select(n => StartInTopologyAsync(n.Name, n.Roles)));
        }
        else
        {
            var first = await StartInTopologyAsync(topology[0].Name, topology[0].Roles);
            nodes = [first, .. await Task.WhenAll(topology.Skip(1).Select(n => StartInTopologyAsync(n.Name, n.Roles)))];
        }

        Workers = [.. nodes.Where((_, i) => topology[i].Roles.HasFlag(ScenarioRoles.Worker))];
        Client = nodes[Array.FindIndex(topology, n => n.Roles.HasFlag(ScenarioRoles.Dashboard))];
        Reader = nodes[Array.FindIndex(topology, n => n.Roles.HasFlag(ScenarioRoles.Alerts))];

        var serverVersion = await Client.AskForAsync("server-version", "version ");
        _record = RunRecord.Start(
            Records,
            $"{test} on {Store}",
            [
                $"Store: {Store} ({_store.Description}); server: {serverVersion}",
                $"Bellhop: {version}, the packed packages; {_leaseOption}",
                $"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), {RuntimeInformation.FrameworkDescription}",
                .. nodes.Select((n, i) => $"Node {n.Name} ({topology[i].Roles}): {n.Logs.First(l => l.IsBellhop && l.EventId == 1004).Message.ReplaceLineEndings(" ")}"),
                $"Nodes running {_clock.Elapsed.TotalSeconds:0} s after the test started",
            ]);
    }

    private Task<NodeProcess> StartInTopologyAsync(string name, ScenarioRoles roles) =>
        roles.HasFlag(ScenarioRoles.Dashboard) ? StartAsync(name, roles, [.. _dashboard], _dashboardEnvironment) : StartAsync(name, roles, [], environment: null);
}
