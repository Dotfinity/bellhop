using System.Diagnostics;
using System.Net;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Streaming;

/// <summary>
/// <c>GET {path}/api/events</c>, the live updates: a Server-Sent Events stream under the dashboard path that sends the
/// overview at once and again whenever it changes, on the same response, and ends with the host.
/// </summary>
public sealed class EventsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-89")]
    [Trait("Req", "REQ-315")]
    public async Task TheStream_IsTextEventStream_NotCached_UnderTheDashboardPath()
    {
        await using var app = await OverviewApp.StartAsync();

        await using var stream = await app.OpenStreamAsync();

        stream.Response.Content.Headers.ContentType!.ToString().Should().Be("text/event-stream");
        stream.Response.Headers.CacheControl!.NoStore.Should().BeTrue();
        stream.Response.RequestMessage!.RequestUri!.AbsolutePath.Should().StartWith(TestApp.Path + "/");
        (await stream.ReadAsync()).Comment.Should().Be("open", "the stream starts with a comment, so its headers and first bytes go out at once");
    }

    [Fact]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-89")]
    [Trait("Req", "NFR-41")]
    public async Task TheFirstOverviewEvent_ArrivesAtOnce_AndIsWhatGetOverviewAnswers()
    {
        await using var app = await OverviewApp.StartAsync();
        await app.InStateAsync(JobState.Enqueued);
        var reads = app.Store.JobCountReads;

        await using var stream = await app.OpenStreamAsync();
        (await stream.ReadAsync()).IsComment.Should().BeTrue();
        var first = await stream.ReadAsync();
        var get = await (await app.GetOverviewAsync()).Content.ReadAsStringAsync(Ct);

        first.Event.Should().Be("overview");
        first.Data.Should().Be(get, "the stream and the JSON API share one read within PollInterval");
        first.Data.Should().NotContain("\n", "the overview is one line of data");
        app.Store.JobCountReads.Should().Be(reads + 1);
    }

    [Fact]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "TECH-89")]
    public async Task AStateChangeInTheStore_IsSentAsANewOverviewEvent_OnTheSameOpenResponse()
    {
        await using var app = await OverviewApp.StartAsync();
        await using var stream = await app.OpenStreamAsync();
        OverviewApp.Counts(await stream.NextOverviewAsync())[JobState.Enqueued].Should().Be(0);

        var id = await app.InStateAsync(JobState.Enqueued);
        var enqueued = OverviewApp.Counts(await app.RunUntilNextOverviewAsync(stream));
        (await app.Memory.CancelJobAsync(id, "operator", Ct))!.Changed.Should().BeTrue();
        var cancelled = OverviewApp.Counts(await app.RunUntilNextOverviewAsync(stream));

        (enqueued[JobState.Enqueued], enqueued[JobState.Cancelled]).Should().Be((1L, 0L));
        (cancelled[JobState.Enqueued], cancelled[JobState.Cancelled]).Should().Be((0L, 1L));
    }

    [Fact]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "NFR-11")]
    public async Task WhileNothingChanges_NoEventIsSent_OnlyAKeepAliveCommentEvery15Seconds()
    {
        await using var app = await OverviewApp.StartAsync();
        await app.InStateAsync(JobState.Enqueued);
        await using var stream = await app.OpenStreamAsync();
        await stream.NextOverviewAsync();
        var opened = app.Clock.GetUtcNow();
        var reads = app.Store.JobCountReads;

        var next = stream.ReadAsync();
        while (!next.IsCompleted)
        {
            app.Clock.Advance(app.PollInterval);
            await Task.Delay(2, Ct);
        }

        var message = await next;
        message.Comment.Should().Be("keep-alive", "the overview did not change, so no event was sent");
        (app.Clock.GetUtcNow() - opened).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(15));
        (app.Store.JobCountReads - reads).Should().BeGreaterThan(0, "the stream checked the store again meanwhile, at least once per PollInterval");
    }

    [Fact]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-89")]
    public async Task TheStream_EndsWhenTheHostStops_WithoutHoldingUpItsShutdown()
    {
        await using var app = await OverviewApp.StartAsync();
        await using var stream = await app.OpenStreamAsync();
        await stream.NextOverviewAsync();

        var stopping = Stopwatch.StartNew();
        await app.App.App.StopAsync(Ct);
        stopping.Stop();

        (await stream.EndedAsync()).Should().BeTrue();
        stopping.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the stream ends with ApplicationStopping, not at the host's shutdown timeout");
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("vic", HttpStatusCode.Forbidden)]
    [Trait("Req", "INV-301")]
    [Trait("Req", "TECH-89")]
    public async Task ARequestWithoutViewPermission_GetsNoStream(string? user, HttpStatusCode expected)
    {
        await using var app = await OverviewApp.StartAsync(protect: d => d.RequireAuthorization(TestAuth.StaffPolicy), environment: "Production");

        using var response = await app.App.SendAsync(HttpMethod.Get, TestApp.Path + "/api/events", user is null ? null : new Principal(user));

        response.StatusCode.Should().Be(expected);
        response.Content.Headers.ContentType?.MediaType.Should().NotBe(EventStream.ContentType);
        app.Store.JobCountReads.Should().Be(0, "a refused request reads nothing");

        await using var permitted = await app.App.OpenStreamAsync(principal: new Principal("olga", TestAuth.Staff));
        await permitted.NextOverviewAsync();
    }

    [Fact]
    [Trait("Req", "TECH-89")]
    public async Task NoEndpointTheHostMaps_IsASignalRHub_AndTheDashboardReferencesNoSignalR()
    {
        await using var app = await OverviewApp.StartAsync();

        var endpoints = app.App.App.Services.GetRequiredService<EndpointDataSource>().Endpoints;

        endpoints.Should().Contain(e => e.DisplayName!.Contains("/api/events", StringComparison.Ordinal), "the live updates are mapped");
        endpoints.SelectMany(e => e.Metadata).Select(m => m.GetType().Namespace ?? "")
            .Should().NotContain(n => n.StartsWith("Microsoft.AspNetCore.SignalR", StringComparison.Ordinal));
        typeof(BellhopDashboardConventionBuilder).Assembly.GetReferencedAssemblies().Select(a => a.Name)
            .Should().NotContain(n => n!.Contains("SignalR", StringComparison.OrdinalIgnoreCase));
        File.ReadAllText(Path.Combine(DashboardSources.Project, "Bellhop.Dashboard.csproj"))
            .Should().NotContain("SignalR", "TECH-89: the dashboard depends on no SignalR package");
    }

    [Fact]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "NFR-47")]
    public async Task UnderAPathBase_TheStreamIsServedUnderIt()
    {
        await using var app = await OverviewApp.StartAsync(pipeline: a => a.UsePathBase("/base"));

        await using var stream = await app.App.OpenStreamAsync("/base" + TestApp.Path + "/api/events");

        await stream.NextOverviewAsync();
    }
}
