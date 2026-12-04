using System.Collections.Concurrent;
using System.Net;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// A web application in an in-process test server, built the way the core's test hosts are: only the configuration a
/// test adds besides the canary secrets, every log entry and every response scanned for them (an event stream by the
/// <see cref="EventStream"/> that reads it), and for every API key a dashboard created (<see cref="ApiKeySecrets"/>), and
/// Bellhop's events and the recording store's calls in one ordered list.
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
    /// <paramref name="configuration"/> is added after the canary secrets.
    /// </summary>
    public static TestApp Create(
        string environment,
        Func<WebApplication, BellhopDashboardConventionBuilder?>? map = null,
        Action<BellhopBuilder>? bellhop = null,
        Action<IServiceCollection, ConcurrentQueue<string>>? services = null,
        Action<WebApplication>? pipeline = null,
        bool recordingStore = true,
        bool addBellhop = true,
        bool authorization = true,
        IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var events = new ConcurrentQueue<string>();
        var logs = new CapturingLoggerProvider();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(SecretScan.CanaryConfiguration);
        if (configuration is not null)
        {
            builder.Configuration.AddInMemoryCollection(configuration);
        }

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

    /// <summary>
    /// Sends the request; one that is not a GET or HEAD carries <paramref name="body"/>, an empty JSON object when null,
    /// as an operate action takes only a JSON body.
    /// </summary>
    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Principal? principal = null, string? host = null, string? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get && method != HttpMethod.Head)
        {
            request.Content = new StringContent(body ?? "{}", System.Text.Encoding.UTF8, "application/json");
        }

        principal?.Apply(request);
        if (host is not null)
        {
            request.Headers.Host = host;
        }

        // Headers first: an event stream never ends, so its body is read by the test, never here.
        return Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
    }

    public Task<HttpResponseMessage> GetAsync(string path, Principal? principal = null) => SendAsync(HttpMethod.Get, path, principal);

    /// <summary>Opens the dashboard's event stream and checks it is one.</summary>
    public async Task<EventStream> OpenStreamAsync(string path = Path + "/api/events", Principal? principal = null) =>
        await EventStream.FromAsync(await SendAsync(HttpMethod.Get, path, principal), path);

    /// <summary>Opens the stream of <paramref name="id"/>'s live updates and checks it is one.</summary>
    public Task<EventStream> OpenJobStreamAsync(JobId id, Principal? principal = null) =>
        OpenStreamAsync($"{Path}/api/jobs/{Uri.EscapeDataString(id.Value)}/events", principal);

    /// <summary>
    /// What a GET of <paramref name="path"/> shows, which must answer 200, for a scan: its body; or, for an event stream,
    /// the data of its first events, which hold everything it shows until something changes: the overview stream's
    /// overview, the nodes stream's nodes, a job stream's job and log events. The stream is closed once they are read.
    /// </summary>
    public async Task<string> ShownAsync(string path, Principal? principal = null)
    {
        if (!path.EndsWith("/events", StringComparison.Ordinal))
        {
            using var response = await GetAsync(path, principal);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            response.StatusCode.Should().Be(HttpStatusCode.OK, "GET {0} answered {1}", path, body);
            return body;
        }

        await using var stream = await OpenStreamAsync(path, principal);
        string[] names = path.EndsWith("/api/events", StringComparison.Ordinal) ? ["overview"]
            : path.EndsWith("/api/nodes/events", StringComparison.Ordinal) ? ["nodes"]
            : ["job", "log"];
        var shown = new List<string>();
        foreach (var name in names)
        {
            var message = await stream.NextEventAsync();
            message.Event.Should().Be(name, "the stream at {0} opens with its {1} event", path, name);
            shown.Add(message.Data!);
        }

        return string.Join(Environment.NewLine, shown);
    }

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

        // Last, so it sees what stopping logged, and every key the run created by then.
        ApiKeySecrets.Scan(Logs.Entries);
    }

    private sealed class ResponseScanningHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            SecretScan.Scan(response.Headers.ToString(), $"The headers of the response to {request.Method} {request.RequestUri}");

            // A stream stays open, so it is not read to its end here: the test scans what it reads (EventStream).
            if (response.Content.Headers.ContentType?.MediaType == EventStream.ContentType)
            {
                return response;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            SecretScan.Scan(body, $"The dashboard's response to {request.Method} {request.RequestUri}");

            // The one answer that may show a key is the create answer, and only the key it created.
            var created = CreatedKey(request, response, body);
            if (created is not null)
            {
                ApiKeySecrets.Add(created);
            }

            ApiKeySecrets.Scan(body, $"The dashboard's response to {request.Method} {request.RequestUri}", created);
            ApiKeySecrets.Scan(response.Headers.ToString(), $"The headers of the response to {request.Method} {request.RequestUri}");
            return response;
        }

        private static string? CreatedKey(HttpRequestMessage request, HttpResponseMessage response, string body)
        {
            if (request.Method != HttpMethod.Post
                || response.StatusCode != HttpStatusCode.OK
                || request.RequestUri?.AbsolutePath.EndsWith("/api/keys/create", StringComparison.Ordinal) != true)
            {
                return null;
            }

            using var document = System.Text.Json.JsonDocument.Parse(body);
            return document.RootElement.GetProperty("key").GetString();
        }
    }
}
