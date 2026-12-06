using System.Net;
using System.Text.RegularExpressions;
using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.Setup;

/// <summary>
/// Minimal setup, demonstrated: the getting-started page's Program.cs, unchanged and built from the packed packages, runs a
/// fire-and-forget, a delayed and a recurring job to Succeeded on an empty PostgreSQL database, with no other Bellhop
/// code or configuration; without its dashboard line it runs them the same. The delayed job is due in three days and
/// the recurring one at 03:00 in Sofia, so the test moves the database server's clock forward, which is also the clock
/// Bellhop decides due times by; the node's clock stays the machine's.
/// </summary>
public sealed partial class MinimalSetupTests(DemoApps apps)
{
    private const string _welcome = "send-welcome-email";
    private const string _followUp = "SendFollowUpEmail";
    private const string _nightly = "nightly-cleanup";

    private static readonly TimeZoneInfo _sofia = TimeZoneInfo.FindSystemTimeZoneById("Europe/Sofia");

    private static CancellationToken Ct => AcceptanceRun.Ct;

    [Theory]
    [InlineData(DemoApps.Web)]
    [InlineData(DemoApps.WebWithoutDashboard)]
    [Trait("Req", "NFR-1")]
    [Trait("Req", "TECH-124")]
    [Trait("Req", "TECH-11")]
    [Trait("Req", "REQ-21")]
    [Trait("Req", "REQ-22")]
    [Trait("Req", "INV-105")]
    public async Task TheGettingStartedProgram_RunsAFireAndForgetADelayedAndARecurringJobToSucceeded_OnAnEmptyDatabase(string app)
    {
        await using var cluster = await AcceptanceCluster.StartAsync(apps, $"minimal-setup-{app}");
        var web = await cluster.StartWebAsync(app);

        web.Logs.Should().ContainSingle(l => l.IsBellhop && l.EventId == 1008, "the node creates the schema itself, with no script run by hand");
        web.Logs.Where(l => l.IsBellhop && l.Level is "Warning" or "Error" or "Critical").Should().BeEmpty("the minimal setup starts without a complaint");

        using var client = cluster.AdminClient(web);
        using var registered = await client.PostAsync(new Uri("acceptance/users", UriKind.Relative), content: null, Ct);
        registered.StatusCode.Should().Be(HttpStatusCode.OK);
        var user = Guid.Parse(await registered.Content.ReadAsStringAsync(Ct));

        // Fire and forget: the welcome email goes out at once.
        var jobs = await Poll.UntilAsync(
            cluster.Rows.JobsAsync,
            rows => rows.Any(j => j is { Name: _welcome, State: JobState.Succeeded }) && rows.Any(j => j.Name == _followUp),
            "the welcome email has run and the follow-up is stored");
        await web.WaitForLogAsync(l => l.Message == $"Sending the welcome email to user {user}.", "sends the welcome email");

        // Delayed: stored three days out by the store's clock.
        var followUp = jobs.Single(j => j.Name == _followUp);
        followUp.State.Should().Be(JobState.Scheduled);
        (followUp.ScheduledAt!.Value - followUp.CreatedAt).Should().BeCloseTo(TimeSpan.FromDays(3), TimeSpan.FromSeconds(1));

        // Recurring: stored from the code for the next 03:00 in Sofia.
        var nightly = (await cluster.Rows.RecurringAsync()).Should().ContainSingle(r => r.Name == _nightly).Subject;
        var next = nightly.NextRunAt!.Value;
        // 04:00 on the spring day, when 03:00 does not exist in Sofia.
        TimeZoneInfo.ConvertTime(next, _sofia).Hour.Should().BeOneOf(3, 4);
        TimeZoneInfo.ConvertTime(next, _sofia).TimeOfDay.Minutes.Should().Be(0);
        (next - followUp.CreatedAt).Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromDays(1));

        await cluster.Postgres.SetClockOffsetAsync(next - TimeSpan.FromSeconds(15) - DateTimeOffset.UtcNow);
        var occurrences = await Poll.UntilAsync(
            () => cluster.Rows.OccurrencesAsync(_nightly),
            rows => rows.Any(o => o.ScheduledFor == next && o.JobId is not null),
            $"the recurring job has started its occurrence for {next:O}",
            TimeSpan.FromSeconds(60));
        await cluster.Rows.UntilStateAsync(occurrences.Single(o => o.ScheduledFor == next).JobId!, JobState.Succeeded);
        (await cluster.Rows.JobAsync(followUp.Id)).State.Should().Be(JobState.Scheduled, "it is not due before its time by the store's clock");

