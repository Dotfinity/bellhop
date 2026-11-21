extern alias GettingStarted;

using System.Net;
using Bellhop.Docs.Tests.TestSupport;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using GettingStartedProgram = GettingStarted::Program;
using IEmailSender = GettingStarted::IEmailSender;
using RegisterUser = GettingStarted::RegisterUser;
using User = GettingStarted::User;

namespace Bellhop.PostgreSql.Tests;

/// <summary>
/// The getting-started page's application, its Program.cs unchanged, in Production on an empty PostgreSQL database:
/// it creates its schema, sends the welcome email, schedules the follow-up, stores the recurring job and serves the
/// dashboard to Admins only. The test supplies only what the application around the page does: the connection string
/// in configuration, an email sender and a sign-in.
/// </summary>
public sealed class GettingStartedTests(PostgresServer server) : IAsyncLifetime
{
    private readonly RecordingEmailSender _email = new();
    private TestDatabase? _db;
    private GettingStartedApplication? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestDatabase Db => _db!;

    private GettingStartedApplication App => _app!;

    public async ValueTask InitializeAsync()
    {
        _db = await server.CreateDatabaseAsync();
        _app = new GettingStartedApplication(_db.ConnectionString, _email);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        if (_db is not null)
        {
            await _db.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Req", "NFR-24")]
    [Trait("Req", "NFR-28")]
    public async Task TheApplication_StartsOnAnEmptyDatabase_AndCreatesTheBellhopSchemaItself()
    {
        var before = await SchemaExistsAsync();

        App.StartServer();

        before.Should().BeFalse("the database is empty");
        (await SchemaExistsAsync()).Should().BeTrue("the node creates its schema on its first start");
    }

    [Fact]
    [Trait("Req", "NFR-24")]
    [Trait("Req", "NFR-28")]
    public async Task RegisteringAUser_SendsTheWelcomeEmailAtOnce_AndSchedulesTheFollowUpThreeDaysOut()
    {
        App.StartServer();
        var userId = Guid.NewGuid();
        var before = await Db.NowAsync();

        await new RegisterUser(App.Services.GetRequiredService<IJobClient>()).RegisterAsync(new User(userId));
        var after = await Db.NowAsync();

        await Eventually.Async(() => _email.Welcomed.Contains(userId), "the welcome email has been sent");
        await using var store = Db.CreateStore();
        var scheduled = await store.QueryJobsAsync(new JobQuery(state: JobState.Scheduled), new JobIndexPage(10), Ct);
        var followUp = scheduled.Should().ContainSingle().Subject;
        followUp.Name.Should().Contain("SendFollowUpEmail");
        followUp.ScheduledAt.Should().BeOnOrAfter(before.AddDays(3).AddMinutes(-1)).And.BeOnOrBefore(after.AddDays(3).AddMinutes(1));
    }

    [Fact]
    [Trait("Req", "NFR-24")]
    [Trait("Req", "NFR-28")]
    public async Task TheNightlyCleanup_IsStoredAtThreeInTheMorningInSofiaTime()
    {
        App.StartServer();

        var recurring = await App.Services.GetRequiredService<IRecurringJobManager>().ListAsync(Ct);

        var cleanup = recurring.Should().ContainSingle(r => r.Name == "nightly-cleanup").Subject;
        cleanup.Schedule.Should().Be("0 3 * * *");
        cleanup.TimeMode.Should().Be(TimeMode.Local);
        cleanup.TimeZone.Should().Be("Europe/Sofia");
        cleanup.OverlapPolicy.Should().Be(OverlapPolicy.Skip);
    }

    [Theory]
    [InlineData("ada", "Admins", HttpStatusCode.OK)]
    [InlineData("sam", "Support", HttpStatusCode.Forbidden)]
    [InlineData(null, "", HttpStatusCode.Unauthorized)]
    [Trait("Req", "NFR-24")]
    [Trait("Req", "NFR-28")]
    public async Task TheDashboard_ServesAdminsOnly(string? user, string roles, HttpStatusCode expected)
    {
        using var http = App.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        // The page itself: /jobs redirects there.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/jobs/", UriKind.Relative));
        RoleAuth.SignIn(request, user, roles);

        using var response = await http.SendAsync(request, Ct);

        response.StatusCode.Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "REQ-27")]
    [Trait("Req", "REQ-29")]
    public async Task DisposingTheApplication_StopsItsNodeWithoutThrowing_ThoughItsOwnRunStopsTheHostToo()
    {
        // The page's app.Run() stops the host beside WebApplicationFactory's stop, and whichever returns first disposes
        // the services. The two stops race, so ten applications in a row give the race its chances; Bellhop.Tests'
        // ShutdownOrderTests make each order happen for certain.
        for (var i = 0; i < 10; i++)
        {
            var app = new GettingStartedApplication(Db.ConnectionString, _email);
            app.StartServer();
            var node = app.Services.GetServices<IHostedService>().OfType<BellhopHostedService>().Single();

            var dispose = async () => await app.DisposeAsync();

            await dispose.Should().NotThrowAsync();
            node.State.Should().Be(NodeState.Stopped);
        }
    }

    private Task<bool> SchemaExistsAsync() =>
        Db.ScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM information_schema.schemata WHERE schema_name = 'bellhop')");

    /// <summary>
    /// Runs the page's Program.cs as it is, with what its surroundings give it: the connection string in configuration,
    /// as user secrets or the environment would, the application's email sender, and its sign-in.
    /// </summary>
    private sealed class GettingStartedApplication(string connectionString, IEmailSender email) : WebApplicationFactory<GettingStartedProgram>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.UseSetting("ConnectionStrings:Default", connectionString);
            builder.ConfigureLogging(logging => logging
                .ClearProviders()
                .AddProvider(new SecretScanningLoggerProvider())
                .AddFilter<SecretScanningLoggerProvider>(null, LogLevel.Trace));
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(email);
                RoleAuth.Add(services);
            });
        }
    }

    private sealed class RecordingEmailSender : IEmailSender
    {
        private readonly List<Guid> _welcomed = [];

        public IReadOnlyList<Guid> Welcomed
        {
            get
            {
                lock (_welcomed)
                {
                    return [.. _welcomed];
                }
            }
        }

        public Task SendWelcomeAsync(Guid userId, CancellationToken ct)
        {
            lock (_welcomed)
            {
                _welcomed.Add(userId);
            }

            return Task.CompletedTask;
        }
    }
}
