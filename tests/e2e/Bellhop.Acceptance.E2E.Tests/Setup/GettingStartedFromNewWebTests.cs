using System.Net;
using System.Net.Http.Json;
using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.Setup;

/// <summary>
/// The getting-started page followed as a reader with only the page follows it: <c>dotnet new web</c> and the page's
/// other commands, run as the page writes them; the files the page shows, written at the paths it names; a build with
/// the template's settings against the packed packages. Started in Development, as <c>dotnet run</c> starts it, with the
/// connection string in user secrets, the project registers a user at the page's request, sends the welcome email,
/// stores the follow-up and the recurring job, and shows the dashboard once the page's sign-in has signed the reader in.
/// Outside Development neither of the page's stand-in endpoints exists. It is opt-in with the rest of the acceptance run;
/// GettingStartedPageTests is the part every build runs.
/// </summary>
public sealed class GettingStartedFromNewWebTests(DemoApps apps)
{
    private const string _welcome = "send-welcome-email";
    private const string _followUp = "SendFollowUpEmail";
    private const string _nightly = "nightly-cleanup";

    private static CancellationToken Ct => AcceptanceRun.Ct;

    [Fact]
    [Trait("Req", "NFR-24")]
    [Trait("Req", "NFR-28")]
    [Trait("Req", "NFR-1")]
    public async Task ThePage_FollowedFromDotnetNewWeb_StartsInDevelopment_SendsTheWelcomeEmail_AndShowsTheDashboardOnceSignedIn()
    {
        await using var cluster = await AcceptanceCluster.StartAsync(apps, "getting-started-from-new-web");
        var web = await cluster.StartFromPageAsync("Development");
        var page = DemoApps.Page();

        web.Logs.Should().ContainSingle(l => l.IsBellhop && l.EventId == 1008, "the node creates the schema itself");
        web.Logs.Where(l => l.IsBellhop && l.Level is "Warning" or "Error" or "Critical").Should().BeEmpty("the page's application starts without a complaint");

        // Signed out, the dashboard sends the reader to the page's sign-in, not to an error.
        using (var signedOut = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = web.BaseAddress })
        using (var challenge = await signedOut.GetAsync(new Uri("jobs/", UriKind.Relative), Ct))
        {
            challenge.StatusCode.Should().Be(HttpStatusCode.Redirect);
            new Uri(web.BaseAddress, challenge.Headers.Location!).AbsolutePath.Should().Be("/sign-in");
        }

        // The page's request registers a user, and the welcome email goes out within a second or so.
        var request = page.Requests.Should().ContainSingle().Subject;
        using var http = new HttpClient { BaseAddress = web.BaseAddress, Timeout = TimeSpan.FromSeconds(30) };
        using var registered = await http.SendAsync(new HttpRequestMessage(new HttpMethod(request.Method), new Uri(request.Path.TrimStart('/'), UriKind.Relative)), Ct);
        registered.StatusCode.Should().Be(HttpStatusCode.OK);
        var user = await registered.Content.ReadFromJsonAsync<Guid>(Ct);
        await web.WaitForLogAsync(l => l.Message == $"Sending the welcome email to user {user}.", "sends the welcome email", TimeSpan.FromSeconds(10));

        var jobs = await Poll.UntilAsync(
            cluster.Rows.JobsAsync,
            rows => rows.Any(j => j is { Name: _welcome, State: JobState.Succeeded }) && rows.Any(j => j.Name == _followUp),
            "the welcome email has run and the follow-up is stored");
        var followUp = jobs.Single(j => j.Name == _followUp);
        followUp.State.Should().Be(JobState.Scheduled);
        (followUp.ScheduledAt!.Value - followUp.CreatedAt).Should().BeCloseTo(TimeSpan.FromDays(3), TimeSpan.FromSeconds(1));
        (await cluster.Rows.RecurringAsync()).Should().ContainSingle(r => r.Name == _nightly);

        // In a browser: /jobs, the sign-in it sends a signed-out reader to, and back to the dashboard, signed in.
        using var browser = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = web.BaseAddress };
        using var dashboard = await browser.GetAsync(new Uri("jobs", UriKind.Relative), Ct);
        dashboard.StatusCode.Should().Be(HttpStatusCode.OK, "the page's sign-in signs the reader in as an Admin");
        dashboard.RequestMessage!.RequestUri!.AbsolutePath.Should().Be("/jobs/");

        cluster.ShouldNotHaveLeakedSecrets();
    }

    [Fact]
    [Trait("Req", "NFR-24")]
    [Trait("Req", "NFR-28")]
    public async Task ThePagesProject_OutsideDevelopment_HasNeitherTheSignInNorTheSignUp()
    {
        await using var cluster = await AcceptanceCluster.StartAsync(apps, "getting-started-from-new-web-production");
        var web = await cluster.StartFromPageAsync("Production");
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = web.BaseAddress };

        using var signIn = await http.GetAsync(new Uri("sign-in", UriKind.Relative), Ct);
        using var signUp = await http.PostAsync(new Uri("users", UriKind.Relative), content: null, Ct);
        using var dashboard = await http.GetAsync(new Uri("jobs/", UriKind.Relative), Ct);

        signIn.StatusCode.Should().Be(HttpStatusCode.NotFound, "anyone who reaches the stand-in becomes an Admin, so it exists in Development only");
        signUp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        dashboard.StatusCode.Should().Be(HttpStatusCode.Redirect, "the way in is the application's own sign-in page");
        new Uri(web.BaseAddress, dashboard.Headers.Location!).AbsolutePath.Should().Be("/sign-in");
        cluster.ShouldNotHaveLeakedSecrets();
    }

    [Fact]
    [Trait("Req", "NFR-24")]
    [Trait("Req", "NFR-28")]
    public async Task ThePagesProject_HasNoCodeButThePages_AndOnlyThePackagesThePageAdds()
    {
        AcceptanceRun.RequireEnabled();
        var app = await apps.GetFromPageAsync();
        var page = DemoApps.Page();

        // The page's files were written into it, so this proves the template brought no code of its own.
        var sources = Directory.EnumerateFiles(app.Directory, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(app.Directory, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.StartsWith("bin/", StringComparison.Ordinal) && !f.StartsWith("obj/", StringComparison.Ordinal));
        sources.Should().BeEquivalentTo(page.Files.Select(f => f.Path), "the project's code is the page's, and only the page's");
        (await app.PackageReferencesAsync()).Should().BeEquivalentTo(["Bellhop.PostgreSql", "Bellhop.Dashboard"], "the page adds the store and the dashboard");
        app.Dependencies().Packages.Where(p => p.Id.StartsWith("Bellhop", StringComparison.Ordinal))
            .Should().AllSatisfy(p => p.Version.Should().Be(apps.Version, "{0} is the packed one", p.Id));
    }
}
