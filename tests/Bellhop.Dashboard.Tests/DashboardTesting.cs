using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Bellhop.Tests;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// A web application in an in-process test server, built the way the core's test hosts are: only the configuration a
/// test adds besides the canary secrets, every log entry and every response scanned for them, and Bellhop's events
/// and the recording store's calls in one ordered list.
/// </summary>
internal sealed class TestApp : IAsyncDisposable
{
    public const string Path = "/jobs";

    private readonly Func<RecordingJobStore?> _store;
    private HttpClient? _client;

    private TestApp(WebApplication app, ConcurrentQueue<string> events, CapturingLoggerProvider logs, Func<RecordingJobStore?> store)
    {
        App = app;
        Events = events;
        Logs = logs;
        _store = store;
    }

    public WebApplication App { get; }

    public ConcurrentQueue<string> Events { get; }

    public CapturingLoggerProvider Logs { get; }

    public List<string> Order => [.. Events];

    /// <summary>The recording store once the node created it; null before, or when the app uses another store.</summary>
    public RecordingJobStore? Store => _store();

    public NodeState State => App.Node().State;

    /// <summary>A client of the test server whose every response body is scanned for the canary secrets.</summary>
    public HttpClient Client => _client ??= new HttpClient(new ResponseScanningHandler { InnerHandler = App.GetTestServer().CreateHandler() })
    {
        BaseAddress = App.GetTestServer().BaseAddress,
    };

    /// <summary>
    /// Builds an application. The dashboard is mapped by <paramref name="map"/> when given; Bellhop uses a recording
    /// store unless <paramref name="bellhop"/> configures one with <paramref name="recordingStore"/> false.
    /// </summary>
    public static TestApp Create(
        string environment,
        Func<WebApplication, BellhopDashboardConventionBuilder?>? map = null,
        Action<BellhopBuilder>? bellhop = null,
        Action<IServiceCollection, ConcurrentQueue<string>>? services = null,
        Action<WebApplication>? pipeline = null,
        bool recordingStore = true,
        bool addBellhop = true,
        bool authorization = true)
    {
        var events = new ConcurrentQueue<string>();
        var logs = new CapturingLoggerProvider();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(SecretScan.CanaryConfiguration);
        builder.Logging.AddProvider(new SecretScanningLoggerProvider());
        builder.Logging.AddFilter<SecretScanningLoggerProvider>(null, LogLevel.Trace);
        builder.Logging.AddProvider(logs);
        builder.Logging.AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
        builder.Logging.AddProvider(new EventOrderLoggerProvider(events));

        builder.Services.AddRouting();
        if (authorization)
        {
            TestAuth.Add(builder.Services);
        }

        services?.Invoke(builder.Services, events);

        RecordingJobStore? recording = null;
        if (addBellhop)
        {
            builder.Services.AddBellhop(b =>
            {
                if (recordingStore)
                {
                    b.UseStore(_ => recording = new RecordingJobStore(events));
                }

                bellhop?.Invoke(b);
            });
        }

        var app = builder.Build();
        pipeline?.Invoke(app);
        app.UseRouting();
        if (authorization)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }

        map?.Invoke(app);
        return new TestApp(app, events, logs, () => recording);
    }

    public Task StartAsync() => App.StartAsync(TestContext.Current.CancellationToken);

    /// <summary>Starts the host, expects the start to fail, and scans the failure for secrets.</summary>
    public async Task<Exception> StartFailsAsync()
    {
        try
        {
            await StartAsync();
        }
        catch (Exception exception)
        {
            SecretScan.Scan(exception);
            return exception;
        }

        throw new InvalidOperationException("The host's start was expected to fail, but it succeeded.");
    }

    public IReadOnlyList<LogEntry> Logged(string eventName) => [.. Logs.Entries.Where(e => e.EventId.Name == eventName)];

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Principal? principal = null, string? host = null)
    {
        var request = new HttpRequestMessage(method, path);
        principal?.Apply(request);
        if (host is not null)
        {
            request.Headers.Host = host;
        }

        return Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public Task<HttpResponseMessage> GetAsync(string path, Principal? principal = null) => SendAsync(HttpMethod.Get, path, principal);

    /// <summary>Every endpoint the dashboards of this app map, as the host serves them.</summary>
    public IReadOnlyList<RouteEndpoint> DashboardEndpoints() =>
        ((IEndpointRouteBuilder)App).DataSources
            .OfType<DashboardEndpointDataSource>()
            .SelectMany(d => d.Endpoints)
            .Cast<RouteEndpoint>()
            .ToList();

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        await App.DisposeAsync();
    }

    private sealed class ResponseScanningHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            SecretScan.Scan(body, $"The dashboard's response to {request.Method} {request.RequestUri}");
            SecretScan.Scan(response.Headers.ToString(), $"The headers of the response to {request.Method} {request.RequestUri}");
            return response;
        }
    }
}

/// <summary>
/// A caller: anonymous, or a signed-in user with permission claims that the test policies read. It may also be signed
/// in through the second, strong scheme, under its own name and claims.
/// </summary>
internal sealed record Principal(string? Name, params string[] Claims)
{
    public static Principal Anonymous { get; } = new((string?)null);

