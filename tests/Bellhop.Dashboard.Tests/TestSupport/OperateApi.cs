using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// The dashboard's recurring, dead letters and queues API as a client reads and operates it, on a web application
/// whose node registers only the client, over the store of <see cref="Jobs"/>. The dashboard is mapped twice on the one
/// node: at <see cref="Path"/> with a view and an operate policy, and at <see cref="ReadOnlyPath"/> the same and
/// ReadOnly(). A check that needs scheduled triggers or claims starts a worker node of its own on the same store.
/// Every response body is scanned for the canary secrets. The PostgreSQL tests share it.
/// </summary>
internal abstract class OperateApi(QueryStore jobs, HttpClient client) : IAsyncDisposable
{
    public const string Path = "/jobs";
    public const string ReadOnlyPath = "/read-only";

    /// <summary>Passes the operate policy, and so has operate permission.</summary>
    public static readonly Principal Operator = new("olga", "operate");

    /// <summary>Passes only the view policy.</summary>
    public static readonly Principal Viewer = new("vic", "view");

    private readonly List<JobNode> _workers = [];

    /// <summary>Creates jobs in any state in the store the dashboard reads.</summary>
    public QueryStore Jobs => jobs;

    public IJobStore Store => jobs.Store;

    /// <summary>The dashboard node's manager, for the recurring jobs a check sets up as an application would.</summary>
    public abstract IRecurringJobManager Manager { get; }

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Maps both dashboards, as each store's host does.</summary>
    public static BellhopDashboardConventionBuilder Map(WebApplication app)
    {
        app.MapBellhopDashboard(Path).RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy);
        return app.MapBellhopDashboard(ReadOnlyPath).RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy).ReadOnly();
    }

    /// <summary>
    /// Starts a worker node of its own on the store, its fake clock at the store's time, stopped with this API.
    /// <paramref name="claims"/> false runs its duties, scheduled triggers included, but claims no job.
    /// </summary>
    /// <param name="queues">The queues the worker drains when it claims; the default queue when null.</param>
    public async Task<JobNode> StartWorkerAsync(bool claims, IReadOnlyList<string>? queues = null)
    {
        Action<BellhopBuilder>? configure = queues is null ? null : b => b.Services.Configure<BellhopWorkerOptions>(o => o.Queues = queues);
        var worker = await JobNode.StartAsync(Store, worker: true, claims: claims, configure: configure, clock: await Store.GetUtcNowAsync(Ct));
        _workers.Add(worker);
        return worker;
    }

    /// <summary>Lets the store's clock move on, so what is written next is written later than what was written before.</summary>
    public abstract Task TickAsync();

    /// <summary><c>POST {path}/api/{relative}</c> with the JSON <paramref name="body"/>, read whole.</summary>
    public async Task<(HttpStatusCode Status, string? MediaType, string Body)> PostAsync(
        string relative, string body, Principal? principal = null, string path = Path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{path}/api/{relative}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        (principal ?? Operator).Apply(request);
        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        SecretScan.Scan(text, $"The dashboard's response to POST {relative}");
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, text);
    }

    /// <summary>The JSON an action answers with 200, for the operator.</summary>
    public async Task<JsonElement> ActAsync(string relative, string body)
    {
        var (status, mediaType, text) = await PostAsync(relative, body);
        status.Should().Be(HttpStatusCode.OK, "POST {0} {1} answered {2}", relative, body, text);
        mediaType.Should().Be("application/json", relative);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>The <c>changed</c> of an action that answers whether it changed anything.</summary>
    public async Task<bool> ChangedAsync(string relative, string body) => (await ActAsync(relative, body)).GetProperty("changed").GetBoolean();

    /// <summary>The detail of the problem an action answers with <paramref name="status"/>.</summary>
    public async Task<string> RefusedAsync(string relative, string body, HttpStatusCode status, Principal? principal = null, string path = Path)
    {
        var (answered, mediaType, text) = await PostAsync(relative, body, principal, path);
        answered.Should().Be(status, "POST {0}{1} {2} answered {3}", path, relative, body, text);
        mediaType.Should().Be("application/problem+json", relative);
        using var document = JsonDocument.Parse(text);
        document.RootElement.GetProperty("status").GetInt32().Should().Be((int)status);
        return document.RootElement.GetProperty("detail").GetString()!;
    }

    /// <summary>The JSON a read answers with 200, for the viewer.</summary>
    public async Task<JsonElement> ReadAsync(string relative)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Path}/api/{relative}");
        Viewer.Apply(request);
        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        SecretScan.Scan(text, $"The dashboard's response to GET {relative}");
        response.StatusCode.Should().Be(HttpStatusCode.OK, "GET {0} answered {1}", relative, text);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    /// <summary>Each job of <c>GET /api/recurring</c> by its name, in the order listed.</summary>
    public async Task<List<(string Name, JsonElement Job)>> RecurringListAsync() =>
        [.. (await ReadAsync("recurring")).GetProperty("jobs").EnumerateArray().Select(j => (j.GetProperty("name").GetString()!, j))];

    /// <summary>The job of <c>GET /api/recurring</c> with the name.</summary>
    public async Task<JsonElement> RecurringAsync(string name) =>
        (await RecurringListAsync()).Should().ContainSingle(j => j.Name == name, "the list shows {0} once", name).Subject.Job;

    /// <summary>Each queue of <c>GET /api/queues</c> by its name, in the order listed.</summary>
    public async Task<List<(string Name, JsonElement Queue)>> QueuesAsync() =>
        [.. (await ReadAsync("queues")).GetProperty("queues").EnumerateArray().Select(q => (q.GetProperty("name").GetString()!, q))];

    public async ValueTask DisposeAsync()
    {
        foreach (var worker in _workers)
        {
            await worker.DisposeAsync();
        }

        await DisposeHostAsync();
    }

    protected abstract ValueTask DisposeHostAsync();
}
