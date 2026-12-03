using System.Text;
using System.Text.Json;
using Bellhop.Scheduling;
using Bellhop.Tests.TestSupport;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The schedule preview in a browser, under the recurring page's edit form and under Make recurring on the launch page:
/// it follows what the form holds, expression and zone, before anything is saved, shows the runs the JSON API previews
/// for those values, and shows the server's explanation of a schedule it refuses.
/// </summary>
public sealed class SchedulePreviewBrowserTests(BrowserFixture browser)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-209")]
    [Trait("Req", "REQ-310")]
    public async Task TheEditFormsPreview_FollowsTheExpressionAndTheZone_AndShowsTheServersProblem_WithNothingSaved()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.Recurring.AddAsync("runtime-edit", "0 * * * *", new SendWelcomeEmail("keep@example.com"), ct: Ct);
        var stored = (await host.Store.GetRecurringJobsAsync(Ct)).Single();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.DashboardUrl + "#/recurring");
        var item = page.Locator("[data-recurring='runtime-edit']");
        await item.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Edit runtime-edit" }).ClickAsync();
        var form = item.GetByTestId("edit-form");
        var panel = form.GetByTestId("schedule-preview-panel");

        await ShouldPreviewAsync(host, panel, "0 * * * *", "utc", null, "runtime-edit");

        await form.GetByLabel("Schedule").FillAsync("0 9 * * 1");
        await ShouldPreviewAsync(host, panel, "0 9 * * 1", "utc", null, "runtime-edit");

        await form.GetByLabel("Time mode").SelectOptionAsync("local");
        await Expect(panel.GetByTestId("schedule-preview-problem")).ToContainTextAsync("IANA time zone", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
        await form.GetByLabel("Time zone").FillAsync("Europe/Berlin");
        await ShouldPreviewAsync(host, panel, "0 9 * * 1", "local", "Europe/Berlin", "runtime-edit");

        await form.GetByLabel("Time zone").FillAsync("America/New_York");
        await ShouldPreviewAsync(host, panel, "0 9 * * 1", "local", "America/New_York", "runtime-edit");

        await form.GetByLabel("Schedule").FillAsync("0 3 * *");
        await ShouldShowTheProblemAsync(host, panel, "0 3 * *", "local", "America/New_York", "runtime-edit", "4 fields");

        await form.GetByLabel("Schedule").FillAsync("30 2 * * *");
        await form.GetByLabel("Time zone").FillAsync("Mars/Olympus_Mons");
        await ShouldShowTheProblemAsync(host, panel, "30 2 * * *", "local", "Mars/Olympus_Mons", "runtime-edit", "Mars/Olympus_Mons");

        (await host.Store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Should().BeEquivalentTo(stored, "a preview saves nothing");
    }

    [Fact]
    [Trait("Req", "REQ-328")]
    [Trait("Req", "REQ-209")]
    public async Task MakeRecurringsPreview_FollowsTheExpressionAndTheZone_AndShowsTheServersProblem_WithNothingSaved()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync(new() { TimezoneId = "Europe/Berlin" });
        var page = await context.NewPageAsync();
        await page.GotoAsync(new Uri(host.DashboardUrl, "#/launch").ToString());
        await Expect(DashboardPages.Launch(page)).ToHaveAttributeAsync("data-loaded", "true", DashboardPages.Attribute);
        await page.Locator("#launch-job-type").SelectOptionAsync(OperateApiChecks.WelcomeJob);
        await page.GetByTestId("launch-mode-recurring").CheckAsync();
        var panel = page.GetByTestId("schedule-preview-panel");

        await page.Locator("#launch-recurring-schedule").FillAsync("0 9 * * 1");
        await page.Locator("#launch-recurring-mode").SelectOptionAsync("utc");
        await ShouldPreviewAsync(host, panel, "0 9 * * 1", "utc", null, null);

        await page.Locator("#launch-recurring-mode").SelectOptionAsync("local");
        await page.Locator("#launch-recurring-zone").SelectOptionAsync("Europe/Berlin");
        await ShouldPreviewAsync(host, panel, "0 9 * * 1", "local", "Europe/Berlin", null);

        await page.Locator("#launch-recurring-zone").SelectOptionAsync("Asia/Tokyo");
        await ShouldPreviewAsync(host, panel, "0 9 * * 1", "local", "Asia/Tokyo", null);

        await page.Locator("#launch-recurring-schedule").FillAsync("30 7 * * *");
        await ShouldPreviewAsync(host, panel, "30 7 * * *", "local", "Asia/Tokyo", null);

        await page.Locator("#launch-recurring-schedule").FillAsync("61 * * * *");
        await ShouldShowTheProblemAsync(host, panel, "61 * * * *", "local", "Asia/Tokyo", null, "61");

        (await host.Store.GetRecurringJobsAsync(Ct)).Should().BeEmpty("a preview saves nothing");
    }

    /// <summary>
    /// Waits until the panel shows the runs the JSON API previews for these values, read once the form's read has
    /// settled, and checks they are the five the API gives, in the zone it names.
    /// </summary>
    private static async Task ShouldPreviewAsync(BrowserHost host, ILocator panel, string schedule, string timeMode, string? zone, string? name)
    {
        var expected = await PreviewAsync(host, schedule, timeMode, zone, name);
        var runs = expected.GetProperty("occurrences").EnumerateArray().Select(o => o.GetString()!).ToArray();
        runs.Should().HaveCount(5, "the API previews five runs of {0}", schedule);
        var times = panel.GetByTestId("schedule-preview").Locator("time");

        await Expect(times.First).ToHaveAttributeAsync("datetime", runs[0], DashboardPages.Attribute);
        await Expect(panel).ToHaveAttributeAsync("data-pending", "false", DashboardPages.Attribute);

        (await times.EvaluateAllAsync<string[]>("times => times.map(t => t.dateTime)")).Should().Equal(runs, "the panel shows what the API previews for {0} in {1}", schedule, zone ?? "UTC");
        await Expect(panel.GetByTestId("schedule-preview-zone")).ToHaveTextAsync(expected.GetProperty("timeZone").GetString()!);
        await Expect(panel.GetByTestId("schedule-preview-problem")).ToHaveCountAsync(0);
    }

    /// <summary>Waits until the panel shows the server's refusal of these values, which says <paramref name="problem"/>, and no run.</summary>
    private static async Task ShouldShowTheProblemAsync(
        BrowserHost host, ILocator panel, string schedule, string timeMode, string? zone, string? name, string problem)
    {
        using var client = new HttpClient { BaseAddress = host.Address };
        using var response = await client.GetAsync(PreviewPath(host, schedule, timeMode, zone, name), Ct);
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        var detail = document.RootElement.GetProperty("detail").GetString()!;
        detail.Should().Contain(problem);

        await Expect(panel.GetByTestId("schedule-preview-problem")).ToHaveTextAsync(detail, new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(panel).ToHaveAttributeAsync("data-pending", "false", DashboardPages.Attribute);
        await Expect(panel.GetByTestId("schedule-preview")).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
    }

    private static async Task<JsonElement> PreviewAsync(BrowserHost host, string schedule, string timeMode, string? zone, string? name)
    {
        using var client = new HttpClient { BaseAddress = host.Address };
        var body = await client.GetStringAsync(PreviewPath(host, schedule, timeMode, zone, name), Ct);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static string PreviewPath(BrowserHost host, string schedule, string timeMode, string? zone, string? name)
    {
        var path = new StringBuilder(host.DashboardPath).Append("/api/recurring/preview?schedule=").Append(Uri.EscapeDataString(schedule))
            .Append("&timeMode=").Append(timeMode);
        if (zone is not null)
        {
            path.Append("&timeZone=").Append(Uri.EscapeDataString(zone));
        }

        if (name is not null)
        {
            path.Append("&name=").Append(Uri.EscapeDataString(name));
        }

        return path.ToString();
    }
}
