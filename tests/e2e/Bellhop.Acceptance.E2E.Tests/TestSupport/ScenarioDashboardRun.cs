using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Tests.Browser;
using Bellhop.Jobs;
using Microsoft.Playwright;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// A scenario cluster to watch on the full dashboard, which its dashboard node maps at /jobs with roles (Admins and Operators
/// operate, Viewers view) and API keys, and at /basic with basic authentication and API keys, for the users
/// <see cref="Operator"/> (operate) and <see cref="Viewer"/> (view). The run has a succeeded job, a tagged job with a
/// continuation, a job with a captured log and progress, a dead-lettered job, a job waiting in <see cref="WaitingQueue"/>,
/// which no worker serves, a rate limit on <see cref="RateKey"/>, and occurrences of the code-defined recurring job
/// <see cref="Recurring"/>, which is then paused so the pages hold still while a check walks them.
/// </summary>
internal sealed class ScenarioDashboardRun : IAsyncDisposable
{
    public const string WaitingQueue = "reports";

    public const string Recurring = "scenario-tick";

    public const string RateKey = "scenario-rate";

    /// <summary>The basic-auth user with operate permission.</summary>
    public const string Operator = "olga";

    /// <summary>The basic-auth user with view permission only.</summary>
    public const string Viewer = "vic";

    /// <summary>The header a script sends its API key in.</summary>
    public const string ApiKeyHeader = "Bellhop-Api-Key";

    private ScenarioDashboardRun(ScenarioCluster cluster, string password)
    {
        Cluster = cluster;
        Password = password;
    }

    public ScenarioCluster Cluster { get; }

    /// <summary>The basic-auth users' password: random for each run.</summary>
    public string Password { get; }

    public string Succeeded { get; private set; } = "";

    /// <summary>A job tagged order:t1, which enqueued a child, and whose continuation is <see cref="Continuation"/>.</summary>
    public string Tagged { get; private set; } = "";

    public string Continuation { get; private set; } = "";

    /// <summary>A job that captured log lines and reported its progress.</summary>
    public string Reported { get; private set; } = "";

    public string DeadLettered { get; private set; } = "";

    /// <summary>A job that stays Enqueued in <see cref="WaitingQueue"/>.</summary>
    public string Waiting { get; private set; } = "";

    public Uri Dashboard => new(Cluster.Client.BaseAddress, "jobs/");

    public Uri BasicDashboard => new(Cluster.Client.BaseAddress, "basic/");

    public static async Task<ScenarioDashboardRun> StartAsync(DemoApps apps, ScenarioStore store, string test)
    {
        var password = RandomNumberGenerator.GetHexString(24, lowercase: true);
        // The users go in the environment, as the connection string does: a password hash on a command line is
        // readable by every process of the machine.
        const string Users = "Bellhop__Dashboard__BasicAuth__Users";
        var cluster = await ScenarioCluster.StartAsync(
            apps,
            store,
            test,
            dashboard: ["--Scenario:Dashboard:Access=Roles", "--Scenario:Dashboard:ApiKeys=true", "--Scenario:Dashboard:BasicAuth=true"],
            dashboardEnvironment: new Dictionary<string, string>
            {
                [$"{Users}__0__Name"] = Operator,
                [$"{Users}__0__PasswordHash"] = Hash(password),
                [$"{Users}__0__Permission"] = "Operate",
                [$"{Users}__1__Name"] = Viewer,
                [$"{Users}__1__PasswordHash"] = Hash(password),
                [$"{Users}__1__Permission"] = "View",
            });
        var run = new ScenarioDashboardRun(cluster, password);
        try
        {
            await run.SeedAsync();
            return run;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc cref="ScenarioCluster.NewBrowserContextAsync"/>
    public Task<IBrowserContext> NewContextAsync(BrowserFixture browser, BrowserNewContextOptions? options = null, string? token = null) =>
        Cluster.NewBrowserContextAsync(browser, options, token);

    /// <summary>The pages every dashboard-wide check covers: each page the navigation links to, two jobs' pages and the recurring job's.</summary>
    public Task<IReadOnlyList<string>> PagesAsync(IBrowserContext context) =>
        DashboardBrowser.PagesAsync(context, Dashboard, $"jobs/{Reported}", $"jobs/{Tagged}", $"recurring/{Recurring}");

    /// <summary>Has a worker dead-letter one more job, and returns its id.</summary>
    public async Task<string> DeadLetterAsync()
    {
        var job = await Cluster.Client.CreateJobAsync($"doom dead-{Guid.NewGuid():N}");
        (await Cluster.Client.UntilFinishedAsync(job)).State.Should().Be(JobState.DeadLettered);
        return job;
    }

    /// <summary>A request to the dashboard's JSON API, with the API key in its header when one is given.</summary>
    public static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient dashboard, HttpMethod method, string path, object? body = null, string? apiKey = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (apiKey is not null)
        {
            request.Headers.Add(ApiKeyHeader, apiKey);
        }

        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        using var response = await dashboard.SendAsync(request, AcceptanceRun.Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(AcceptanceRun.Ct));
    }

    /// <summary>A client of the basic-auth dashboard, signed in as <paramref name="user"/> with <paramref name="password"/>, or nobody.</summary>
    public HttpClient BasicClient(string? user, string? password = null)
    {
        var http = Cluster.DashboardClient(token: null, path: "basic");
        if (user is not null)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password ?? Password}")));
        }

        return http;
    }

    public ValueTask DisposeAsync() => Cluster.DisposeAsync();

    // As DashboardPasswordHash.Create writes it: PBKDF2-HMAC-SHA256, 600,000 iterations, a 16-byte salt and the 32 derived
    // bytes, both in standard Base64 without padding.
    private static string Hash(string password)
    {
        const int Iterations = 600_000;
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"$pbkdf2-sha256$i={Iterations}${Convert.ToBase64String(salt).TrimEnd('=')}${Convert.ToBase64String(hash).TrimEnd('=')}";
    }

    private async Task SeedAsync()
    {
        var client = Cluster.Client;
        await Poll.UntilAsync(
            () => client.GetOccurrencesAsync(Recurring),
            rows => rows.Any(o => o.JobId is not null),
            $"the recurring job {Recurring} has started an occurrence");
        using (var admin = Cluster.DashboardClient(Cluster.AdminToken))
        {
            var (status, body) = await SendAsync(admin, HttpMethod.Post, "api/recurring/pause", new { name = Recurring });
            status.Should().Be(HttpStatusCode.OK, "an Admin pauses {0}: {1}", Recurring, body);
        }

        Succeeded = await client.CreateJobAsync("enqueue seen");
        Tagged = (await client.AskForAsync("enqueue-tagged t1", "created ")).Split(' ')[0];
        Reported = await client.CreateJobAsync("enqueue-reporter r1");
        DeadLettered = await client.CreateJobAsync("doom d1");
        foreach (var (job, state) in new[] { (Succeeded, JobState.Succeeded), (Tagged, JobState.Succeeded), (Reported, JobState.Succeeded), (DeadLettered, JobState.DeadLettered) })
        {
            (await client.UntilFinishedAsync(job)).State.Should().Be(state, "job {0} of the run has finished", job);
        }

        Continuation = await client.CreateJobAsync($"continue {Tagged} OnSuccess after-t1");
        (await client.UntilFinishedAsync(Continuation)).State.Should().Be(JobState.Succeeded);
        Waiting = await client.CreateJobAsync($"hold {WaitingQueue} waiting");
        (await client.AskAsync($"rate-limit {RateKey} 100 60")).Should().StartWith("set ");
    }
}