        await cluster.Postgres.SetClockOffsetAsync(followUp.ScheduledAt.Value + TimeSpan.FromSeconds(5) - DateTimeOffset.UtcNow);
        await cluster.Rows.UntilStateAsync(followUp.Id, JobState.Succeeded);

        using var dashboard = await client.GetAsync(new Uri("jobs/", UriKind.Relative), Ct);
        if (app == DemoApps.Web)
        {
            using var anonymous = new HttpClient { BaseAddress = web.BaseAddress };
            using var anonymousDashboard = await anonymous.GetAsync(new Uri("jobs/", UriKind.Relative), Ct);
            dashboard.StatusCode.Should().Be(HttpStatusCode.OK, "the Admins see the dashboard");
            anonymousDashboard.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the dashboard uses the application's authorization");
        }
        else
        {
            dashboard.StatusCode.Should().Be(HttpStatusCode.NotFound, "without the dashboard line there is no dashboard");
        }

        cluster.ShouldNotHaveLeakedSecrets();
    }

    [Fact]
    [Trait("Req", "NFR-1")]
    [Trait("Req", "TECH-50")]
    [Trait("Req", "TECH-124")]
    public async Task TheGettingStartedApp_IsThePagesCode_OnTheStoreAndDashboardPackagesOnly_AtOneBellhopVersion()
    {
        AcceptanceRun.RequireEnabled();
        var web = await apps.GetAsync(DemoApps.Web);
        var withoutDashboard = await apps.GetAsync(DemoApps.WebWithoutDashboard);
        var records = AcceptanceRun.RecordsDirectory("minimal-setup-inspection");
        var page = await File.ReadAllTextAsync(Path.Combine(DemoApps.GettingStartedSource, "Program.cs"), Ct);

        (await File.ReadAllTextAsync(Path.Combine(web.Directory, "Program.cs"), Ct)).Should().Be(page, "the app runs the page's Program.cs unchanged");
        (await File.ReadAllTextAsync(Path.Combine(withoutDashboard.Directory, "Program.cs"), Ct)).Should().Be(DemoApps.WithoutDashboard(page));
        foreach (var source in Directory.EnumerateFiles(DemoApps.GettingStartedSource, "*.cs", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(web.Directory, Path.GetRelativePath(DemoApps.GettingStartedSource, source));
            (await File.ReadAllTextAsync(copy, Ct)).Should().Be(await File.ReadAllTextAsync(source, Ct), "{0} is the page's", source);
        }

        // What the app adds around the page is the application's: it calls no Bellhop API and configures no option.
        foreach (var added in Directory.EnumerateFiles(Path.Combine(web.Directory, "Acceptance"), "*.cs"))
        {
            var text = await File.ReadAllTextAsync(added, Ct);
            text.Should().NotContainAny(["AddBellhop", "BellhopOptions", "UsePostgres", "AddWorker", "AddClient", "MapBellhopDashboard", "AddHostedService", "JsonSerializerOptions"], "{0} is application code, not Bellhop setup", added);
            BellhopUsing().IsMatch(text).Should().BeFalse("{0} imports no Bellhop namespace", added);
        }

        Directory.EnumerateFiles(web.Directory, "*.json", SearchOption.TopDirectoryOnly).Should().BeEmpty("the app has no configuration file, so no Bellhop section");

        (await web.PackageReferencesAsync()).Should().BeEquivalentTo(["Bellhop.PostgreSql", "Bellhop.Dashboard"], "the page adds the store and the dashboard, and pins no Bellhop version");
        var resolved = web.Dependencies().Packages.Where(p => p.Id.StartsWith("Bellhop", StringComparison.Ordinal)).ToList();
        resolved.Select(p => p.Id).Distinct().Should().BeEquivalentTo(["Bellhop", "Bellhop.PostgreSql", "Bellhop.Dashboard"]);
        resolved.Should().AllSatisfy(p => p.Version.Should().Be(apps.Version, "{0} comes at the one packed version", p.Id));

        await File.WriteAllTextAsync(Path.Combine(records, "web-packages.txt"), await web.ListPackagesAsync(), Ct);
        await File.WriteAllTextAsync(Path.Combine(records, "web-framework-references.txt"), string.Join(Environment.NewLine, await web.FrameworkReferencesAsync()), Ct);
    }

    // Any Bellhop namespace but the app's own.
    [GeneratedRegex(@"^\s*using\s+(static\s+)?Bellhop(?!\.Docs\.GettingStarted)[\w.]*\s*;", RegexOptions.Multiline)]
    private static partial Regex BellhopUsing();
}
