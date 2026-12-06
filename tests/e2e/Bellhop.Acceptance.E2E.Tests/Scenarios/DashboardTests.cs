using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bellhop.Dashboard.Tests.Browser;
using Bellhop.Jobs;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The full dashboard during the scenario run, per store, on the run's dashboard node: every page shows the run; Admins,
/// Operators and Viewers get what their roles grant, and a viewer cannot launch; an API key is created, used and revoked,
/// and one past its expiry is refused; a basic-auth user signs in, and a lockout does not block an API key; a launch
/// from the page runs; a production dashboard without authorization does not start; and on Redis an operator
/// acknowledges a FLUSHALL on the page. Most of it goes through the dashboard's JSON API, as a script would; the pages,
/// the launch and the acknowledgement through the browser.
/// </summary>
public sealed partial class DashboardTests(DemoApps apps, BrowserFixture browser)
{
    // A reset pauses claims for one lease, and a worker detects it at its next heartbeat, on a machine that may be loaded.
    private static readonly TimeSpan _recoveryTimeout = TimeSpan.FromSeconds(120);

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "REQ-306")]
    [Trait("Req", "INV-300")]
    [Trait("Req", "INV-301")]
    [Trait("Req", "SCN-303")]
    [Trait("Req", "REQ-305")]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-338")]
    [Trait("Req", "REQ-340")]
    [Trait("Req", "SCN-306")]
    [Trait("Req", "SCN-307")]
    [Trait("Req", "INV-308")]
    [Trait("Req", "REQ-303")]
    [Trait("Req", "REQ-304")]
    [Trait("Req", "SCN-310")]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "SCN-300")]
    [Trait("Req", "REQ-301")]
    [Trait("Req", "REQ-525")]
    public async Task TheFullDashboard_ShowsTheRun_AndItsAccessRulesLaunchesAndKeysHold(ScenarioStore store)
    {
        await using var run = await ScenarioDashboardRun.StartAsync(apps, store, "scenario-dashboard");
        var cluster = run.Cluster;
        var record = cluster.Record;
        await using var context = await run.NewContextAsync(browser, new BrowserNewContextOptions { ViewportSize = new ViewportSize { Width = 1440, Height = 900 } });
        using var admin = cluster.DashboardClient(cluster.AdminToken);
        var secrets = new List<string> { run.Password };

        foreach (var url in await run.PagesAsync(context))
        {
            var fragment = new Uri(url).Fragment;
            await record.StepAsync($"Page {fragment}", "REQ-36: the page of the full dashboard loads live and shows the run", async observed =>
            {
                var page = await DashboardBrowser.OpenAsync(context, url);
                try
                {
                    observed.Add(await ShowsTheRunAsync(page, fragment, run));
                }
                finally
                {
                    await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(cluster.Records, $"page-{Slug(fragment)}.png"), FullPage = true });
                    await page.CloseAsync();
                }
            });
        }

        await record.StepAsync(
            "Roles: Admin, Operator and Viewer",
            "REQ-306, INV-300, INV-301, SCN-303: Admins and Operators operate, Viewers only view; a viewer's launch and trigger are 403 and nothing is launched; no token is 401",
            async observed =>
            {
                using var operatorClient = cluster.DashboardClient(cluster.OperatorToken);
                using var viewer = cluster.DashboardClient(cluster.ViewerToken);
                using var anonymous = cluster.DashboardClient(token: null);
                foreach (var (who, http, permission) in new[] { ("Admin", admin, "operate"), ("Operator", operatorClient, "operate"), ("Viewer", viewer, "view") })
                {
                    var (status, body) = await ScenarioDashboardRun.SendAsync(http, HttpMethod.Get, "api/access");
                    observed.Add($"{who}: GET access {(int)status} {body}");
                    status.Should().Be(HttpStatusCode.OK);
                    Read(body, "permission").Should().Be(permission);
                }

                var launch = await ScenarioDashboardRun.SendAsync(viewer, HttpMethod.Post, "api/launch", Launch("viewer-launch"));
                var trigger = await ScenarioDashboardRun.SendAsync(viewer, HttpMethod.Post, "api/recurring/trigger", new { name = ScenarioDashboardRun.Recurring });
                var limit = await ScenarioDashboardRun.SendAsync(operatorClient, HttpMethod.Post, "api/throttles/max", new { key = "operator-key", max = 2 });
                var unsigned = await ScenarioDashboardRun.SendAsync(anonymous, HttpMethod.Get, "api/overview");
                var (_, launches) = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Get, "api/launches");
                observed.Add($"Viewer: POST launch {(int)launch.Status}, POST recurring/trigger {(int)trigger.Status}; Operator: POST throttles/max {(int)limit.Status} {limit.Body}; " +
                    $"no token: GET overview {(int)unsigned.Status}");
                launch.Status.Should().Be(HttpStatusCode.Forbidden, "a viewer cannot launch: {0}", launch.Body);
                trigger.Status.Should().Be(HttpStatusCode.Forbidden, "a viewer cannot trigger: {0}", trigger.Body);
                limit.Status.Should().Be(HttpStatusCode.OK, "an operator changes a limit");
                unsigned.Status.Should().Be(HttpStatusCode.Unauthorized);
                launches.Should().NotContain("acceptance-viewer", "the viewer's launch was not made");

                // The launch page, as the viewer sees it: the form is there, its launch is not offered.
                await using var viewing = await run.NewContextAsync(browser, token: cluster.ViewerToken);
                var page = await DashboardBrowser.OpenAsync(viewing, run.Dashboard + "#/launch");
                await Expect(page.GetByTestId("launch-submit")).ToHaveAttributeAsync("aria-disabled", "true");
                var note = await page.GetByTestId("operate-note").First.InnerTextAsync();
                observed.Add($"the viewer's launch page: Launch is disabled, \"{note}\"");
                await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(cluster.Records, "viewer-launch.png"), FullPage = true });
                cluster.Runs().Should().NotContain(r => r.Tag == "viewer-launch");
            });

        await record.StepAsync(
            "Launch a job from the dashboard",
            "REQ-320: Run now on the launch page enqueues the job with the form's payload and the Admin's name; a worker runs it",
            async observed =>
            {
                var page = await DashboardBrowser.OpenAsync(context, run.Dashboard + "#/launch");
                await page.Locator("#launch-job-type").SelectOptionAsync("scenario-step");
                var form = page.GetByTestId("launch-form");
                await form.Locator("[data-field] input").First.FillAsync("launched-from-page");
                await Expect(page.GetByTestId("launch-mode-now")).ToBeCheckedAsync();
                await page.GetByTestId("launch-submit").ClickAsync();
                var result = page.GetByTestId("launch-result");
                await Expect(result).ToBeVisibleAsync(DashboardBrowser.Visible);
                var href = await result.Locator("a").First.GetAttributeAsync("href") ?? "";
                var job = href[(href.LastIndexOf('/') + 1)..];
                var finished = await cluster.Client.UntilFinishedAsync(job);
                await Expect(page.GetByTestId("launches-table").Locator("tbody tr").First.GetByTestId("launched-by")).ToHaveTextAsync("acceptance-admin");
                observed.Add($"launched job {job}: \"{await result.InnerTextAsync()}\"; {finished.State}; runs {cluster.RunsOf(job)}");
                await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(cluster.Records, "launched.png"), FullPage = true });
                await page.CloseAsync();
                finished.State.Should().Be(JobState.Succeeded);
                cluster.Runs().Should().Contain(r => r.Job == job && r.Tag == "launched-from-page", "a worker ran the launched job with the form's payload");
            });

        await record.StepAsync(
            "API key: create, use, revoke",
            "REQ-337, REQ-340, REQ-305, SCN-306, REQ-338: an Admin creates an operate key expiring in 90 days; it authenticates as apikey:ci-script and launches; it cannot create a key; once revoked it is 401",
            async observed =>
            {
                var (created, body) = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Post, "api/keys/create", new { name = "ci-script", scope = "operate" });
                created.Should().Be(HttpStatusCode.OK, "{0}", body);
                var key = Read(body, "key");
                secrets.Add(key);
                var expiresAt = DateTimeOffset.Parse(Read(body, "expiresAt"), CultureInfo.InvariantCulture);
                var access = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Get, "api/access", apiKey: key);
                var launched = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Post, "api/launch", Launch("key-launch"), key);
                var minted = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Post, "api/keys/create", new { name = "minted-by-key", scope = "view" }, key);
                observed.Add($"created ci-script, {key[..8]}…, expiring {expiresAt:O}; with it: GET access {(int)access.Status} {access.Body}; " +
                    $"POST launch {(int)launched.Status}; POST keys/create {(int)minted.Status}");
                // Not MatchRegex: its failure message would put the key in the record.
                Regex.IsMatch(key, "^bellhop_[0-9a-f]{64}$").Should().BeTrue("a key is bellhop_ and 64 hexadecimal digits");
                expiresAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(90), TimeSpan.FromMinutes(5));
                access.Status.Should().Be(HttpStatusCode.OK);
                Read(access.Body, "principal").Should().Be("apikey:ci-script");
                Read(access.Body, "permission").Should().Be("operate");
                launched.Status.Should().Be(HttpStatusCode.OK, "{0}", launched.Body);
                minted.Status.Should().Be(HttpStatusCode.Forbidden, "a key never creates a key");
                var job = Read(launched.Body, "jobId");
                (await cluster.Client.UntilFinishedAsync(job)).State.Should().Be(JobState.Succeeded);
                (await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Get, "api/launches")).Body.Should().Contain("apikey:ci-script");

                var revoked = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Post, "api/keys/revoke", new { name = "ci-script" });
                var after = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Get, "api/access", apiKey: key);
                var (_, keys) = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Get, "api/keys");
                observed.Add($"launched job {job}, which ran: {cluster.RunsOf(job)}; POST keys/revoke {(int)revoked.Status} {revoked.Body}; then GET access {(int)after.Status}; keys {keys}");
                revoked.Status.Should().Be(HttpStatusCode.OK);
                after.Status.Should().Be(HttpStatusCode.Unauthorized);
                keys.Should().MatchRegex("\"name\":\"ci-script\"[^}]*\"state\":\"revoked\"");
            });

        await record.StepAsync(
            "An expired API key",
            "SCN-307, INV-308: a key created to expire a few seconds later authenticates until then and is 401 once its expiry has passed, by the real clock",
            async observed =>
            {
                var expiry = DateTimeOffset.UtcNow.AddSeconds(8);
                var (created, body) = await ScenarioDashboardRun.SendAsync(
                    admin, HttpMethod.Post, "api/keys/create", new { name = "short-lived", scope = "view", expiresAt = expiry.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) });
                created.Should().Be(HttpStatusCode.OK, "{0}", body);
                var key = Read(body, "key");
                secrets.Add(key);
                var before = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Get, "api/access", apiKey: key);
                var wait = expiry - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, AcceptanceRun.Ct);
                }

                var expired = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Get, "api/queues", apiKey: key);
                var (_, keys) = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Get, "api/keys");
                observed.Add($"short-lived, expiring {Read(body, "expiresAt")}: before it GET access {(int)before.Status}; after it GET queues {(int)expired.Status} {expired.Body}; keys {keys}");
                before.Status.Should().Be(HttpStatusCode.OK, "the key authenticates before its expiry");
                expired.Status.Should().Be(HttpStatusCode.Unauthorized, "the key is refused once its expiry has passed");
                keys.Should().MatchRegex("\"name\":\"short-lived\"[^}]*\"state\":\"expired\"");
            });

        string? officeKey = null;
        await record.StepAsync(
            "Basic authentication: sign in",
            "REQ-303: on the dashboard at /basic, the configured users sign in with their passwords, olga with operate and vic with view, in the browser too; olga creates an API key",
            async observed =>
            {
                using var olga = run.BasicClient(ScenarioDashboardRun.Operator);
                using var vic = run.BasicClient(ScenarioDashboardRun.Viewer);
                var olgaAccess = await ScenarioDashboardRun.SendAsync(olga, HttpMethod.Get, "api/access");
                var vicAccess = await ScenarioDashboardRun.SendAsync(vic, HttpMethod.Get, "api/access");
                var (created, body) = await ScenarioDashboardRun.SendAsync(olga, HttpMethod.Post, "api/keys/create", new { name = "ci-office", scope = "operate", expiresAt = "never" });
                observed.Add($"olga: GET access {(int)olgaAccess.Status} {olgaAccess.Body}; vic: {(int)vicAccess.Status} {vicAccess.Body}; olga POST keys/create {(int)created}");
                olgaAccess.Status.Should().Be(HttpStatusCode.OK);
                Read(olgaAccess.Body, "principal").Should().Be(ScenarioDashboardRun.Operator);
                Read(olgaAccess.Body, "permission").Should().Be("operate");
                Read(vicAccess.Body, "permission").Should().Be("view");
                created.Should().Be(HttpStatusCode.OK, "{0}", body);
                officeKey = Read(body, "key");
                secrets.Add(officeKey);

                await using var signedIn = await browser.NewContextAsync(new BrowserNewContextOptions
                {
                    HttpCredentials = new HttpCredentials { Username = ScenarioDashboardRun.Operator, Password = run.Password },
                });
                var page = await DashboardBrowser.OpenAsync(signedIn, run.BasicDashboard.ToString());
                await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(cluster.Records, "basic-signed-in.png"), FullPage = true });
                observed.Add($"the browser signed in as olga and the overview loaded at {page.Url}");
                await page.CloseAsync();
            });

        await record.StepAsync(
            "Basic authentication: a lockout does not block API keys",
            "REQ-304, SCN-310: after MaxFailedLogins (5) wrong passwords olga's right password is refused (3023), while the office's operate key from the same address still authenticates as apikey:ci-office and launches",
            async observed =>
            {
                officeKey.Should().NotBeNull("the sign-in step created the office's key");
                using var wrong = run.BasicClient(ScenarioDashboardRun.Operator, "not-the-password");
                var failures = new List<int>();
                for (var i = 0; i < 5; i++)
                {
                    failures.Add((int)(await ScenarioDashboardRun.SendAsync(wrong, HttpMethod.Get, "api/access")).Status);
                }

                using var olga = run.BasicClient(ScenarioDashboardRun.Operator);
                var locked = await ScenarioDashboardRun.SendAsync(olga, HttpMethod.Get, "api/access");
                var lockout = await cluster.Client.WaitForEventAsync(3023, "logs the lockout");
                var keyAccess = await ScenarioDashboardRun.SendAsync(olga, HttpMethod.Get, "api/access", apiKey: officeKey);
                var keyLaunch = await ScenarioDashboardRun.SendAsync(olga, HttpMethod.Post, "api/launch", Launch("office-key-launch"), officeKey);
                observed.Add($"wrong passwords: {string.Join(" ", failures)}; then the right one: {(int)locked.Status}; {cluster.Client.Name} logged 3023 \"{lockout.Message}\"; " +
                    $"the key: GET access {(int)keyAccess.Status} {keyAccess.Body}, POST launch {(int)keyLaunch.Status}");
                failures.Should().OnlyContain(s => s == 401);
                locked.Status.Should().Be(HttpStatusCode.Unauthorized, "the locked-out user is refused even with the right password");
                keyAccess.Status.Should().Be(HttpStatusCode.OK, "a lockout never blocks an API key");
                Read(keyAccess.Body, "principal").Should().Be("apikey:ci-office");
                Read(keyAccess.Body, "permission").Should().Be("operate");
                keyLaunch.Status.Should().Be(HttpStatusCode.OK, "{0}", keyLaunch.Body);
            });

        await record.StepAsync(
            "A production dashboard without authorization",
            "SCN-300, REQ-301: a node in Production mapping the dashboard with no requirement and no AllowAnonymous() does not start, and says how to add one",
            async observed =>
            {
                var node = await cluster.SpawnNodeAsync("unprotected-dashboard", ScenarioRoles.Dashboard, "--Scenario:Dashboard:Access=None");
                var exitCode = await node.WaitForExitAsync(TimeSpan.FromSeconds(90));
                var refused = node.Logs.FirstOrDefault(l => $"{l.Message} {l.Error}".Contains("has no authorization requirement", StringComparison.Ordinal));
                observed.Add($"{node.Name} exited with {exitCode}; logged {refused?.EventId} {refused?.Level} ({refused?.Category}): {Lines.FirstLine(refused?.Error ?? refused?.Message)}");
                exitCode.Should().NotBe(0);
                refused.Should().NotBeNull("the node says why it does not start");
                $"{refused!.Message} {refused.Error}".Should().Contain("RequireAuthorization").And.Contain("AllowAnonymous()");
                node.Logs.Should().NotContain(l => l.IsBellhop && l.EventId == 1004, "the node never runs");
            });

        const string Acknowledge = "Acknowledge an unacknowledged Redis reset on the page";
        const string AcknowledgeExpected = "redis REQ-525: after a FLUSHALL the page shows the store reset banner, and an Admin acknowledges it there; the store records it acknowledged (3012)";
        if (store == ScenarioStore.Redis)
        {
            await record.StepAsync(Acknowledge, AcknowledgeExpected, async observed =>
            {
                (await cluster.Server.RedisCliAsync("flushall")).Trim().Should().Be("OK");
                await Poll.UntilAsync(
                    async () => (await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Get, "api/store/reset")).Body,
                    r => r.Contains("\"acknowledged\":false", StringComparison.Ordinal),
                    "the store records the reset",
                    _recoveryTimeout);
                var page = await DashboardBrowser.OpenAsync(context, run.Dashboard.ToString());
                var banner = page.GetByTestId("store-reset-banner");
                await Expect(banner).ToBeVisibleAsync(DashboardBrowser.Visible);
                var shown = await banner.InnerTextAsync();
                await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(cluster.Records, "store-reset-banner.png"), FullPage = true });
                await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { NameRegex = AcknowledgeButton() }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { NameRegex = ConfirmButton() }).ClickAsync();
                await Expect(page.GetByTestId("left-result")).ToContainTextAsync("Acknowledged.", new LocatorAssertionsToContainTextOptions { Timeout = DashboardBrowser.Timeout });
                await Expect(banner).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardBrowser.Timeout });
                var (node, performed) = await cluster.WaitForEventAsync(3012, "logs the acknowledgement", l => l.Message.Contains("reset", StringComparison.OrdinalIgnoreCase));
                var (_, after) = await ScenarioDashboardRun.SendAsync(admin, HttpMethod.Get, "api/store/reset");
                observed.Add($"the banner said \"{Lines.OneLine(shown)}\"; acknowledged on the page; {node} logged 3012 \"{performed.Message}\"; GET store/reset: {after}");
                await page.CloseAsync();
                after.Should().Contain("\"acknowledged\":true");
            });
        }
        else
        {
            record.NotRun(Acknowledge, AcknowledgeExpected, $"Redis only: {store} has no reset to detect.");
        }

        cluster.ShouldNotHaveLeakedSecrets();
        foreach (var node in cluster.Nodes)
        {
            foreach (var secret in secrets)
            {
                node.ShouldNeverHaveWritten(secret, $"{node.Name} must never write a password or an API key");
            }
        }

        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }

    /// <summary>Checks that the open page shows what the run stored there, and says what it saw.</summary>
    private static async Task<string> ShowsTheRunAsync(IPage page, string fragment, ScenarioDashboardRun run)
    {
        switch (fragment)
        {
            case "#/":
                var enqueued = await page.Locator("[data-state=enqueued] [data-count]").GetAttributeAsync("data-count");
                var dead = await page.Locator("[data-state=deadLettered] [data-count]").GetAttributeAsync("data-count");
                int.Parse(enqueued!, CultureInfo.InvariantCulture).Should().BePositive("the job waiting in {0} is enqueued", ScenarioDashboardRun.WaitingQueue);
                int.Parse(dead!, CultureInfo.InvariantCulture).Should().BePositive("a job of the run is dead-lettered");
                return $"overview: {enqueued} enqueued, {dead} dead-lettered";
            case "#/jobs":
                foreach (var job in new[] { run.Succeeded, run.Tagged, run.Continuation, run.Reported, run.Waiting })
                {
                    await Expect(page.Locator($"tr[data-job-id='{job}']")).ToBeVisibleAsync(DashboardBrowser.Visible);
                }

                return $"jobs: the run's {await page.Locator("tr[data-job-id]").CountAsync()} newest jobs, the seeded ones among them";
            case "#/recurring":
                await Expect(page.Locator($"[data-recurring='{ScenarioDashboardRun.Recurring}']")).ToBeVisibleAsync(DashboardBrowser.Visible);
                return $"recurring: {ScenarioDashboardRun.Recurring}, {Lines.OneLine(await page.Locator($"[data-recurring='{ScenarioDashboardRun.Recurring}']").First.InnerTextAsync())}";
            case "#/dead-letters":
                await Expect(page.GetByTestId("dead-letters").Locator($"tr[data-job-id='{run.DeadLettered}']")).ToBeVisibleAsync(DashboardBrowser.Visible);
                return $"dead letters: job {run.DeadLettered}";
            case "#/tags":
                var tag = page.Locator("tr[data-tag='order:t1']");
                await Expect(tag).ToBeVisibleAsync(DashboardBrowser.Visible);
                return $"tags: {await page.Locator("tr[data-tag]").CountAsync()} tags, order:t1 on {await tag.Locator("[data-jobs]").GetAttributeAsync("data-jobs")} job";
            case "#/queues":
                var queue = page.Locator($"tr[data-queue='{ScenarioDashboardRun.WaitingQueue}']");
                await Expect(queue.Locator("[data-depth]")).ToHaveAttributeAsync("data-depth", "1", new LocatorAssertionsToHaveAttributeOptions { Timeout = DashboardBrowser.Timeout });
                return $"queues: {ScenarioDashboardRun.WaitingQueue} with depth 1";
            case "#/throttles":
                var key = page.Locator($"tr[data-throttle-key='{ScenarioDashboardRun.RateKey}']");
                await Expect(key).ToBeVisibleAsync(DashboardBrowser.Visible);
                return $"throttles: {ScenarioDashboardRun.RateKey} with rate limit {await key.Locator("[data-rate-limit]").GetAttributeAsync("data-rate-limit")}";
            case "#/nodes":
                await Expect(page.Locator("[data-worker='yes']")).ToHaveCountAsync(run.Cluster.Workers.Count, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardBrowser.Timeout });
                return $"nodes: {await page.Locator("tr[data-node]").CountAsync()} nodes, {run.Cluster.Workers.Count} with a worker";
            case "#/notifications":
                var rules = await page.Locator("[data-testid=notification-rules] [data-rule]").CountAsync();
                var lease = await page.GetByTestId("lease").CountAsync() > 0 ? Lines.OneLine(await page.GetByTestId("lease").InnerTextAsync()) : "no lease shown";
                return $"notifications: {rules} rules; {lease}";
            case "#/launch":
                await Expect(page.Locator("#launch-job-type option[value='scenario-step']")).ToHaveCountAsync(1);
                return $"launch: {await page.Locator("#launch-job-type option").CountAsync()} job types, scenario-step among them";
            case "#/api-keys":
                await Expect(page.GetByTestId("create-key")).ToBeVisibleAsync(DashboardBrowser.Visible);
                return "API keys: the Admin is offered the create form";
            case var detail when detail == $"#/jobs/{run.Reported}":
                await Expect(page.GetByTestId("job-log-line").First).ToBeVisibleAsync(DashboardBrowser.Visible);
                await Expect(page.GetByTestId("job-logs")).ToContainTextAsync("Reporting progress for r1.");
                return $"the reporter's page: {await page.GetByTestId("job-log-line").CountAsync()} captured lines, progress \"{await page.GetByTestId("job-progress-message").First.InnerTextAsync()}\"";
            case var detail when detail == $"#/jobs/{run.Tagged}":
                await Expect(page.GetByTestId("job-graph").Locator($"a[data-job-id='{run.Continuation}']")).ToBeVisibleAsync(DashboardBrowser.Visible);
                return $"the tagged job's page: its relations list {await page.GetByTestId("job-graph").Locator("a[data-job-id]").CountAsync()} jobs, its continuation among them";
            case var detail when detail == $"#/recurring/{ScenarioDashboardRun.Recurring}":
                await Expect(page.Locator("tr[data-occurrence]").First).ToBeVisibleAsync(DashboardBrowser.Visible);
                return $"the recurring job's page: {await page.Locator("tr[data-occurrence]").CountAsync()} occurrences";
            default:
                throw new InvalidOperationException($"The run has no check for the page {fragment}.");
        }
    }

    private static object Launch(string tag) => new { jobName = "scenario-step", mode = "now", payload = new { Tag = tag } };

    private static string Read(string json, string property)
    {
        using var document = JsonDocument.Parse(json);
        var value = document.RootElement.GetProperty(property);
        return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
    }

    private static string Slug(string fragment) => fragment.TrimStart('#').Trim('/').Replace('/', '-') is { Length: > 0 } slug ? slug : "overview";

    [GeneratedRegex("^Acknowledge the store reset at ")]
    private static partial Regex AcknowledgeButton();

    [GeneratedRegex("^Confirm acknowledgement of the store reset at ")]
    private static partial Regex ConfirmButton();
}
