using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The queues, recurring jobs and API keys lists of the JSON API over the in-memory store: each answers one page of at
/// most its page size, and walking <c>next</c> from the first page lists every record once, in name order. A malformed
/// <c>after</c> is refused.
/// </summary>
public sealed class DashboardListPagingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-312")]
    public async Task TheQueuesList_IsPaged_AndWalkingNext_ListsEveryQueueOnce_WithItsDepthAndSettings()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var queues = Names("queue", DashboardQueues.PageSize + 1);

        // Half listed for an enqueued job, half for a setting alone.
        foreach (var (queue, i) in queues.Select((q, i) => (q, i)))
        {
            if (i % 2 == 0)
            {
                await app.Memory.CreateJobAsync(new NewJob("paged", "{}", queue), "test-node", Ct);
            }
            else
            {
                (await app.Memory.SetQueuePausedAsync(queue, paused: true, Ct)).Should().BeTrue();
            }
        }

        var pages = await WalkAsync(app, "/api/queues", "queues");

        pages.Select(p => p.Count).Should().Equal(DashboardQueues.PageSize, 1);
        var listed = pages.SelectMany(p => p).ToList();
        listed.Select(q => q.GetProperty("name").GetString()).Should().Equal(queues);
        listed[0].GetProperty("depth").GetInt64().Should().Be(1);
        listed[0].GetProperty("paused").GetBoolean().Should().BeFalse();
        listed[1].GetProperty("depth").GetInt64().Should().Be(0);
        listed[1].GetProperty("paused").GetBoolean().Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-310")]
    public async Task TheRecurringJobsList_IsPaged_AndWalkingNext_ListsEveryJobOnce_WithItsLastOutcome()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var names = Names("recurring", DashboardRecurring.PageSize + 1);
        foreach (var name in names)
        {
            (await app.Memory.AddRecurringJobAsync(OperateApiChecks.Runtime(name, "0 * * * *", OverviewApp.Start.AddHours(1)), Ct)).Should().BeTrue();
        }

        var pages = await WalkAsync(app, "/api/recurring", "jobs");

        pages.Select(p => p.Count).Should().Equal(DashboardRecurring.PageSize, 1);
        var listed = pages.SelectMany(p => p).ToList();
        listed.Select(j => j.GetProperty("name").GetString()).Should().Equal(names);
        listed.Should().OnlyContain(j => j.GetProperty("lastOutcome").ValueKind == JsonValueKind.Null, "none has run");
        listed.Should().OnlyContain(j => j.GetProperty("nextRuns").GetArrayLength() == DashboardRecurring.NextRunCount);
    }

    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-329")]
    public async Task OneRecurringJob_IsReadByItsName_PastTheListsFirstPage_AndANameNoJobHasIs404()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var names = Names("recurring", DashboardRecurring.PageSize + 1);
        foreach (var name in names)
        {
            (await app.Memory.AddRecurringJobAsync(OperateApiChecks.Runtime(name, "0 * * * *", OverviewApp.Start.AddHours(1)), Ct)).Should().BeTrue();
        }

        var reads = app.Overview.Store.RecurringReads;
        var (status, body) = await app.GetAsync($"/api/recurring/job?name={names[^1]}", ApiKeyApp.Viewer);

        status.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("name").GetString().Should().Be(names[^1]);
        document.RootElement.GetProperty("nextRuns").GetArrayLength().Should().Be(DashboardRecurring.NextRunCount);
        (app.Overview.Store.RecurringReads - reads).Should().Be(1, "the job is read by its name alone");
        (status, body) = await app.GetAsync("/api/recurring/job?name=never-stored", ApiKeyApp.Viewer);
        (status, ApiKeyApp.Detail(body)).Should().Be((HttpStatusCode.NotFound, DashboardRecurring.UnknownJob));
        (status, _) = await app.GetAsync("/api/recurring/job?name=%20lead", ApiKeyApp.Viewer);
        status.Should().Be(HttpStatusCode.BadRequest);
        (status, _) = await app.GetAsync("/api/recurring/job", ApiKeyApp.Viewer);
        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("Req", "NFR-16")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "INV-301")]
    public async Task TheApiKeysList_IsPaged_AndWalkingNext_ListsEveryKeyOfThisDashboardOnce_AndNoPageOrNextNamesAnotherDashboardsKey()
    {
        await using var app = await ApiKeyApp.StartAsync();
        var names = Names("key", DashboardApiKeys.PageSize + 1);
        var others = names.Select(name => name + "-other").ToList();

        // Each of the other dashboard's keys sorts right after one of this dashboard's.
        foreach (var (name, other) in names.Zip(others))
        {
            await app.SeedKeyAsync(name, ApiKeyScope.View);
            await app.SeedKeyAsync(other, ApiKeyScope.View, dashboard: "/other");
        }

        var nexts = new List<string>();
        var pages = await WalkAsync(app, "/api/keys", "keys", nexts);

        pages.Select(p => p.Count).Should().Equal(DashboardApiKeys.PageSize, 1);
        pages.SelectMany(p => p).Select(k => k.GetProperty("name").GetString()).Should().Equal(names);
        nexts.Should().Equal([names[DashboardApiKeys.PageSize - 1]], "a page's next is its last key, never another dashboard's");
    }

    [Theory]
    [Trait("Req", "NFR-16")]
    [InlineData("/api/queues", "after=a&after=b")]
    [InlineData("/api/queues", "limit=1000")]
    [InlineData("/api/queues", "after=%20lead")]
    [InlineData("/api/recurring", "after=a%09b")]
    [InlineData("/api/recurring", "max=1000")]
    [InlineData("/api/keys", "after=Upper")]
    [InlineData("/api/keys", "count=1000")]
    public async Task AListRead_WithAQueryItDoesNotTake_Is400_NamingTheParameter_WithoutQuotingIt(string path, string query)
    {
        await using var app = await ApiKeyApp.StartAsync();

        var (status, body) = await app.GetAsync($"{path}?{query}", ApiKeyApp.Viewer);

        status.Should().Be(HttpStatusCode.BadRequest, body);
        var detail = ApiKeyApp.Detail(body);
        if (query.StartsWith("after=", StringComparison.Ordinal) && !query.Contains('&', StringComparison.Ordinal))
        {
            detail.Should().Contain("after").And.NotContain(Uri.UnescapeDataString(query["after=".Length..]));
        }
    }

    private static List<string> Names(string prefix, int count) => [.. Enumerable.Range(0, count).Select(i => $"{prefix}-{i:D3}")];

    /// <summary>Every page of a list, from the first, following each page's <c>next</c>, which names its last record.</summary>
    private static async Task<List<List<JsonElement>>> WalkAsync(ApiKeyApp app, string path, string items, List<string>? nexts = null)
    {
        var pages = new List<List<JsonElement>>();
        string? after = null;
        do
        {
            var (status, body) = await app.GetAsync(after is null ? path : $"{path}?after={Uri.EscapeDataString(after)}", ApiKeyApp.Viewer);
            status.Should().Be(HttpStatusCode.OK, body);
            using var document = JsonDocument.Parse(body);
            var page = document.RootElement.GetProperty(items).EnumerateArray().Select(e => e.Clone()).ToList();
            pages.Add(page);
            after = document.RootElement.GetProperty("next").GetString();
            if (after is not null)
            {
                nexts?.Add(after);
            }

            pages.Count.Should().BeLessThan(10, "the walk ends");
        }
        while (after is not null);

        return pages;
    }
}
