using System.Net;
using Bellhop.Dashboard.Security;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;

namespace Bellhop.Dashboard.Tests.Streaming;

/// <summary>
/// An event stream does not outlive the grant it was opened with: it ends at its maximum lifetime, or when the request's
/// authentication ticket expires if that is sooner, and the browser's reconnect passes the access check again.
/// </summary>
/// <remarks>
/// The clock moves only once the stream's next wait exists, so each step is exact: with PollInterval above the
/// keep-alive interval, the stream's only waits are 15 s ones, ended by a keep-alive each, and the node takes no
/// metrics sample, whose waits would be 15 s ones too.
/// </remarks>
public sealed class StreamLifetimeTests
{
    private static readonly TimeSpan _maxLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan _keepAlive = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);

    [Fact]
    [Trait("Req", "INV-301")]
    [Trait("Req", "TECH-89")]
    public async Task AnOpenStream_EndsAtItsMaximumLifetime_AndNotBefore()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        var requests = new InFlightRequests();
        await using var app = await OverviewApp.StartAsync(
            options: SlowPollNoSamples,
            pipeline: a => a.Use(requests.CountAsync),
            clock: clock);

        await EndsExactlyAfterAsync(app, clock, requests, _maxLifetime, principal: null);
    }

    [Fact]
    [Trait("Req", "INV-301")]
    [Trait("Req", "TECH-89")]
    public async Task AStreamOfASignInThatExpiresSooner_EndsWhenItsTicketExpires()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        var requests = new InFlightRequests();
        await using var app = await StartProtectedAsync(clock, requests);
        var lifetime = TimeSpan.FromMinutes(2);

        await EndsExactlyAfterAsync(app, clock, requests, lifetime, Staff(clock.GetUtcNow() + lifetime));
    }

    [Fact]
    [Trait("Req", "INV-301")]
    [Trait("Req", "TECH-89")]
    public async Task AStreamOfASignInThatExpiresLater_StillEndsAtItsMaximumLifetime()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        var requests = new InFlightRequests();
        await using var app = await StartProtectedAsync(clock, requests);

        await EndsExactlyAfterAsync(app, clock, requests, _maxLifetime, Staff(clock.GetUtcNow() + TimeSpan.FromHours(8)));
    }

    [Fact]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "TECH-89")]
    public async Task AStreamOpenedWithAnApiKeyThatExpiresSooner_EndsWhenTheKeyExpires()
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        var requests = new InFlightRequests();
        await using var app = await OverviewApp.StartAsync(
            b => b.AddClient(),
            options: SlowPollNoSamples,
            protect: ApiKeyApp.Protected,
            environment: "Production",
            pipeline: a => a.Use(requests.CountAsync),
            clock: clock);
        var lifetime = TimeSpan.FromMinutes(1);
        using var created = await app.App.SendAsync(
            HttpMethod.Post, TestApp.Path + "/api/keys/create", ApiKeyApp.Operator,
            body: ApiKeyApp.CreateBody("script", "view", ApiKeyApp.Text(clock.GetUtcNow() + lifetime)));
        var body = await created.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        created.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = System.Text.Json.JsonDocument.Parse(body);
        var key = document.RootElement.GetProperty("key").GetString()!;

        await EndsExactlyAfterAsync(app, clock, requests, lifetime, principal: null, key);
    }

    public static TheoryData<string, HttpStatusCode> Reconnects => new()
    {
        { "the permission removed", HttpStatusCode.Forbidden },
        { "no credentials", HttpStatusCode.Unauthorized },
    };

    [Theory]
    [MemberData(nameof(Reconnects))]
    [Trait("Req", "INV-301")]
    [Trait("Req", "TECH-89")]
    public async Task AReconnectAfterTheStreamEnded_PassesTheAccessCheckAgain_SoItIsRefusedWithoutThePermission(string reconnect, HttpStatusCode expected)
    {
        var clock = new WaitRecordingClock(OverviewApp.Start);
        var requests = new InFlightRequests();
        await using var app = await StartProtectedAsync(clock, requests);
        var lifetime = TimeSpan.FromMinutes(1);
        await EndsExactlyAfterAsync(app, clock, requests, lifetime, Staff(clock.GetUtcNow() + lifetime));

        var reads = app.Store.JobCountReads;
        using var refused = await app.App.SendAsync(
            HttpMethod.Get, TestApp.Path + "/api/events", reconnect == "no credentials" ? null : new Principal("olga") { ExpiresUtc = clock.GetUtcNow() + lifetime });

        refused.StatusCode.Should().Be(expected);
        refused.Content.Headers.ContentType?.MediaType.Should().NotBe(EventStream.ContentType, "no stream is opened");
        app.Store.JobCountReads.Should().Be(reads, "a refused request reads nothing");

        await using var again = await app.App.OpenStreamAsync(principal: Staff(clock.GetUtcNow() + lifetime));
        var opened = await again.ReadAsync();
        (opened.Comment, opened.Retry).Should().Be(("open", 2000), "the new stream starts as every stream does");
        (await again.NextOverviewAsync()).GetProperty("counts").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Object);
    }

    [Fact]
    [Trait("Req", "TECH-89")]
    [Trait("Req", "REQ-315")]
    public async Task EveryStream_StartsWithAComment_AndAsksTheBrowserToReconnectAfter2Seconds()
    {
        await using var app = await OverviewApp.StartAsync();

        await using var stream = await app.OpenStreamAsync();
        var opened = await stream.ReadAsync();

        (opened.IsComment, opened.Comment, opened.Retry).Should().Be((true, "open", 2000));
        (await stream.ReadAsync()).Event.Should().Be("overview", "the overview follows at once");
    }

    /// <summary>
    /// Opens a stream, as <paramref name="principal"/> and with <paramref name="key"/> when given, and drives it through
    /// its lifetime in exact steps: a keep-alive at every 15 s, still open a tick before the lifetime, ended at it, and
    /// the server's request finished. The overview is read once first, so the stream's first read is answered from the
    /// cache and its only 15 s waits are those before its keep-alives.
    /// </summary>
    private static async Task EndsExactlyAfterAsync(
        OverviewApp app, WaitRecordingClock clock, InFlightRequests requests, TimeSpan lifetime, Principal? principal, string? key = null)
    {
        (await SendAsync(app, "/api/overview", principal, key)).StatusCode.Should().Be(HttpStatusCode.OK);
        var opened = clock.GetUtcNow();
        await using var stream = await EventStream.FromAsync(await SendAsync(app, "/api/events", principal, key), "/api/events");
        clock.Started.Should().Contain((opened, lifetime), "the stream's limit is a timer of exactly its lifetime, started as it opened");
        (await stream.ReadAsync()).Comment.Should().Be("open");
        await stream.NextOverviewAsync();

        var cycles = (int)(lifetime / _keepAlive);
        for (var cycle = 1; cycle < cycles; cycle++)
        {
            await WaitStartedNowAsync(clock);
            clock.Advance(_keepAlive);
            var message = await stream.ReadAsync();
            message.Comment.Should().Be("keep-alive", "the stream is open {0} after it opened", clock.GetUtcNow() - opened);
        }

        await WaitStartedNowAsync(clock);
        clock.Advance(_keepAlive - _tick);
        (clock.GetUtcNow() - opened).Should().Be(lifetime - _tick);
        requests.Count.Should().Be(1, "a tick before its lifetime the stream is still open, and no timer was due to end it");

        clock.Advance(_tick);
        (await stream.EndedAsync()).Should().BeTrue("the stream ends at its lifetime");
        await Eventually.Async(() => requests.Count == 0, "the server has finished the stream's request");
    }

    /// <summary>Waits until the stream has started its wait for the next keep-alive, at the clock's current time.</summary>
    internal static Task WaitStartedNowAsync(WaitRecordingClock clock) =>
        Eventually.Async(
            () => clock.Started.Any(w => w.DueTime == _keepAlive && w.StartedAt == clock.GetUtcNow()),
            $"the stream has started a 15 s wait at {clock.GetUtcNow():O}");

    private static Task<OverviewApp> StartProtectedAsync(WaitRecordingClock clock, InFlightRequests requests) =>
        OverviewApp.StartAsync(
            options: SlowPollNoSamples,
            protect: d => d.RequireAuthorization(TestAuth.StaffPolicy),
            environment: "Production",
            pipeline: a => a.Use(requests.CountAsync),
            clock: clock);

    private static Task<HttpResponseMessage> SendAsync(OverviewApp app, string relative, Principal? principal, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, TestApp.Path + relative);
        principal?.Apply(request);
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation(ApiKeyText.HeaderName, key);
        }

        return app.App.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
    }

    private static void SlowPollNoSamples(BellhopOptions options)
    {
        options.PollInterval = TimeSpan.FromMinutes(1);
        OverviewApp.NoSamples(options);
    }

    private static Principal Staff(DateTimeOffset expires) => new("olga", TestAuth.Staff) { ExpiresUtc = expires };
}
