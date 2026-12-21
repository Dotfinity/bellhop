using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The store reset in the JSON API, over a store that records resets as the Redis store does: GET store/reset reads the
/// record for a viewer, and POST store/reset/acknowledge, an operate action, acknowledges the reset its body names, the
/// one the operator saw, refuses any other and is audited. The dashboard is protected by a view and an operate policy.
/// </summary>
public sealed class DashboardStoreResetTests
{
    private const string _resetPath = TestApp.Path + "/api/store/reset";
    private const string _acknowledgePath = _resetPath + "/acknowledge";

    private const string _firstText = "2026-11-10T08:30:00.123456Z";
    private const string _laterText = "2026-11-10T08:45:00.654321Z";

    /// <summary>Recognisable in a value a request sends, so a test can show no answer quotes it.</summary>
    private const string _sent = "Qx7sent";

    private const string _viewOnly = "This request has view permission; this needs operate.";

    private static readonly DateTimeOffset _first = Parse(_firstText);
    private static readonly DateTimeOffset _later = Parse(_laterText);
    private static readonly Principal _operator = OperateApi.Operator;
    private static readonly Principal _viewer = OperateApi.Viewer;

    // The audit log quotes the principal, as it does the target.
    private static readonly string _audited = $"\"{_operator.Name}\"";

    // ---- GET store/reset ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Req", "REQ-525")]
    public async Task Get_WithNoResetRecordedOrOnAStoreThatRecordsNone_AnswersResetNull(bool recordsResets)
    {
        await using var app = await StartAsync(recordsResets);

        var (status, body) = await GetAsync(app);

        (status, body).Should().Be((HttpStatusCode.OK, "{\"reset\":null}"));
    }

