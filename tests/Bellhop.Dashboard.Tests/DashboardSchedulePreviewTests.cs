using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Scheduling;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// <c>GET {path}/api/recurring/preview</c> over the in-memory store, on a fake clock: the next five runs of a schedule
/// that is not saved, from the store's time, in the chosen zone's offset, equal to what saving it through the edit or
/// Make recurring stores; the daylight-saving rules; a stored job's validity window; and the refusals, word for word
/// those of the edit and the launch.
/// </summary>
public sealed class DashboardSchedulePreviewTests
{
    private const string Payload = """{"Email":"preview@example.com"}""";

    private const string UnknownPreviewJob =
        "No recurring job with this name is stored, so its validity window cannot be applied to the preview.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-230")]
    public async Task ACronScheduleInBerlin_PreviewsTheNextFiveAfterTheStoresNow_InBerlinsOffset_AsTheEditAndMakeRecurringThenStoreIt()
    {
        await using var api = await MemoryOperateApi.StartAsync();

        // Tuesday 10 November 2026, 13:17 in Berlin.
        api.Clock.Advance(new TimeSpan(3, 17, 0));
        await api.Manager.AddAsync("berlin-edit", "0 * * * *", new SendWelcomeEmail("edit@example.com"), ct: Ct);
        const string schedule = "0 9 * * 1-5";

        var preview = await PreviewAsync(api, Query(schedule, "local", "Europe/Berlin"));
        var forTheEdit = await PreviewAsync(api, Query(schedule, "local", "Europe/Berlin", "berlin-edit"));

        preview.GetProperty("timeZone").GetString().Should().Be("Europe/Berlin");
        Shown(preview).Should().Equal(
            ["2026-11-11T09:00:00+01:00", "2026-11-12T09:00:00+01:00", "2026-11-13T09:00:00+01:00", "2026-11-16T09:00:00+01:00", "2026-11-17T09:00:00+01:00"],
            "the next five weekdays at 09:00 after now, Berlin's winter time");
        Shown(forTheEdit).Should().Equal(Shown(preview), "the edited job has no validity window to trim them");

        (await api.ChangedAsync("recurring/edit", OperateApiChecks.Body(("name", "berlin-edit"), ("schedule", schedule), ("timeMode", "local"), ("timeZone", "Europe/Berlin"))))
            .Should().BeTrue();
        var (launched, answer) = await LaunchAsync(api, "berlin-launch", schedule, "local", "Europe/Berlin");
        launched.Should().Be(HttpStatusCode.OK, answer.ToString());

        foreach (var name in new[] { "berlin-edit", "berlin-launch" })
        {
            Instants(preview).Should().Equal(
                await api.Manager.GetNextOccurrencesAsync(name, 5, Ct), "saving {0} at the same store time gives the previewed runs (REQ-230)", name);
            (await OperateApiChecks.StoredAsync(api, name)).NextRunAt.Should().Be(Instants(preview)[0], "{0} next runs at the first previewed run", name);
        }
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    public async Task ThePreview_FollowsTheExpressionAndTheZone_WithNothingSaved()
    {
        await using var api = await MemoryOperateApi.StartAsync();
        await api.Manager.AddAsync("kept", "0 * * * *", new SendWelcomeEmail("kept@example.com"), ct: Ct);
        var snapshot = await StoreSnapshot.TakeAsync(api.Store);

        // Now is 09:00 UTC on Tuesday 10 November 2026: 10:00 in Berlin, 04:00 in New York.
        var berlinNine = await PreviewAsync(api, Query("0 9 * * *", "local", "Europe/Berlin", "kept"));
        var berlinHalfSeven = await PreviewAsync(api, Query("30 7 * * *", "local", "Europe/Berlin", "kept"));
        var newYork = await PreviewAsync(api, Query("30 7 * * *", "local", "America/New_York", "kept"));
        var utc = await PreviewAsync(api, Query("30 7 * * *", "utc", null, "kept"));

        Shown(berlinNine).Should().Equal(
            "2026-11-11T09:00:00+01:00", "2026-11-12T09:00:00+01:00", "2026-11-13T09:00:00+01:00", "2026-11-14T09:00:00+01:00", "2026-11-15T09:00:00+01:00");
        Shown(berlinHalfSeven).Should().Equal(
            ["2026-11-11T07:30:00+01:00", "2026-11-12T07:30:00+01:00", "2026-11-13T07:30:00+01:00", "2026-11-14T07:30:00+01:00", "2026-11-15T07:30:00+01:00"],
            "another expression, another preview");
        newYork.GetProperty("timeZone").GetString().Should().Be("America/New_York");
        Shown(newYork).Should().Equal(
            ["2026-11-10T07:30:00-05:00", "2026-11-11T07:30:00-05:00", "2026-11-12T07:30:00-05:00", "2026-11-13T07:30:00-05:00", "2026-11-14T07:30:00-05:00"],
            "another zone, another preview: 07:30 has not come yet in New York today");
        utc.GetProperty("timeZone").GetString().Should().Be("UTC");
        Shown(utc).Should().Equal(
            ["2026-11-11T07:30:00+00:00", "2026-11-12T07:30:00+00:00", "2026-11-13T07:30:00+00:00", "2026-11-14T07:30:00+00:00", "2026-11-15T07:30:00+00:00"],
            "time mode Utc previews in UTC (REQ-200)");
        await snapshot.ShouldBeUnchangedAsync(api.Store, "a preview saves nothing");
        (await OperateApiChecks.StoredAsync(api, "kept")).Schedule.Should().Be("0 * * * *");
    }

    public static TheoryData<string, string, string[]> AcrossDaylightSaving => new()
    {
        // Berlin's clocks go from 02:00 to 03:00 on 28 March 2027 and from 03:00 back to 02:00 on 31 October 2027.
        { "2027-03-26T12:00:00Z", "30 2 * * *", ["2027-03-27T02:30:00+01:00", "2027-03-28T03:00:00+02:00", "2027-03-29T02:30:00+02:00", "2027-03-30T02:30:00+02:00", "2027-03-31T02:30:00+02:00"] },
        { "2027-03-27T23:30:00Z", "0 * * * *", ["2027-03-28T01:00:00+01:00", "2027-03-28T03:00:00+02:00", "2027-03-28T04:00:00+02:00", "2027-03-28T05:00:00+02:00", "2027-03-28T06:00:00+02:00"] },
        { "2027-10-29T12:00:00Z", "30 2 * * *", ["2027-10-30T02:30:00+02:00", "2027-10-31T02:30:00+02:00", "2027-11-01T02:30:00+01:00", "2027-11-02T02:30:00+01:00", "2027-11-03T02:30:00+01:00"] },
        { "2027-10-30T23:30:00Z", "0 * * * *", ["2027-10-31T02:00:00+02:00", "2027-10-31T03:00:00+01:00", "2027-10-31T04:00:00+01:00", "2027-10-31T05:00:00+01:00", "2027-10-31T06:00:00+01:00"] },
    };

    [Theory]
    [MemberData(nameof(AcrossDaylightSaving))]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-228")]
    [Trait("Req", "REQ-229")]
    [Trait("Req", "REQ-230")]
    public async Task AcrossADaylightSavingChangeInBerlin_ASkippedTimeRunsOnceAtTheGapsEnd_AndARepeatedOneOnceAtItsFirstInstance(
        string now, string schedule, string[] expected)
    {
        await using var api = await MemoryOperateApi.StartAsync();
        api.Clock.SetUtcNow(DateTimeOffset.Parse(now, CultureInfo.InvariantCulture));

        var preview = await PreviewAsync(api, Query(schedule, "local", "Europe/Berlin"));

        Shown(preview).Should().Equal(expected, "REQ-228 and REQ-229 in Berlin's offset at each run");
        await api.Manager.AddAsync("saved", schedule, new SendWelcomeEmail("dst@example.com"), new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" }, Ct);
        Instants(preview).Should().Equal(await api.Manager.GetNextOccurrencesAsync("saved", 5, Ct), "saving it gives the same runs");
    }

    public static TheoryData<string, string, string?> Intervals => new()
    {
        { "@every 00:15:00", "utc", null },
        { "@every 01:30:00", "local", "Europe/Berlin" },
        { "*/20 * * * * *", "utc", null },
        { "15 4 1 * *", "local", "Asia/Kolkata" },
    };

    [Theory]
    [MemberData(nameof(Intervals))]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "REQ-200")]
    public async Task AnIntervalOrSixFieldOrMonthlySchedule_PreviewsFiveRunsInTheZone_AsSavingItGives(string schedule, string timeMode, string? zone)
    {
        await using var api = await MemoryOperateApi.StartAsync();
        api.Clock.Advance(TimeSpan.FromSeconds(7.5));
        var now = await api.Store.GetUtcNowAsync(Ct);

        var preview = await PreviewAsync(api, Query(schedule, timeMode, zone));

        var shownZone = zone is null ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(zone);
        preview.GetProperty("timeZone").GetString().Should().Be(zone ?? "UTC");
        var runs = Times(preview);
        runs.Should().HaveCount(5).And.BeInAscendingOrder().And.OnlyHaveUniqueItems();
        runs.Should().AllSatisfy(r => r.Offset.Should().Be(shownZone.GetUtcOffset(r), "each run is shown in the zone's offset at that instant"));
        runs[0].Should().BeAfter(now, "the runs come after the store's now");
        await api.Manager.AddAsync(
            "saved", schedule, new SendWelcomeEmail("every@example.com"), new RecurringJobOptions { TimeMode = timeMode == "utc" ? TimeMode.Utc : TimeMode.Local, TimeZone = zone }, Ct);
        Instants(preview).Should().Equal(await api.Manager.GetNextOccurrencesAsync("saved", 5, Ct), "saving it at the same store time gives the same runs");
    }

    public static TheoryData<string, string, string?, string> Invalid()
    {
        var data = new TheoryData<string, string, string?, string>();
        foreach (var (schedule, mode, zone, problem) in OperateApiChecks.InvalidSchedules)
        {
            data.Add(schedule, mode, zone, problem);
        }

        data.Add("61 * * * *", "utc", null, "61");
        data.Add("@every 00:00:00", "utc", null, "@every");
        data.Add("0 9 * * 1", "local", "W. Europe Standard Time", "W. Europe Standard Time");
        return data;
    }

    [Theory]
    [MemberData(nameof(Invalid))]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-209")]
    public async Task AnInvalidScheduleOrLocalTimeWithoutAValidIanaZone_PreviewsNothing_AndIs400SayingWhatIsWrong_AsTheEditAndTheLaunchAre(
        string schedule, string timeMode, string? zone, string problem)
    {
        await using var api = await MemoryOperateApi.StartAsync();
        await api.Manager.AddAsync("runtime-edit", "0 * * * *", new SendWelcomeEmail("keep@example.com"), ct: Ct);
        var snapshot = await StoreSnapshot.TakeAsync(api.Store);

        var (status, mediaType, refused) = await GetAsync(api, "recurring/preview" + Query(schedule, timeMode, zone));

        status.Should().Be(HttpStatusCode.BadRequest, refused.ToString());
        mediaType.Should().Be("application/problem+json");
        refused.TryGetProperty("occurrences", out _).Should().BeFalse("a refused schedule previews no run");
        var detail = refused.GetProperty("detail").GetString()!;
        detail.Should().Contain(problem, "the problem says what is wrong");
        var edit = await api.RefusedAsync(
            "recurring/edit", OperateApiChecks.Body(("name", "runtime-edit"), ("schedule", schedule), ("timeMode", timeMode), ("timeZone", zone)), HttpStatusCode.BadRequest);
        edit.Should().Be(detail, "saving the same values is refused with the same words (REQ-209)");
        var (launched, launch) = await LaunchAsync(api, "launched", schedule, timeMode, zone);
        (launched, launch.GetProperty("detail").GetString()).Should().Be((HttpStatusCode.BadRequest, detail), "Make recurring refuses it with the same words");
        await snapshot.ShouldBeUnchangedAsync(api.Store, "nothing refused is stored");
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "INV-202")]
    public async Task AStoredJobsValidityWindow_TrimsThePreview_ToFewerThanFive_AndNoneOnceItHasPassed_NeverMoreThanFive()
    {
        await using var api = await MemoryOperateApi.StartAsync();
        var start = OperateApiChecks.At(2026, 11, 10);
        await api.Manager.AddAsync(
            "until", "0 12 * * *", new SendWelcomeEmail("until@example.com"), new RecurringJobOptions { ActiveUntil = OperateApiChecks.At(2026, 11, 13) }, Ct);
        await api.Manager.AddAsync(
            "from", "0 12 * * *", new SendWelcomeEmail("from@example.com"), new RecurringJobOptions { ActiveFrom = OperateApiChecks.At(2026, 11, 20) }, Ct);
        await OperateApiChecks.AddStoredAsync(
            api, OperateApiChecks.Runtime("ended", "0 12 * * *", start.AddDays(-2)) with { ActiveUntil = start.AddDays(-1), NextRunAt = null });

        var until = await PreviewAsync(api, Query("0 12 * * *", "utc", null, "until"));
        var from = await PreviewAsync(api, Query("0 12 * * *", "utc", null, "from"));
        var ended = await PreviewAsync(api, Query("0 12 * * *", "utc", null, "ended"));
        var unsaved = await PreviewAsync(api, Query("0 12 * * *", "utc", null));
        var everySecond = await PreviewAsync(api, Query("* * * * * *", "utc", null));

        Instants(until).Should().Equal([start.AddHours(12), start.AddDays(1).AddHours(12), start.AddDays(2).AddHours(12)], "ActiveUntil leaves three runs");
        Instants(until).Should().Equal(await api.Manager.GetNextOccurrencesAsync("until", 5, Ct), "the stored job lists the same runs");
        Instants(from).Should().Equal(Enumerable.Range(20, 5).Select(d => OperateApiChecks.At(2026, 11, d, 12)), "ActiveFrom moves the first run to the window's start");
        Instants(ended).Should().BeEmpty("the window has passed, so no run is left");
        ended.GetProperty("problem").ValueKind.Should().Be(JsonValueKind.Null, "no run left is no problem");
        Instants(unsaved).Should().HaveCount(5, "a schedule not saved has no window");
        Instants(everySecond).Should().Equal(Enumerable.Range(1, 5).Select(s => start.AddHours(9).AddSeconds(s)), "a schedule with more runs still previews five");
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    public async Task ANameNotStored_Is404WithoutQuotingIt_AndPreviewsNothing()
    {
        await using var api = await MemoryOperateApi.StartAsync();
        await api.Manager.AddAsync("stored", "0 * * * *", new SendWelcomeEmail("stored@example.com"), ct: Ct);

        var (status, mediaType, refused) = await GetAsync(api, "recurring/preview" + Query("0 9 * * *", "utc", null, "never-stored-job"));

        (status, mediaType).Should().Be((HttpStatusCode.NotFound, "application/problem+json"), refused.ToString());
        refused.GetProperty("detail").GetString().Should().Be(UnknownPreviewJob).And.NotContain("never-stored-job");
        refused.TryGetProperty("occurrences", out _).Should().BeFalse();
    }

    public static TheoryData<string, string> RefusedQueries => new()
    {
        { "?schedule=0%209%20*%20*%20*&timeMode=utc&limit=5", "does not take" },
        { "?schedule=0%209%20*%20*%20*&timeMode=utc&Schedule=x", "does not take" },
        { "?schedule=0%209%20*%20*%20*&schedule=0%2010%20*%20*%20*&timeMode=utc", "more than once" },
        { "?schedule=0%209%20*%20*%20*&timeMode=utc&timeMode=utc", "more than once" },
        { "?timeMode=utc", "no schedule" },
        { "?schedule=0%209%20*%20*%20*", "no timeMode" },
        { "?schedule=0%209%20*%20*%20*&timeMode=sometimes", "not utc or local" },
        { "?schedule=0%209%20*%20*%20*&timeMode=UTC", "not utc or local" },
        { "?schedule=0%209%07%20*%20*%20*&timeMode=utc", "control character" },
        { "?schedule=0%209%20*%20*%20*&timeMode=utc&name=%20padded", "white space" },
    };

    [Theory]
    [MemberData(nameof(RefusedQueries))]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-209")]
    public async Task AnUnknownRepeatedMissingOrMalformedParameter_Is400SayingWhat_WithoutQuotingIt(string query, string problem)
    {
        await using var api = await MemoryOperateApi.StartAsync();

        var (status, mediaType, refused) = await GetAsync(api, "recurring/preview" + query);

        (status, mediaType).Should().Be((HttpStatusCode.BadRequest, "application/problem+json"), refused.ToString());
        var detail = refused.GetProperty("detail").GetString()!;
        detail.Should().StartWith("The query").And.Contain(problem);
        detail.Should().NotContain("sometimes").And.NotContain("padded").And.NotContain("\n");
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    public async Task AViewer_AndAReadOnlyDashboard_MayPreview_AndAnAnonymousCallerMayNot()
    {
        await using var api = await MemoryOperateApi.StartAsync();
        var query = "recurring/preview" + Query("0 9 * * *", "local", "Europe/Berlin");

        var viewer = await GetAsync(api, query, OperateApi.Viewer);
        var readOnlyViewer = await GetAsync(api, query, OperateApi.Viewer, OperateApi.ReadOnlyPath);
        var readOnlyOperator = await GetAsync(api, query, OperateApi.Operator, OperateApi.ReadOnlyPath);
        using var anonymous = await api.App.GetAsync($"{OperateApi.Path}/api/{query}");

        viewer.Status.Should().Be(HttpStatusCode.OK, viewer.Body.ToString());
        foreach (var (status, _, body) in new[] { readOnlyViewer, readOnlyOperator })
        {
            status.Should().Be(HttpStatusCode.OK, "a preview changes nothing, so a read-only dashboard serves it");
            body.ToString().Should().Be(viewer.Body.ToString());
        }

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the preview needs view permission");
    }

    // ---- Helpers ----

    /// <summary>The preview's query string, each value percent-encoded; a null zone or name is left out.</summary>
    private static string Query(string schedule, string timeMode, string? timeZone, string? name = null)
    {
        var query = new StringBuilder("?schedule=").Append(Uri.EscapeDataString(schedule)).Append("&timeMode=").Append(Uri.EscapeDataString(timeMode));
        if (timeZone is not null)
        {
            query.Append("&timeZone=").Append(Uri.EscapeDataString(timeZone));
        }

        if (name is not null)
        {
            query.Append("&name=").Append(Uri.EscapeDataString(name));
        }

        return query.ToString();
    }

    /// <summary>The preview a viewer is answered with 200, after checking it carries its three properties.</summary>
    private static async Task<JsonElement> PreviewAsync(OperateApi api, string query)
    {
        var preview = await api.ReadAsync("recurring/preview" + query);
        preview.EnumerateObject().Select(p => p.Name).Should().Equal(["timeZone", "occurrences", "problem"], "a preview carries these and nothing else");
        preview.GetProperty("problem").ValueKind.Should().Be(JsonValueKind.Null, "the node evaluates {0}", query);
        Shown(preview).Should().HaveCountLessThanOrEqualTo(5, "a preview never shows more than five runs");
        return preview;
    }

    private static async Task<(HttpStatusCode Status, string? MediaType, JsonElement Body)> GetAsync(
        MemoryOperateApi api, string relative, Principal? principal = null, string path = OperateApi.Path)
    {
        using var response = await api.App.GetAsync($"{path}/api/{relative}", principal ?? OperateApi.Viewer);
        var text = await response.Content.ReadAsStringAsync(Ct);
        using var document = JsonDocument.Parse(text);
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, document.RootElement.Clone());
    }

    /// <summary>Make recurring of the welcome job, as the operator, through the launch endpoint.</summary>
    private static async Task<(HttpStatusCode Status, JsonElement Body)> LaunchAsync(OperateApi api, string name, string schedule, string timeMode, string? zone)
    {
        var body = new JsonObject
        {
            ["jobName"] = OperateApiChecks.WelcomeJob,
            ["payload"] = JsonNode.Parse(Payload),
            ["mode"] = "recurring",
            ["name"] = name,
            ["schedule"] = schedule,
            ["timeMode"] = timeMode,
            ["timeZone"] = zone,
        };
        var (status, _, text) = await api.PostAsync("launch", body.ToJsonString());
        using var document = JsonDocument.Parse(text);
        return (status, document.RootElement.Clone());
    }

    /// <summary>The previewed runs as the API wrote them.</summary>
    private static List<string> Shown(JsonElement preview) =>
        [.. preview.GetProperty("occurrences").EnumerateArray().Select(o => o.GetString()!)];

    /// <summary>The previewed runs, each with the offset it was written in.</summary>
    private static List<DateTimeOffset> Times(JsonElement preview) =>
        [.. Shown(preview).Select(o => DateTimeOffset.Parse(o, CultureInfo.InvariantCulture))];

    /// <summary>The previewed runs as UTC instants, as the manager gives occurrences.</summary>
    private static List<DateTimeOffset> Instants(JsonElement preview) => [.. Times(preview).Select(o => o.ToUniversalTime())];
}
