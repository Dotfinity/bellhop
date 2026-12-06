using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bellhop.Attributes;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.JobLinks;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.JobLinks;

/// <summary>
/// AddJobLink: what it refuses when registered, and the link a job's detail and stream show, computed from the job's
/// stored payload; no link, and a warning where the application should know, when the function returns none, throws,
/// the payload cannot be read, or the URL is not an absolute http or https URL or holds a [Sensitive] value. Lists and
/// HTTP jobs never carry one. In-memory store, one dashboard node with the sensitive jobs registered.
/// </summary>
public sealed class JobLinkTests
{
    private const string _orderText = "Open the order";
    private const string _dependsOnSensitive = "depends on a [Sensitive] member of the job's payload";
    private const string _containsSensitiveText = "contains text equal to the value of a [Sensitive] member of the job's payload";
    private const string _cannotReadWithout = "cannot be checked: the job cannot be read without its [Sensitive] members";
    private const string _accountText = "See the account";
    private const string _key = "lnk-key-4471";
    private const string _password = "lnk pw/9";
    private const long _account = 80466127753;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Registering ----

    public static TheoryData<string> RefusedArguments => ["a null text", "an empty text", "a blank text", "a text one over the limit", "a null function"];

    [Theory]
    [MemberData(nameof(RefusedArguments))]
    [Trait("Req", "REQ-318")]
    public async Task AddJobLink_RefusesATextThatIsMissingBlankOrTooLong_AndAMissingFunction(string refused)
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        await using var app = TestApp.Create("Development", a => dashboard = a.MapBellhopDashboard(TestApp.Path), b => b.AddSensitiveJobs(new SensitiveScript()), recordingStore: false);
        Func<OpenJob, Uri?> url = _ => null;

        var add = refused switch
        {
            "a null text" => () => dashboard!.AddJobLink(null!, url),
            "an empty text" => () => dashboard!.AddJobLink(string.Empty, url),
            "a blank text" => () => dashboard!.AddJobLink(" \t", url),
            "a text one over the limit" => () => dashboard!.AddJobLink(new string('t', BellhopDashboardConventionBuilder.MaxLinkTextLength + 1), url),
            _ => (Func<BellhopDashboardConventionBuilder>)(() => dashboard!.AddJobLink<OpenJob>("Open", null!)),
        };

        var thrown = add.Should().Throw<ArgumentException>(refused).Which;
        thrown.ParamName.Should().Be(refused == "a null function" ? "url" : "text");
        if (refused is "a null text" or "a null function")
        {
            thrown.Should().BeOfType<ArgumentNullException>();
        }

        dashboard!.AddJobLink(new string('t', BellhopDashboardConventionBuilder.MaxLinkTextLength), url).Should().BeSameAs(dashboard, "a text of exactly the limit is taken");
        BellhopDashboardConventionBuilder.MaxLinkTextLength.Should().Be(100);
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    public async Task AddJobLink_ForATypeThisNodeDoesNotRegister_ThrowsNamingTheTypeAndAddBellhop()
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        await using var app = TestApp.Create("Development", a => dashboard = a.MapBellhopDashboard(TestApp.Path), b => b.AddSensitiveJobs(new SensitiveScript()), recordingStore: false);

        var add = () => dashboard!.AddJobLink<SendWelcomeEmail>("Open the customer", _ => null);