    [Fact]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "INV-301")]
    public async Task Get_AnUnacknowledgedReset_AnswersItsTimeToTheMicrosecondInUtc_ToAViewer()
    {
        await using var app = await StartAsync();

        // A store's clock may give its times in another offset; the answer is in UTC all the same.
        Resets(app).Record(_first.ToOffset(TimeSpan.FromHours(2)));

        var (status, body) = await GetAsync(app, _viewer);

        status.Should().Be(HttpStatusCode.OK, body);
        Shown(body).Should().Be(new StoreReset(_first, Acknowledged: false, AcknowledgedAt: null));
        body.Should().Contain("\"2026-11-10T08:30:00.123456+00:00\"", "the time is written to the microsecond, in UTC");
    }

    [Fact]
    [Trait("Req", "REQ-525")]
    public async Task Get_ReadsTheStoreForEachRequest_SoAnAcknowledgementShowsAtOnce_WithItsTime()
    {
        await using var app = await StartAsync();
        Resets(app).Record(_first);
        app.Clock.Advance(TimeSpan.FromMinutes(3));
        var acknowledgedAt = app.Clock.GetUtcNow();
        (await ShownAsync(app)).Should().Be(new StoreReset(_first, false, null));

        (await Resets(app).AcknowledgeResetAsync(_first, TestContext.Current.CancellationToken)).Outcome
            .Should().Be(StoreResetAcknowledgementOutcome.Acknowledged);

        (await ShownAsync(app)).Should().Be(new StoreReset(_first, true, acknowledgedAt), "the clock did not move, so no cache could explain it");
    }

    [Fact]
    [Trait("Req", "REQ-525")]
    public async Task Get_WhenTheStoreFails_Is503WithTheFixedText_AndTheErrorGoesOnlyToTheLog()
    {
        await using var app = await StartAsync();
        Resets(app).Record(_first);
        Resets(app).Failure = new InvalidOperationException($"The store at db-host-7 refused the connection ({_sent}).");

        var (status, body) = await GetAsync(app);

        status.Should().Be(HttpStatusCode.ServiceUnavailable);
        Detail(body).Should().Be("The store could not be read.");
        body.Should().NotContain(_sent).And.NotContain("db-host-7");
    }

    // ---- POST store/reset/acknowledge: what it does ----

    [Fact]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "INV-301")]
    public async Task Acknowledge_TheRecordedReset_RecordsItAcknowledgedAtTheStoresTime_AndAnswersIt()
    {
        await using var app = await StartAsync();
        Resets(app).Record(_first);
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        var expected = new StoreReset(_first, Acknowledged: true, AcknowledgedAt: app.Clock.GetUtcNow());

        var (status, body) = await AcknowledgeAsync(app, Body(_firstText));

        status.Should().Be(HttpStatusCode.OK, body);
        Shown(body).Should().Be(expected, "the answer is the reset as the acknowledgement left it");
        Resets(app).Reset.Should().Be(expected);
        (await ShownAsync(app)).Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "REQ-525")]
    public async Task Acknowledge_AnAcknowledgedReset_Answers200WithItUnchanged_SoARetryIsSafe()
    {
        await using var app = await StartAsync();
        Resets(app).Record(_first);
        (await AcknowledgeAsync(app, Body(_firstText))).Status.Should().Be(HttpStatusCode.OK);
        var acknowledged = Resets(app).Reset;
        app.Clock.Advance(TimeSpan.FromMinutes(1));

        var (status, body) = await AcknowledgeAsync(app, Body(_firstText));

        status.Should().Be(HttpStatusCode.OK, body);
        Shown(body).Should().Be(acknowledged, "acknowledging it again keeps its first acknowledgement time");
        Resets(app).Reset.Should().Be(acknowledged);
    }

    [Fact]
    [Trait("Req", "REQ-525")]
    public async Task Acknowledge_WithNoResetRecorded_Is404SayingNothingWasAcknowledged()
    {
        await using var app = await StartAsync();

        var (status, body) = await AcknowledgeAsync(app, Body(_firstText));

        (status, Detail(body)).Should().Be((HttpStatusCode.NotFound, DashboardStoreReset.NoneRecorded));
        Resets(app).Reset.Should().BeNull("nothing is recorded by an acknowledgement");
    }

    public static TheoryData<string, string> OtherResets => new()
    {
        { "an earlier reset", _firstText },
        { "one microsecond after the recorded one", "2026-11-10T08:45:00.654322Z" },
        { "one microsecond before the recorded one", "2026-11-10T08:45:00.654320Z" },
        { "a later time than the recorded one", "2026-11-10T09:00:00Z" },
    };

    [Theory]
    [MemberData(nameof(OtherResets))]
    [Trait("Req", "REQ-525")]
    public async Task Acknowledge_NamingAnotherResetThanTheRecordedOne_Is409_AndLeavesTheRecordUnacknowledged(string named, string resetAt)
    {
        await using var app = await StartAsync();
        Resets(app).Record(_later);

        var (status, body) = await AcknowledgeAsync(app, Body(resetAt));

        (status, Detail(body)).Should().Be((HttpStatusCode.Conflict, DashboardStoreReset.AnotherRecorded), named);
        Resets(app).Reset.Should().Be(new StoreReset(_later, false, null), named);
        (await ShownAsync(app)).Should().Be(new StoreReset(_later, false, null), named);
    }

    [Fact]
    [Trait("Req", "REQ-525")]
    public async Task Acknowledge_OnAStoreThatRecordsNoResets_Is409NotSupported_AndIsAuditedAsRefused()
    {
        await using var app = await StartAsync(recordsResets: false);

        var (status, body) = await AcknowledgeAsync(app, Body(_firstText));

        (status, Detail(body)).Should().Be((HttpStatusCode.Conflict, DashboardActions.NotSupported));
        app.App.Logged("DashboardActionRejected").Select(e => (e.Value("Action"), e.Value("Target"), e.Value("Rejection")))
            .Should().Equal(((object?)"acknowledge store reset", (object?)"2026-11-10T08:30:00.1234560+00:00", (object?)"NotSupported"));
        app.App.Logged("DashboardActionPerformed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-525")]
    public async Task AResetRecordedAfterTheAcknowledgement_ShowsUnacknowledgedAgain_AndOnlyItsOwnTimeAcknowledgesIt()
    {
        await using var app = await StartAsync();
        Resets(app).Record(_first);
        (await AcknowledgeAsync(app, Body(_firstText))).Status.Should().Be(HttpStatusCode.OK);

        Resets(app).Record(_later);

        (await ShownAsync(app)).Should().Be(new StoreReset(_later, false, null), "one record, which the later reset replaced");
        var (stale, staleBody) = await AcknowledgeAsync(app, Body(_firstText));
        (stale, Detail(staleBody)).Should().Be((HttpStatusCode.Conflict, DashboardStoreReset.AnotherRecorded),
            "the page that saw the first reset cannot acknowledge the later one unseen");
        (await ShownAsync(app)).Should().Be(new StoreReset(_later, false, null));

        app.Clock.Advance(TimeSpan.FromMinutes(2));
        var (status, body) = await AcknowledgeAsync(app, Body(_laterText));

        status.Should().Be(HttpStatusCode.OK, body);
        (await ShownAsync(app)).Should().Be(new StoreReset(_later, true, app.Clock.GetUtcNow()));
    }

    // ---- POST store/reset/acknowledge: what it refuses ----

    public static TheoryData<string, string, string> RefusedBodies => new()
    {
        { "no resetAt", "{}", "The body has no resetAt" },
        { "a null resetAt", "{\"resetAt\":null}", "The body has no resetAt" },
        { "a resetAt that is not a time", $"{{\"resetAt\":\"{_sent}\"}}", "The body's resetAt is not an ISO 8601 date and time" },
        { "a time without its offset", "{\"resetAt\":\"2026-11-10T08:30:00.123456\"}", "The body's resetAt is not an ISO 8601 date and time" },
        { "a date only", "{\"resetAt\":\"2026-11-10\"}", "The body's resetAt is not an ISO 8601 date and time" },
        { "a number", "{\"resetAt\":1762763400}", "resetAt is not a string" },
        { "another property", $"{{\"resetAt\":\"{_firstText}\",\"{_sent}\":\"x\"}}", "it takes only resetAt" },
        { "resetAt twice", $"{{\"resetAt\":\"{_laterText}\",\"resetAt\":\"{_firstText}\"}}", "resetAt more than once" },
    };

    [Theory]
    [MemberData(nameof(RefusedBodies))]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "INV-301")]
    public async Task Acknowledge_WithABodyItCannotUse_Is400NamingWhatIsWrong_WithoutQuotingIt_AndReachesNoStore(string refused, string sent, string names)
    {
        await using var app = await StartAsync();
        Resets(app).Record(_first);

        var (status, body) = await AcknowledgeAsync(app, sent);

        status.Should().Be(HttpStatusCode.BadRequest, refused);
        Detail(body).Should().Contain(names, refused).And.NotContain(_sent, refused);
        Resets(app).AcknowledgeCalls.Should().Be(0, refused);
        Resets(app).Reset.Should().Be(new StoreReset(_first, false, null), refused);
    }

    public static TheoryData<string> WithoutOperate => ["view permission", "no permission", "anonymous"];

    [Theory]
    [MemberData(nameof(WithoutOperate))]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "INV-301")]
    public async Task Acknowledge_WithoutOperatePermission_IsRefused_AndTheResetStaysUnacknowledged(string permission)
    {
        await using var app = await StartAsync();
        Resets(app).Record(_first);
        var (principal, expected) = permission switch
        {
            "view permission" => (_viewer, HttpStatusCode.Forbidden),
            "no permission" => (new Principal("nobody"), HttpStatusCode.Forbidden),
            _ => (Principal.Anonymous, HttpStatusCode.Unauthorized),
        };

        var (status, body) = await AcknowledgeAsync(app, Body(_firstText), principal);

        status.Should().Be(expected, body);
        if (permission == "view permission")
        {
            Detail(body).Should().Be(_viewOnly);
        }

        Resets(app).AcknowledgeCalls.Should().Be(0, "the request never reaches the store");
        Resets(app).Reset.Should().Be(new StoreReset(_first, false, null));
        (await ShownAsync(app)).Should().Be(new StoreReset(_first, false, null));
        app.App.Logged("DashboardActionPerformed").Should().BeEmpty();
        app.App.Logged("DashboardActionRejected").Should().BeEmpty("it is refused before the action, not by it");
    }

    // ---- The audit log and failures ----

    [Fact]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "INV-301")]
    public async Task EveryAcknowledgement_IsAuditedWithItsPrincipalAndTheResetsTimeInUtc_PerformedOrRejected()
    {
        await using var app = await StartAsync();
        const string firstTarget = "2026-11-10T08:30:00.1234560+00:00";
        const string laterTarget = "2026-11-10T08:45:00.6543210+00:00";

        (await AcknowledgeAsync(app, Body(_laterText))).Status.Should().Be(HttpStatusCode.NotFound);
        Resets(app).Record(_first);

        // The same instant in another offset names the same reset, and is audited in UTC.
        (await AcknowledgeAsync(app, Body("2026-11-10T10:30:00.123456+02:00"))).Status.Should().Be(HttpStatusCode.OK);
        (await AcknowledgeAsync(app, Body(_firstText))).Status.Should().Be(HttpStatusCode.OK);
        Resets(app).Record(_later);
        (await AcknowledgeAsync(app, Body(_firstText))).Status.Should().Be(HttpStatusCode.Conflict);

        var performed = app.App.Logged("DashboardActionPerformed");
        performed.Select(e => (e.EventId.Id, e.Level, e.Value("Principal"), e.Value("Action"), e.Value("Target"), e.Value("Result"))).Should().Equal(
            (3012, LogLevel.Information, (object?)_audited, (object?)"acknowledge store reset", (object?)firstTarget, (object?)"acknowledged"),
            (3012, LogLevel.Information, _audited, "acknowledge store reset", firstTarget, "already acknowledged"));
        app.App.Logged("DashboardActionRejected").Select(e => (e.EventId.Id, e.Level, e.Value("Principal"), e.Value("Action"), e.Value("Target"), e.Value("Rejection")))
            .Should().Equal(
                (3013, LogLevel.Information, (object?)_audited, (object?)"acknowledge store reset", (object?)laterTarget, (object?)"NoneRecorded"),
                (3013, LogLevel.Information, _audited, "acknowledge store reset", firstTarget, "AnotherRecorded"));
        app.App.Logged("DashboardActionFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-525")]
    public async Task Acknowledge_WhenTheStoreAnswersAnOutcomeTheDashboardHasNoNameFor_Is503MayOrMayNotHaveBeenMade_AndIsLoggedAsFailed()
    {
        await using var app = await StartAsync();
        Resets(app).Record(_first);
        Resets(app).ChangeAcknowledgement = a => a with { Outcome = (StoreResetAcknowledgementOutcome)99 };

        var (status, body) = await AcknowledgeAsync(app, Body(_firstText));

        (status, Detail(body)).Should().Be((HttpStatusCode.ServiceUnavailable, DashboardActions.Failed));
        var failed = app.App.Logged("DashboardActionFailed").Should().ContainSingle().Subject;
        (failed.EventId.Id, failed.Value("Action"), failed.Value("Target")).Should().Be((3014, (object?)"acknowledge store reset", (object?)"2026-11-10T08:30:00.1234560+00:00"));
        failed.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("99");
        app.App.Logged("DashboardActionPerformed").Should().BeEmpty();
    }

    // ---- Helpers ----

    /// <summary>
    /// An app whose node has neither the client nor the worker, as the action needs only the store, and whose store
    /// records resets unless <paramref name="recordsResets"/> is false.
    /// </summary>
    private static Task<OverviewApp> StartAsync(bool recordsResets = true) => OverviewApp.StartAsync(
        protect: d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
        environment: "Production",
        wrapStore: recordsResets ? store => new ResetRecordingStore(store) : null);

    private static ResetRecordingStore Resets(OverviewApp app) => ResetRecordingStore.Of(app.App);

    private static string Body(string resetAt) => OperateApiChecks.Body(("resetAt", resetAt));

    private static DateTimeOffset Parse(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(OverviewApp app, Principal? principal = null)
    {
        using var response = await app.App.GetAsync(_resetPath, principal ?? _viewer);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<(HttpStatusCode Status, string Body)> AcknowledgeAsync(OverviewApp app, string body, Principal? principal = null)
    {
        using var response = await app.App.SendAsync(HttpMethod.Post, _acknowledgePath, principal ?? _operator, body: body);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>The reset a GET answers, which must be 200.</summary>
    private static async Task<StoreReset?> ShownAsync(OverviewApp app, Principal? principal = null)
    {
        var (status, body) = await GetAsync(app, principal);
        status.Should().Be(HttpStatusCode.OK, body);
        return Shown(body);
    }

    /// <summary>
    /// The reset an answer of <c>{"reset": ...}</c> holds, checking it has exactly the documented properties and that
    /// every time is in UTC.
    /// </summary>
    private static StoreReset? Shown(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        root.EnumerateObject().Select(p => p.Name).Should().Equal("reset");
        var reset = root.GetProperty("reset");
        if (reset.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        reset.EnumerateObject().Select(p => p.Name).Should().Equal("resetAt", "acknowledged", "acknowledgedAt");
        var resetAt = reset.GetProperty("resetAt").GetDateTimeOffset();
        resetAt.Offset.Should().Be(TimeSpan.Zero, "times are written in UTC");
        DateTimeOffset? acknowledgedAt = null;
        if (reset.GetProperty("acknowledgedAt").ValueKind != JsonValueKind.Null)
        {
            acknowledgedAt = reset.GetProperty("acknowledgedAt").GetDateTimeOffset();
            acknowledgedAt.Value.Offset.Should().Be(TimeSpan.Zero, "times are written in UTC");
        }

        return new StoreReset(resetAt, reset.GetProperty("acknowledged").GetBoolean(), acknowledgedAt);
    }

    private static string Detail(string problem)
    {
        using var document = JsonDocument.Parse(problem);
        return document.RootElement.GetProperty("detail").GetString()!;
    }
}