    public (string Name, string Claim)? Strong { get; init; }

    /// <summary>The claim type the test scheme carries the name in; empty for an identity with no name claim at all.</summary>
    public string NameClaimType { get; init; } = ClaimTypes.Name;

    public bool IsAuthenticated => Name is not null;

    public bool Has(string claim) => Claims.Contains(claim, StringComparer.Ordinal);

    public Principal WithStrong(string claim, string? name = null) => this with { Strong = (name ?? Name ?? "strong", claim) };

    public void Apply(HttpRequestMessage request)
    {
        if (Name is not null)
        {
            request.Headers.Add(TestAuth.UserHeader, Name);
            request.Headers.Add(TestAuth.ClaimsHeader, string.Join(",", Claims));
            if (NameClaimType != ClaimTypes.Name)
            {
                request.Headers.Add(TestAuth.NameClaimTypeHeader, NameClaimType.Length == 0 ? "none" : NameClaimType);
            }
        }

        if (Strong is { } strong)
        {
            request.Headers.Add(TestAuth.StrongUserHeader, strong.Name);
            request.Headers.Add(TestAuth.StrongClaimsHeader, strong.Claim);
        }
    }

    public override string ToString() => Name is null ? "anonymous" : $"{Name}[{string.Join(",", Claims)}]";
}

/// <summary>
/// The test authentication scheme: a request is signed in when it names a user in a header. Its challenge is 401 and
/// its forbid 403, the defaults of an authentication handler.
/// </summary>
internal static class TestAuth
{
    public const string Scheme = "Test";
    public const string UserHeader = "X-Test-User";
    public const string ClaimsHeader = "X-Test-Claims";
    public const string ClaimType = "perm";
    public const string NameClaimTypeHeader = "X-Test-Name-Claim";

    /// <summary>A second scheme, which policies name to judge only the principal it authenticates.</summary>
    public const string StrongScheme = "Strong";
    public const string StrongUserHeader = "X-Strong-User";
    public const string StrongClaimsHeader = "X-Strong-Claims";

    /// <summary>Single-policy dashboards require it.</summary>
    public const string Staff = "staff";

    public const string ViewPolicy = "BellhopView";
    public const string OperatePolicy = "BellhopOperate";
    public const string StaffPolicy = "Staff";

    /// <summary>Passes every request, signed in or not, as a policy on the client's address might.</summary>
    public const string AnyonePolicy = "Anyone";

    public static void Add(IServiceCollection services)
    {
        services.AddAuthentication(Scheme).AddScheme<AuthenticationSchemeOptions, Handler>(Scheme, null);
        services.AddAuthorization(options =>
        {
            options.AddPolicy(StaffPolicy, p => p.RequireClaim(ClaimType, Staff));
            options.AddPolicy(ViewPolicy, p => p.RequireClaim(ClaimType, "view"));
            options.AddPolicy(OperatePolicy, p => p.RequireClaim(ClaimType, "operate"));
            options.AddPolicy(AnyonePolicy, p => p.RequireAssertion(_ => true));
        });
    }

    /// <summary>Adds the strong scheme, which reads its own headers; the default scheme stays <see cref="Scheme"/>.</summary>
    public static void AddStrongScheme(IServiceCollection services) =>
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, Handler>(StrongScheme, null);

    private sealed class Handler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var strong = Scheme.Name == StrongScheme;
            if (!Request.Headers.TryGetValue(strong ? StrongUserHeader : UserHeader, out var user) || string.IsNullOrEmpty(user))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var nameType = strong ? ClaimTypes.Name : Request.Headers[NameClaimTypeHeader].ToString() switch
            {
                "" => ClaimTypes.Name,
                "none" => null,
                var type => type,
            };
            var claims = nameType is null ? [] : new List<Claim> { new(nameType, user.ToString()) };
            claims.AddRange(Request.Headers[strong ? StrongClaimsHeader : ClaimsHeader].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(c => new Claim(ClaimType, c)));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}

/// <summary>Endpoints a test adds to a dashboard, through the same internal mapping the dashboard's own use.</summary>
internal static class Probes
{
    public const string OperateRoute = "/api/probe";
    public const string Index = "probe";
    public const string Value = "hit";

    /// <summary>An operate action that writes one entry to the store's index.</summary>
    public static BellhopDashboardConventionBuilder WithOperateProbe(this BellhopDashboardConventionBuilder dashboard)
    {
        dashboard.Dashboard.Endpoints.Map(HttpMethods.Post, OperateRoute, DashboardPermission.Operate, async context =>
        {
            var index = context.RequestServices.GetRequiredService<IJobIndex>();
            await index.AddAsync(new JobId(Guid.NewGuid().ToString("N")), Index, Value, context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        return dashboard;
    }

    /// <summary>What the operate probe has written so far.</summary>
    public static Task<long> WrittenAsync(this TestApp app) =>
        app.App.Services.GetRequiredService<IJobIndex>().CountAsync(Index, Value, TestContext.Current.CancellationToken);
}

internal static class Json
{
    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return document.RootElement.Clone();
    }
}
