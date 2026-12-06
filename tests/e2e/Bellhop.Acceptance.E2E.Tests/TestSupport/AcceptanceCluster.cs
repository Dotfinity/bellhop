using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Bellhop.Dashboard.Tests.Browser;
using Microsoft.Playwright;
using Npgsql;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// One test's PostgreSQL server, with an empty database, and the app processes the test starts on it. Each process's
/// output, and at the end the jobs with their transitions, are kept in artifacts/acceptance/&lt;test&gt;/. Disposing it
/// kills what still runs and removes the container.
/// </summary>
internal sealed class AcceptanceCluster : IAsyncDisposable
{
    private const string _database = "acceptance";

    private readonly DemoApps _apps;
    private readonly List<NodeProcess> _processes = [];

    private AcceptanceCluster(DemoApps apps, ClockedPostgres postgres, string connectionString, string records)
    {
        _apps = apps;
        Postgres = postgres;
        ConnectionString = connectionString;
        Records = records;
        Rows = new StoreRows(connectionString);
    }

    public ClockedPostgres Postgres { get; }

    public string ConnectionString { get; }

    public string Records { get; }

    public StoreRows Rows { get; }

    /// <summary>The bearer token the web apps sign their Admins in with: random for each cluster.</summary>
    public string AdminToken { get; } = RandomNumberGenerator.GetHexString(32, lowercase: true);

    public static async Task<AcceptanceCluster> StartAsync(DemoApps apps, string test)
    {
        AcceptanceRun.RequireEnabled();
        var records = AcceptanceRun.RecordsDirectory(test);
        var postgres = await ClockedPostgres.StartAsync();
        try
        {
            var connectionString = await postgres.CreateDatabaseAsync(_database);
            return new AcceptanceCluster(apps, postgres, connectionString, records);
        }
        catch
        {
            await postgres.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Starts a getting-started web app, in Production, listening on a free loopback port, and waits until its node
    /// runs unless <paramref name="running"/> is false.
    /// </summary>
    public async Task<NodeProcess> StartWebAsync(string app = DemoApps.Web, string name = "web", bool running = true)
    {
        var node = await StartAsync(
            app,
            name,
            new Dictionary<string, string> { ["ConnectionStrings__Default"] = ConnectionString, ["Acceptance__AdminToken"] = AdminToken },
            ["--urls", "http://127.0.0.1:0"]);
        if (running)
        {
            await node.WaitForEventAsync(1004, "logs that its node runs");
        }

        return node;
    }

    /// <summary>
    /// Starts the project made from the getting-started page in <paramref name="environment"/>, listening on a free
    /// loopback port, and waits until its node runs. In Development it reads the connection string from user secrets,
    /// set with the page's own command, as <c>dotnet run</c> would; elsewhere from the environment.
    /// </summary>
    public async Task<NodeProcess> StartFromPageAsync(string environment, string name = "web")
    {
        var app = await _apps.GetFromPageAsync();
        var variables = new Dictionary<string, string> { ["ASPNETCORE_ENVIRONMENT"] = environment, ["APPDATA"] = app.Environment["APPDATA"] };
        if (environment == "Development")
        {
            await _apps.SetPageConnectionStringAsync(ConnectionString);
        }
        else
        {
            variables["ConnectionStrings__Default"] = ConnectionString;
        }

        var node = await NodeProcess.StartAsync(app, name, Records, variables, ["--urls", "http://127.0.0.1:0"]);
        _processes.Add(node);
        await node.WaitForEventAsync(1004, "logs that its node runs");
        return node;
    }

    /// <summary>Starts a worker service or console app, and waits for its ready line unless <paramref name="ready"/> is false.</summary>
    public Task<NodeProcess> StartNodeAsync(string app, string name, IEnumerable<string>? arguments = null, bool ready = true) =>
        StartAsync(app, name, new Dictionary<string, string> { ["ConnectionStrings__Bellhop"] = ConnectionString }, arguments, ready);

    /// <summary>
    /// Starts a worker service or console app built elsewhere, such as against another build's packages, on the
    /// cluster's database or on <paramref name="connectionString"/>'s, and waits for its ready line unless
    /// <paramref name="ready"/> is false.
    /// </summary>
    public Task<NodeProcess> StartNodeAsync(BuiltApp app, string name, IEnumerable<string>? arguments = null, string? connectionString = null, bool ready = true) =>
        StartAsync(app, name, new Dictionary<string, string> { ["ConnectionStrings__Bellhop"] = connectionString ?? ConnectionString }, arguments, ready);

    /// <summary>A client for a web app's endpoints that carries the Admins' bearer token.</summary>
    public HttpClient AdminClient(NodeProcess web)
    {
        var client = new HttpClient { BaseAddress = web.BaseAddress, Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AdminToken);
        return client;
    }

    /// <summary>A browser context that signs in as an Admin: the bearer token goes with every request its pages make.</summary>
    public Task<IBrowserContext> NewBrowserContextAsync(BrowserFixture browser, BrowserNewContextOptions? options = null)
    {
        options ??= new BrowserNewContextOptions();
        options.ExtraHTTPHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {AdminToken}" };
        return browser.NewContextAsync(options);
    }

    /// <summary>Fails the test if any process of the cluster wrote the database password, or the run's admin token.</summary>
    public void ShouldNotHaveLeakedSecrets()
    {
        foreach (var process in _processes)
        {
            process.ShouldNeverHaveWritten(Postgres.Password, $"{process.Name} must never write its connection string's password");
            process.ShouldNeverHaveWritten(AdminToken, $"{process.Name} must never write the bearer token it was sent");
        }
    }

    /// <summary>Kills what still runs, records the store, and removes the container even when the test was cancelled.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var process in _processes)
            {
                await process.DisposeAsync();
            }

            await RecordStoreAsync();
        }
        finally
        {
            await Postgres.DisposeAsync();
        }
    }

    private async Task<NodeProcess> StartAsync(string app, string name, IReadOnlyDictionary<string, string> environment, IEnumerable<string>? arguments, bool ready = true) =>
        await StartAsync(await _apps.GetAsync(app), name, environment, arguments, ready);

    private async Task<NodeProcess> StartAsync(BuiltApp app, string name, IReadOnlyDictionary<string, string> environment, IEnumerable<string>? arguments, bool ready)
    {
        var node = await NodeProcess.StartAsync(app, name, Records, environment, arguments, ready);
        _processes.Add(node);
        return node;
    }

    // The record of what the run stored; a store that is down by now is noted in the record instead.
    private async Task RecordStoreAsync()
    {
        var text = new StringBuilder();
        try
        {
            foreach (var job in await Rows.JobsAsync())
            {
                text.AppendLine(job.ToString());
                foreach (var transition in await Rows.TransitionsAsync(job.Id))
                {
                    text.Append("    ").AppendLine(transition.ToString());
                }
            }

            foreach (var node in await Rows.NodesAsync())
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"node {node.Node}, jobs [{string.Join(", ", node.Names)}], last heartbeat {node.LastHeartbeatAt:O}");
            }
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException or IOException)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"The store could not be read at the end of the test: {exception.GetType().Name}.");
        }

        await File.WriteAllTextAsync(Path.Combine(Records, "store.txt"), text.ToString(), CancellationToken.None);
    }
}