        add.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{typeof(SendWelcomeEmail).FullName}*not registered*AddBellhop*AddJob<SendWelcomeEmail, ...>()*");
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    public async Task AddJobLink_TwiceForOneType_OnOneDashboard_Throws_ButAnotherDashboardMayLinkIt()
    {
        BellhopDashboardConventionBuilder? first = null;
        BellhopDashboardConventionBuilder? second = null;
        await using var app = TestApp.Create(
            "Development",
            a =>
            {
                second = a.MapBellhopDashboard("/other");
                return first = a.MapBellhopDashboard(TestApp.Path);
            },
            b => b.AddSensitiveJobs(new SensitiveScript()),
            recordingStore: false);
        first!.AddJobLink<OpenJob>(_orderText, _ => null);

        var again = () => first!.AddJobLink<OpenJob>("Again", _ => null);
        var elsewhere = () => second!.AddJobLink<OpenJob>("Elsewhere", _ => null);

        again.Should().Throw<InvalidOperationException>().WithMessage($"AddJobLink was called twice for the job type {typeof(OpenJob).FullName}*");
        elsewhere.Should().NotThrow("a job type has one link per dashboard");
        first!.AddJobLink<SensitiveJob>(_accountText, _ => null).Should().BeSameAs(first, "another type has a link of its own");
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    public async Task AddJobLink_ForTheBuiltInHttpJob_Throws()
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        await using var app = TestApp.Create("Development", a => dashboard = a.MapBellhopDashboard(TestApp.Path), b => b.AddClient().AddHttpJobs(), recordingStore: false);

        var add = () => dashboard!.AddJobLink<HttpRequestJob>("Open the hook", job => job.Url);

        add.Should().Throw<InvalidOperationException>().WithMessage($"{typeof(HttpRequestJob).FullName} is the built-in HTTP job, which gets no job link*");
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    public async Task AddJobLink_AfterTheNodeStarted_Throws()
    {
        BellhopDashboardConventionBuilder? dashboard = null;
        await using var app = TestApp.Create("Development", a => dashboard = a.MapBellhopDashboard(TestApp.Path), b => b.AddSensitiveJobs(new SensitiveScript()), recordingStore: false);
        await app.StartAsync();

        var add = () => dashboard!.AddJobLink<OpenJob>(_orderText, _ => null);

        add.Should().Throw<InvalidOperationException>().WithMessage("*configure it before the host starts*");
    }

    // ---- Showing ----

    [Fact]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "TECH-92")]
    public async Task JobsOfALinkedType_LinkWhereEachComputes_UnderItsNameOrAnAlias_WhileOtherTypesHttpJobsAndListsShowNone()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var seven = await OpenAsync(store, "order-7");
        var eight = await OpenAsync(store, "order 8");
        var aliased = await SensitiveAsync(store, "user", SensitiveJob.Alias);
        var unlinked = (await store.CreateJobAsync(new NewJob("send-welcome-email", "{\"Email\":\"ana@example.com\"}", "default"), "client", Ct)).JobId;
        var unregistered = (await store.CreateJobAsync(new NewJob("billing.unregistered", "{\"Name\":\"order-9\"}", "default"), "client", Ct)).JobId;
        var http = (await store.CreateJobAsync(new NewJob(HttpRequestJob.JobName, "{\"url\":\"https://api.example.com/hooks\"}", "default"), "client", Ct)).JobId;

        ShouldLink(await DetailAsync(app, seven), _orderText, "https://shop.example/orders/order-7");
        ShouldLink(await DetailAsync(app, eight), _orderText, "https://shop.example/orders/order%208");
        ShouldLink(await DetailAsync(app, aliased), _accountText, "https://bank.example/users/visible-user");
        foreach (var (id, what) in new[] { (unlinked, "a registered type without a link"), (unregistered, "a name this node does not register"), (http, "an HTTP job") })
        {
            (await DetailAsync(app, id)).GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, what);
        }

        using var list = await app.GetAsync($"{TestApp.Path}/api/jobs");
        var body = await list.Content.ReadAsStringAsync(Ct);
        using var page = JsonDocument.Parse(body);
        page.RootElement.GetProperty("jobs").EnumerateArray().Where(j => j.TryGetProperty("link", out _)).Should().BeEmpty("a list holds no payload, so no link");
        body.Should().NotContain("shop.example").And.NotContain("bank.example");
        LinkWarnings(app).Should().BeEmpty("every link was shown or none was registered");
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    public async Task AFunctionReturningNull_ShowsNoLink_AndLogsNothing()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var id = await OpenAsync(store, "none");

        (await DetailAsync(app, id)).GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null);

        LinkWarnings(app).Should().BeEmpty("returning no URL is the application's choice");
    }

    public static TheoryData<string> FailedLinks => ["the function throws", "the payload cannot be read"];

    [Theory]
    [MemberData(nameof(FailedLinks))]
    [Trait("Req", "REQ-318")]
    public async Task AFunctionThatThrows_OrAPayloadThatCannotBeRead_ShowsNoLink_TheRestOfThePage_AndWarnsOnceWithTheException(string why)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var id = why == "the function throws"
            ? await OpenAsync(store, "throws")
            : (await store.CreateJobAsync(new NewJob(nameof(OpenJob), "order-7 is not JSON", "default"), "client", Ct)).JobId;

        var detail = await DetailAsync(app, id);

        detail.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, why);
        detail.GetProperty("id").GetString().Should().Be(id.Value, "the page shows the rest of the job");
        var warning = app.Logged("DashboardJobLinkFailed").Should().ContainSingle(why).Subject;
        (warning.EventId.Id, warning.Level, warning.Value("JobName")).Should().Be((3017, LogLevel.Warning, (object?)nameof(OpenJob)));
        if (why == "the function throws")
        {
            warning.Value("ExceptionType").Should().Be(typeof(InvalidOperationException).FullName);
            warning.Exception.Should().BeOfType<InvalidOperationException>("nothing of the type is marked, so the application's exception is attached")
                .Which.Message.Should().Be("zq-thrown by the link");
        }
        else
        {
            warning.Value("ExceptionType").Should().Be(typeof(JobPayloadException).FullName);
            warning.Exception.Should().BeOfType<JobPayloadException>("the log carries why the payload could not be read");
        }

        app.Logged("DashboardJobLinkRefused").Should().BeEmpty();
    }

    public static TheoryData<string> NotHttpUrls =>
    [
        "zq-url/orders/7",
        "/zq-url/orders/7",
        "//zq-url.example/orders/7",
        "mailto:zq-url@example.com",
        "javascript:zqUrl()",
        "ftp://zq-url.example/orders/7",
        "file:///zq-url/orders/7",
        "data:text/html,zq-url",
    ];

    [Theory]
    [MemberData(nameof(NotHttpUrls))]
    [Trait("Req", "REQ-318")]
    public async Task AUrlThatIsNotAnAbsoluteHttpOrHttpsUrl_ShowsNoLink_AndIsRefusedWithAReason_ThatNeverQuotesIt(string url)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var id = await OpenAsync(store, "url:" + url);

        var (detail, body) = await DetailAndBodyAsync(app, id);

        detail.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, url);
        var refused = app.Logged("DashboardJobLinkRefused").Should().ContainSingle(url).Subject;
        (refused.EventId.Id, refused.Level).Should().Be((3018, LogLevel.Warning));
        refused.Value("Reason").Should().Be("is not an absolute http or https URL");
        app.Logged("DashboardJobLinkFailed").Should().BeEmpty();
        LogTexts(app).Should().NotContain(t => t.Contains("zq-url", StringComparison.OrdinalIgnoreCase) || t.Contains("zqUrl", StringComparison.Ordinal), "no log quotes the URL");
        body.Should().Contain("\"link\":null");
    }

    public static TheoryData<string> SensitiveUrls => ["raw key", "escaped password", "number"];

    [Theory]
    [MemberData(nameof(SensitiveUrls))]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "INV-124")]
    public async Task AUrlHoldingASensitiveValue_RawOrEscaped_ShowsNoLink_InTheDetailOrTheStream_AndIsRefused(string label)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var id = await SensitiveAsync(store, label, SensitiveJob.StoredName);

        var (detail, body) = await DetailAndBodyAsync(app, id);
        await using var stream = await app.OpenJobStreamAsync(id);
        var job = await stream.NextEventAsync("job");

        detail.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, label);
        job.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, "the stream shows no link either ({0})", label);
        string[] secrets = [_key, _password, Uri.EscapeDataString(_password), _account.ToString(CultureInfo.InvariantCulture)];
        SecretScan.Find(ResponseTexts.Of(body) + ResponseTexts.Of(job.GetRawText()), secrets).Should().BeEmpty("no [Sensitive] value is shown ({0})", label);
        var refused = app.Logged("DashboardJobLinkRefused");
        refused.Should().HaveCount(2, "the detail and the stream's open each computed the link").And.OnlyContain(
            e => e.EventId.Id == 3018 && (string?)e.Value("Reason") == _dependsOnSensitive);
        SecretScan.Find(string.Join('\n', LogTexts(app)), secrets).Should().BeEmpty("nor is one logged ({0})", label);
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "INV-124")]
    public async Task AUrlHoldingASensitiveValue_FormEncodedWithPlusForSpace_ShowsNoLink_AndIsRefused()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var id = await SensitiveAsync(store, "form-encoded password", SensitiveJob.StoredName);

        var (detail, body) = await DetailAndBodyAsync(app, id);

        detail.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, "the URL holds the password as lnk+pw%2F9");
        body.Should().NotContain(WebUtility.UrlEncode(_password));
        app.Logged("DashboardJobLinkRefused").Should().ContainSingle().Which.Value("Reason").Should().Be(_dependsOnSensitive);
    }

    /// <summary>A URL computed from a [Sensitive] value in a form no search for the value finds, or that is computed anew on each call.</summary>
    public static TheoryData<string> UrlsTheValuesShape => ["base64 key", "sha256 password", "throws without values", "a different url on each call"];

    [Theory]
    [MemberData(nameof(UrlsTheValuesShape))]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "INV-124")]
    public async Task AUrlThatDependsOnASensitiveValue_InAnyForm_OrChangesFromCallToCall_ShowsNoLink_AndIsRefused_WithoutLoggingTheFunctionsException(string label)
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var id = await SensitiveAsync(store, label, SensitiveJob.StoredName);

        var (detail, body) = await DetailAndBodyAsync(app, id);
        await using var stream = await app.OpenJobStreamAsync(id);
        var job = await stream.NextEventAsync("job");

        detail.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, label);
        job.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, "the stream shows no link either ({0})", label);
        app.Logged("DashboardJobLinkRefused").Should().HaveCount(2, "the detail and the stream's open each refused it ({0})", label).And.OnlyContain(
            e => e.EventId.Id == 3018 && (string?)e.Value("Reason") == _dependsOnSensitive);
        app.Logged("DashboardJobLinkFailed").Should().BeEmpty("a function that cannot compute the URL without the values is refused, not failed ({0})", label);
        string[] forms = [_key, _password, Base64(_key), Sha256(_password), Sha256(_password).ToUpperInvariant(), "zq-no-key"];
        SecretScan.Find(ResponseTexts.Of(body) + ResponseTexts.Of(job.GetRawText()) + string.Join('\n', LogTexts(app)), forms)
            .Should().BeEmpty("no form of the value, nor the function's exception, is shown or logged ({0})", label);
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "INV-124")]
    public async Task AFunctionThatThrowsQuotingASensitiveValue_ForATypeWithMarkedMembers_IsWarnedOfWithItsTypeOnly_AndTheValueIsLoggedNowhere()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var id = await SensitiveAsync(store, "throws quoting the key", SensitiveJob.StoredName);

        var (detail, body) = await DetailAndBodyAsync(app, id);

        detail.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null);
        var failed = app.Logged("DashboardJobLinkFailed").Should().ContainSingle("the detail computed the link once").Subject;
        (failed.EventId.Id, failed.Level, failed.Value("JobName")).Should().Be((3017, LogLevel.Warning, (object?)SensitiveJob.StoredName));
        failed.Value("ExceptionType").Should().Be(typeof(InvalidOperationException).FullName, "the exception's type is given");
        failed.Exception.Should().BeNull("its message may quote a [Sensitive] value, so the exception is not attached");
        failed.Message.Should().EndWith($"with {typeof(InvalidOperationException).FullName}.");
        app.Logged("DashboardJobLinkRefused").Should().BeEmpty("the function threw on the job as stored");

        await using (var stream = await app.OpenJobStreamAsync(id))
        {
            var job = await stream.NextEventAsync("job");
            job.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null);
            body += job.GetRawText();
        }

        app.Logged("DashboardJobLinkFailed").Should().HaveCount(2, "the stream's open computed it once more").And.OnlyContain(e => e.Exception == null);
        string[] secrets = [_key, _password, Uri.EscapeDataString(_password)];
        SecretScan.Find(string.Join('\n', LogTexts(app)), secrets).Should().BeEmpty("no log entry's message, values or exception holds the value");
        SecretScan.Find(ResponseTexts.Of(body), secrets).Should().BeEmpty("nor does the response or the stream");
        app.Logs.Entries.Should().NotBeEmpty("the scan above read what the app logged");
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "INV-124")]
    public async Task ATypeThatCannotBeBuiltWithoutItsSensitiveMember_ShowsNoLink_AndIsRefusedAsUncheckable_WithNothingOfThePayloadLogged()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var id = (await store.CreateJobAsync(new NewJob(nameof(TokenJob), "{\"Order\":\"o-17\",\"Token\":\"zq-token-5521\"}", "default"), "client", Ct)).JobId;

        var (detail, body) = await DetailAndBodyAsync(app, id);

        detail.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, "the job cannot be read without its [Sensitive] member, so the URL cannot be checked");
        var refused = app.Logged("DashboardJobLinkRefused").Should().ContainSingle().Subject;
        (refused.EventId.Id, refused.Level, refused.Value("JobName")).Should().Be((3018, LogLevel.Warning, (object?)nameof(TokenJob)));
        refused.Value("Reason").Should().Be(_cannotReadWithout);
        refused.Exception.Should().BeNull();
        app.Logged("DashboardJobLinkFailed").Should().BeEmpty("the stored payload was read; the type's own rules refuse the one without the values");
        body.Should().NotContain("zq-token-5521");
        LogTexts(app).Should().NotContain(t => t.Contains("zq-token-5521", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "INV-124")]
    public async Task ATypeWithSensitiveMembers_WhoseUrlUsesOnlyItsOtherMembers_ShowsItsLink_InTheDetailAndTheStream()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var id = await SensitiveAsync(store, "user", SensitiveJob.StoredName);

        var detail = await DetailAsync(app, id);
        await using var stream = await app.OpenJobStreamAsync(id);

        ShouldLink(detail, _accountText, "https://bank.example/users/visible-user");
        ShouldLink(await stream.NextEventAsync("job"), _accountText, "https://bank.example/users/visible-user");
        LinkWarnings(app).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "INV-124")]
    public async Task AUrlOfOtherMembersOnly_ThatHoldsAShortSensitiveValuesTextByChance_ShowsNoLink_AndIsRefusedForItsText()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store);
        var payload = JsonSerializer.Serialize(new SensitiveJob("user", "visible-name", _key, 42, new SensitiveLogin("user-42", _password)));
        var id = (await store.CreateJobAsync(new NewJob(SensitiveJob.StoredName, payload, "default"), "client", Ct)).JobId;

        var (detail, body) = await DetailAndBodyAsync(app, id);

        detail.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, "the URL holds 42, the account number's text, although it was computed from the user alone");
        var refused = app.Logged("DashboardJobLinkRefused").Should().ContainSingle().Subject;
        (refused.EventId.Id, refused.Level, refused.Value("Reason")).Should().Be((3018, LogLevel.Warning, (object?)_containsSensitiveText));
        body.Should().NotContain("bank.example");
        app.Logged("DashboardJobLinkFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "INV-124")]
    public async Task ALinkThatCannotBeShown_IsWarnedOfOncePerTypeEventAndCause_ThenLoggedAtDebug_UntilAMinuteHasPassed()
    {
        var clock = new FakeTimeProvider(JobNode.Start);
        var store = new InMemoryJobStore(clock);
        await using var app = await StartAsync(store, clock: clock);
        var throws = await OpenAsync(store, "throws");
        var unreadable = (await store.CreateJobAsync(new NewJob(nameof(OpenJob), "not JSON", "default"), "client", Ct)).JobId;
        var notHttp = await OpenAsync(store, "url:mailto:ops@example.com");
        var sensitiveThrows = await SensitiveAsync(store, "throws quoting the key", SensitiveJob.StoredName);
        var dependsOn = await SensitiveAsync(store, "raw key", SensitiveJob.StoredName);

        await DetailAsync(app, throws);
        await DetailAsync(app, throws);
        clock.Advance(JobLinkWarnings.RepeatedWarningInterval - TimeSpan.FromTicks(1));
        await DetailAsync(app, throws);

        Levels(app, "DashboardJobLinkFailed").Should().Equal(
            [LogLevel.Warning, LogLevel.Debug, LogLevel.Debug], "a repeat within a minute of the warning is logged at Debug");

        clock.Advance(TimeSpan.FromTicks(1));
        await DetailAsync(app, throws);
        await DetailAsync(app, throws);

        Levels(app, "DashboardJobLinkFailed").Should().Equal(
            [LogLevel.Warning, LogLevel.Debug, LogLevel.Debug, LogLevel.Warning, LogLevel.Debug], "a minute after the warning, the next is a warning again");
        app.Logged("DashboardJobLinkFailed").Should().OnlyContain(e => e.EventId.Id == 3017 && (string?)e.Value("ExceptionType") == typeof(InvalidOperationException).FullName);

        foreach (var (id, eventName, what) in new[]
        {
            (unreadable, "DashboardJobLinkFailed", "the same type and event, for another cause"),
            (sensitiveThrows, "DashboardJobLinkFailed", "the same event and cause, for another type"),
            (notHttp, "DashboardJobLinkRefused", "the same type, for another event"),
            (dependsOn, "DashboardJobLinkRefused", "another type and reason"),
        })
        {
            var before = app.Logged(eventName).Count;

            await DetailAsync(app, id);
            await DetailAsync(app, id);

            Levels(app, eventName).Skip(before).Should().Equal([LogLevel.Warning, LogLevel.Debug], "{0} has a warning of its own, then Debug", what);
        }
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "INV-124")]
    public async Task AJobWhoseSensitiveValuesCannotBeToldApart_ShowsNoLink_AndIsRefused_AsItsUrlCannotBeChecked()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        await using var app = await StartAsync(store, b => b.Services.AddSingleton<IJobSerializer>(new KeyValueJobSerializer()));
        var id = (await store.CreateJobAsync(
            new NewJob(SensitiveJob.StoredName, $"Label=user;Name=visible-name;ApiKey={_key};Account={_account};User=visible-user;Password={_password}", "default"),
            "client",
            Ct)).JobId;

        var detail = await DetailAsync(app, id);

        detail.GetProperty("link").ValueKind.Should().Be(JsonValueKind.Null, "the payload is read, but not as JSON, so the URL cannot be checked for its values");
        detail.GetProperty("payload").GetString().Should().StartWith("(not shown", "the masking is withheld, which is the case under test");
        var refused = app.Logged("DashboardJobLinkRefused").Should().ContainSingle().Subject;
        refused.Value("Reason").Should().Be("cannot be checked for [Sensitive] values: the job's payload cannot be read for them");
        app.Logged("DashboardJobLinkFailed").Should().BeEmpty("the payload was read");
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    [Trait("Req", "REQ-316")]
    public async Task TheStreamsJobEvent_CarriesTheDetailsLink_ComputedOncePerOpen_NotOnEveryTick()
    {
        var calls = 0;
        await using var app = await OverviewApp.StartAsync(
            b => b.AddClient().AddSensitiveJobs(new SensitiveScript()),
            protect: d => d.AddJobLink<OpenJob>(_orderText, job =>
            {
                Interlocked.Increment(ref calls);
                return new Uri($"https://shop.example/orders/{job.Name}");
            }));
        var id = (await app.Memory.CreateJobAsync(new NewJob(nameof(OpenJob), JsonSerializer.Serialize(new OpenJob("l", "order-7", "k")), "default"), "client", Ct)).JobId;
        var run = (await app.Memory.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromDays(1), Ct)).Claimed!;
        await using var stream = await app.App.OpenJobStreamAsync(id);

        var job = await stream.NextEventAsync("job");
        await stream.NextEventAsync("log");

        ShouldLink(job, _orderText, "https://shop.example/orders/order-7");
        Volatile.Read(ref calls).Should().Be(1, "the stream computed the link when it opened");
        var reads = app.Store.JobReads;
        (await app.Memory.SetJobProgressAsync(id, run.LeaseToken, 0.5, "half", Ct)).Should().BeTrue();
        var next = stream.NextEventAsync("job");
        await Eventually.Async(() => next.IsCompleted, "the stream sends the job again", () => app.Clock.Advance(app.PollInterval));
        var resent = await next;
        await Eventually.Async(() => app.Store.JobReads >= reads + 9, "more ticks read the job", () => app.Clock.Advance(app.PollInterval));

        ShouldLink(resent, _orderText, "https://shop.example/orders/order-7");
        Volatile.Read(ref calls).Should().Be(1, "the payload never changes, so the link is computed once per stream, not on each tick");
        ShouldLink(await DetailAsync(app.App, id), _orderText, "https://shop.example/orders/order-7");
        Volatile.Read(ref calls).Should().Be(2, "each detail request computes it");
    }

    private static async Task<TestApp> StartAsync(InMemoryJobStore store, Action<BellhopBuilder>? configure = null, TimeProvider? clock = null)
    {
        var visits = 0;
        var app = TestApp.Create(
            "Development",
            a => a.MapBellhopDashboard(TestApp.Path)
                .AddJobLink<OpenJob>(_orderText, job => job.Name switch
                {
                    "none" => null,
                    "throws" => throw new InvalidOperationException("zq-thrown by the link"),
                    _ when job.Name.StartsWith("url:", StringComparison.Ordinal) => new Uri(job.Name[4..], UriKind.RelativeOrAbsolute),
                    _ => new Uri($"https://shop.example/orders/{Uri.EscapeDataString(job.Name)}"),
                })
                .AddJobLink<SensitiveJob>(_accountText, job => job.Label switch
                {
                    "raw key" => new Uri($"https://bank.example/accounts?key={job.ApiKey}"),
                    "escaped password" => new Uri($"https://bank.example/sessions/{Uri.EscapeDataString(job.Login.Password)}"),
                    "number" => new Uri($"https://bank.example/accounts/{job.AccountNumber}"),
                    "form-encoded password" => new Uri($"https://bank.example/sessions?p={WebUtility.UrlEncode(job.Login.Password)}"),
                    "base64 key" => new Uri($"https://bank.example/keys/{Base64(job.ApiKey ?? string.Empty)}"),
                    "sha256 password" => new Uri($"https://bank.example/sessions/{Sha256(job.Login.Password ?? string.Empty)}"),
                    "throws without values" => job.ApiKey is null
                        ? throw new InvalidOperationException($"zq-no-key for {job.Name}")
                        : new Uri("https://bank.example/accounts/current"),
                    "throws quoting the key" => throw new InvalidOperationException($"the key {job.ApiKey} of {job.Login.Password} was refused"),
                    "a different url on each call" => new Uri($"https://bank.example/visits/{Interlocked.Increment(ref visits)}"),
                    _ => new Uri($"https://bank.example/users/{Uri.EscapeDataString(job.Login.User)}"),
                })
                .AddJobLink<TokenJob>(_orderText, job => new Uri($"https://shop.example/tokens/{job.Order}")),
            b =>
            {
                b.UseStore(store).AddClient().AddSensitiveJobs(new SensitiveScript()).AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>()
                    .AddJob<TokenJob, NoopHandler<TokenJob>>();
                configure?.Invoke(b);
            },
            (services, _) =>
            {
                // Before AddBellhop, which only adds a clock when none is registered.
                if (clock is not null)
                {
                    services.AddSingleton(clock);
                }
            },
            recordingStore: false);
        await app.StartAsync();
        return app;
    }

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static async Task<JobId> OpenAsync(InMemoryJobStore store, string name) =>
        (await store.CreateJobAsync(new NewJob(nameof(OpenJob), JsonSerializer.Serialize(new OpenJob("open", name, "open-key")), "default"), "client", Ct)).JobId;

    private static async Task<JobId> SensitiveAsync(InMemoryJobStore store, string label, string storedName) =>
        (await store.CreateJobAsync(
            new NewJob(storedName, JsonSerializer.Serialize(new SensitiveJob(label, "visible-name", _key, _account, new SensitiveLogin("visible-user", _password))), "default"),
            "client",
            Ct)).JobId;

    private static void ShouldLink(JsonElement detail, string text, string url)
    {
        var link = detail.GetProperty("link");
        link.EnumerateObject().Select(p => p.Name).Should().Equal(["text", "url"], "a link carries these and nothing else");
        (link.GetProperty("text").GetString(), link.GetProperty("url").GetString()).Should().Be((text, url));
    }

    private static async Task<JsonElement> DetailAsync(TestApp app, JobId id) => (await DetailAndBodyAsync(app, id)).Detail;

    private static async Task<(JsonElement Detail, string Body)> DetailAndBodyAsync(TestApp app, JobId id)
    {
        using var response = await app.GetAsync($"{TestApp.Path}/api/jobs/{Uri.EscapeDataString(id.Value)}");
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return (document.RootElement.Clone(), body);
    }

    private static List<LogLevel> Levels(TestApp app, string eventName) => [.. app.Logged(eventName).Select(e => e.Level)];

    private static List<LogEntry> LinkWarnings(TestApp app) => [.. app.Logged("DashboardJobLinkFailed"), .. app.Logged("DashboardJobLinkRefused")];

    /// <summary>Every message and structured value the app logged, exceptions included.</summary>
    private static List<string> LogTexts(TestApp app) =>
    [
        .. app.Logs.Entries.SelectMany(e => new[] { e.Message, e.Exception?.ToString() ?? "" }
            .Concat((e.State ?? new Dictionary<string, object?>()).Values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""))),
    ];

    /// <summary>
    /// A job whose constructor refuses a missing [Sensitive] member, so a job cannot be read from a payload without it: the
    /// serializer reads a missing member as its default, [JsonRequired] or not.
    /// </summary>
    public sealed class TokenJob : IJob
    {
        public TokenJob(string order, string token)
        {
            Order = order;
            Token = token ?? throw new ArgumentNullException(nameof(token), "A token job needs its token.");
        }

        public string Order { get; }

        [Sensitive]
        public string Token { get; }
    }

    /// <summary>
    /// A serializer that writes <see cref="SensitiveJob"/> as semicolon-separated key=value pairs rather than JSON, so its
    /// payload is read but cannot be masked.
    /// </summary>
    private sealed class KeyValueJobSerializer : IJobSerializer
    {
        public string Serialize(object job, Type jobType) =>
            job is SensitiveJob s
                ? $"Label={s.Label};Name={s.Name};ApiKey={s.ApiKey};Account={s.AccountNumber};User={s.Login.User};Password={s.Login.Password}"
                : throw new NotSupportedException($"{jobType} is not written by this serializer.");

        public object? Deserialize(string payload, Type jobType)
        {
            if (jobType != typeof(SensitiveJob))
            {
                throw new NotSupportedException($"{jobType} is not read by this serializer.");
            }

            var values = payload.Split(';').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
            return new SensitiveJob(
                values["Label"], values["Name"], values["ApiKey"], long.Parse(values["Account"], CultureInfo.InvariantCulture), new SensitiveLogin(values["User"], values["Password"]));
        }
    }
}
