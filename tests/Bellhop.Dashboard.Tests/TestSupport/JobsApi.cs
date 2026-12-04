using System.Net;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// The dashboard's jobs list and job detail as a client of its JSON API reads them, from a web application whose node
/// uses the store of <see cref="Jobs"/>, which the checks of <see cref="JobsApiChecks"/> write their jobs into. Every
/// response body is scanned for the canary secrets. The PostgreSQL tests share it.
/// </summary>
internal abstract class JobsApi(QueryStore jobs, HttpClient client, string path) : IAsyncDisposable
{
    /// <summary>The list's page size when the request gives no limit.</summary>
    public const int DefaultLimit = 50;

    /// <summary>Creates jobs in any state, as created at any time, in the store the dashboard reads.</summary>
    public QueryStore Jobs => jobs;

    public IJobStore Store => jobs.Store;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Makes the lease of the claimed job <paramref name="id"/> expire, by the store's clock.</summary>
    public abstract Task ExpireLeaseAsync(JobId id);

    public abstract ValueTask DisposeAsync();

    /// <summary><c>GET {path}/api/{relative}</c>, read whole.</summary>
    public async Task<(HttpStatusCode Status, string? MediaType, string Body)> GetAsync(string relative)
    {
        using var response = await client.GetAsync($"{path}/api/{relative}", Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        SecretScan.Scan(body, $"The dashboard's response to GET {relative}");
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, body);
    }

    /// <summary>Opens the stream of <paramref name="id"/>'s live updates, its headers only read, and checks it is one.</summary>
    public async Task<EventStream> OpenJobStreamAsync(JobId id)
    {
        var relative = JobEventsPath(id);
        var response = await client.GetAsync($"{path}/api/{relative}", HttpCompletionOption.ResponseHeadersRead, Ct);
        return await EventStream.FromAsync(response, relative);
    }

    /// <summary>The path of a job's stream under the API, as <c>jobs/{id}/events</c>.</summary>
    public static string JobEventsPath(JobId id) => $"jobs/{Uri.EscapeDataString(id.Value)}/events";

    /// <summary>The JSON a request answers with 200.</summary>
    public async Task<JsonElement> ReadAsync(string relative)
    {
        var (status, mediaType, body) = await GetAsync(relative);
        status.Should().Be(HttpStatusCode.OK, "GET {0} answered {1}", relative, body);
        mediaType.Should().Be("application/json", relative);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    /// <summary>One page of the jobs list, for a query string without its '?'.</summary>
    public Task<JsonElement> ListAsync(string query = "") => ReadAsync(query.Length == 0 ? "jobs" : "jobs?" + query);

    /// <summary>
    /// The ids of every page of the list, each requested after the cursor the page before gave, until a page gives
    /// none. Each page is checked: it holds at most its limit, a page that says another follows is full and gives its
    /// last id as the cursor, and the page after it is not empty.
    /// </summary>
    public async Task<List<string>> ListAllAsync(string query, int? limit = null)
    {
        var size = limit ?? DefaultLimit;
        var ids = new List<string>();
        string? after = null;
        for (var pages = 1; ; pages++)
        {
            pages.Should().BeLessThan(1000, "the pages of {0} end", query);
            var parts = new[] { query, limit is { } l ? $"limit={l}" : "", after is null ? "" : $"after={after}" };
            var page = await ListAsync(string.Join("&", parts.Where(p => p.Length > 0)));
            var shown = Ids(page);
            shown.Count.Should().BeLessThanOrEqualTo(size, "a page of {0} holds at most its limit", query);
            if (after is not null)
            {
                shown.Should().NotBeEmpty("the page before said another follows ({0})", query);
            }

            ids.AddRange(shown);
            var next = page.GetProperty("next");
            if (next.ValueKind == JsonValueKind.Null)
            {
                break;
            }

            shown.Should().HaveCount(size, "a page that says another follows is full ({0})", query);
            next.GetString().Should().Be(shown[^1], "the next page starts after the last job shown ({0})", query);
            after = next.GetString();
        }

        ids.Should().OnlyHaveUniqueItems("each job is listed once ({0})", query);
        return ids;
    }

    /// <summary>The detail of a job that is stored.</summary>
    public Task<JsonElement> DetailAsync(JobId id) => ReadAsync("jobs/" + Uri.EscapeDataString(id.Value));

    /// <summary>The detail of a problem the request answers with <paramref name="status"/>, as problem+json.</summary>
    public async Task<string> ProblemAsync(string relative, HttpStatusCode status)
    {
        var (answered, mediaType, body) = await GetAsync(relative);
        answered.Should().Be(status, "GET {0} answered {1}", relative, body);
        mediaType.Should().Be("application/problem+json", relative);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("status").GetInt32().Should().Be((int)status, relative);
        return document.RootElement.GetProperty("detail").GetString()!;
    }

    /// <summary>The ids of a page's jobs, in the order listed.</summary>
    public static List<string> Ids(JsonElement page) =>
        [.. page.GetProperty("jobs").EnumerateArray().Select(j => j.GetProperty("id").GetString()!)];
}
