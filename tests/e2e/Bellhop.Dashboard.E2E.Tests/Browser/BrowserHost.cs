using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Bellhop.Throttling;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// A web application with the dashboard on Kestrel at 127.0.0.1 on a free port, which a browser can reach, built the way
/// <see cref="TestApp"/> is: only the canary secrets as configuration, every log entry and every response body it sends
/// scanned for them. Its in-memory store runs on a <see cref="JumpingClock"/> the test drives, and every response
/// carries <see cref="ScriptPolicy"/>, so every page is tested under a strict Content-Security-Policy.
/// </summary>
internal sealed class BrowserHost : IAsyncDisposable
{
    /// <summary>Added to every response, besides the policy the page sets itself; the browser enforces both.</summary>
    public const string ScriptPolicy = "script-src 'self'";

    /// <summary>Short, so a change in the store reaches an open stream within a fraction of a second of real time.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// The shortest allowed, so the nodes page's stream sends a new sample, and the node takes one of itself, within a
    /// browser wait rather than the 15-second default.
    /// </summary>
    public static readonly TimeSpan NodeSampleInterval = TimeSpan.FromSeconds(1);

    public const string FamilyPayload = "{\"To\":\"ana@example.com\",\"Lines\":[1,2]}";

    public const string FamilyTraceId = "0af7651916cd43dd8448eb211c80319c";

    public static readonly JobFailure FamilyFailure = new("System.InvalidOperationException", "the mail server refused it", "   at Mailer.Send()");

    /// <summary>
    /// The family job's captured log as its attempts wrote it: two lines of the first attempt, one with markup in its
    /// message and a property without a value, and one of the second, with an exception, after which the log was cut.
    /// </summary>
    public static readonly IReadOnlyList<JobLogLine> FamilyLog =
    [
        new()
        {
            At = new DateTimeOffset(2026, 11, 10, 9, 0, 1, 250, TimeSpan.Zero),
            Level = LogLevel.Information,
            Category = "Mail.SendHandler",
            Message = "sending to <b>zq</b>",
            Properties = [new("To", "ana@example.com"), new("Retry", null)],
            Attempt = 1,
        },
        new()
        {
            At = new DateTimeOffset(2026, 11, 10, 9, 0, 2, 500, TimeSpan.Zero),
            Level = LogLevel.Warning,
            Category = "Mail.Client",
            Message = "the mail server is slow",
            Attempt = 1,
        },
        new()
        {
            At = new DateTimeOffset(2026, 11, 10, 9, 1, 0, 5, TimeSpan.Zero),
            Level = LogLevel.Error,
            Category = "Mail.SendHandler",
            Message = "the send failed",
            Exception = "System.TimeoutException: the mail server did not answer\n   at Mailer.Send()",
            Attempt = 2,
        },
    ];

    /// <summary>The name of the batch the family job is a member of, with one other job.</summary>
    public const string FamilyBatchName = "family-export";

    /// <summary>The message of the family job's latest progress, 0.5 in its second attempt, which holds markup.</summary>
    public const string FamilyProgressMessage = "<i>half</i> of the parts sent";

    private const long _logLimit = 1024 * 1024;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    // Far past every jump of the clock a test makes, so the lease only ends when the test releases it.
    private static readonly TimeSpan _notificationLeaseDuration = TimeSpan.FromDays(1);

    private readonly WebApplication _app;
    private readonly HttpClient _client;
    private readonly Lazy<Task<JobFamily>> _family;
    private readonly Lazy<Task<OperatedExamples>> _examples;
    private readonly Lazy<Task<string>> _history;
    private NotificationLease? _notificationLease;
    private int _disposed;

    private BrowserHost(WebApplication app, JumpingClock clock, InMemoryJobStore store, ConcurrentQueue<string> findings, Uri address, string dashboardPath)
    {
        _app = app;
        Clock = clock;
        Store = store;
        Findings = findings;
        Address = address;
        DashboardPath = dashboardPath;
        _client = new HttpClient { BaseAddress = address };
        _family = new(StoreFamilyAsync);
        _examples = new(StoreExamplesAsync);
        _history = new(StoreRecurringHistoryAsync);
    }

    public JumpingClock Clock { get; }

    public InMemoryJobStore Store { get; }

    /// <summary>Every canary secret found in what the host logged or sent, and in what a test scanned in the browser.</summary>
    public ConcurrentQueue<string> Findings { get; }

    /// <summary>The host's own address, such as http://127.0.0.1:51234/.</summary>
    public Uri Address { get; }

    /// <summary>Where the host maps the dashboard, such as /jobs.</summary>
    public string DashboardPath { get; }

    /// <summary>The dashboard's page, requested from the host directly.</summary>
    public Uri DashboardUrl => new(Address, DashboardPath + "/");

    /// <summary>The host's services, such as the store its node uses.</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>The node's recurring job manager, which the recurring page's actions go through.</summary>
    public IRecurringJobManager Recurring => _app.Services.GetRequiredService<IRecurringJobManager>();

    /// <summary>The node's queue manager, which the queues page's actions go through.</summary>
    public IQueueManager Queues => _app.Services.GetRequiredService<IQueueManager>();

    /// <summary>
    /// Starts the host, whose node has the client and the welcome job's type, so a recurring job of it can be triggered.
    /// <paramref name="front"/> adds what a set-up puts in front of the dashboard (forwarded headers, a path base); it
    /// runs first in the pipeline. <paramref name="dashboard"/> configures the mapped dashboard, such as ReadOnly();
    /// <paramref name="bellhop"/> registers more on the node, such as a job type with [Sensitive] members;
    /// <paramref name="wrapStore"/> puts a store of the test's around <see cref="Store"/>, for the node.
    /// </summary>
    public static async Task<BrowserHost> StartAsync(
        string dashboardPath = "/jobs",
        Action<WebApplication>? front = null,
        Action<BellhopDashboardConventionBuilder>? dashboard = null,
        Action<BellhopBuilder>? bellhop = null,
        Func<IJobStore, IJobStore>? wrapStore = null)
    {
        var findings = new ConcurrentQueue<string>();
        var clock = new JumpingClock();
        var store = new InMemoryJobStore(clock);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Configuration.AddInMemoryCollection(SecretScan.CanaryConfiguration);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bellhop:PollInterval"] = PollInterval.ToString("c", CultureInfo.InvariantCulture),
            ["Bellhop:NodeSampleInterval"] = NodeSampleInterval.ToString("c", CultureInfo.InvariantCulture),
        });
        builder.Logging.AddProvider(new SecretScanningLoggerProvider(findings));
        builder.Logging.AddFilter<SecretScanningLoggerProvider>(null, LogLevel.Trace);
        builder.Services.AddRouting();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddBellhop(b =>
        {
            b.UseStore(wrapStore?.Invoke(store) ?? store).AddClient().AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>();
            bellhop?.Invoke(b);
        });

        var app = builder.Build();
        front?.Invoke(app);
        app.Use((context, next) => ServeAsync(context, next, findings));
        app.UseRouting();
        var mapped = app.MapBellhopDashboard(dashboardPath);
        dashboard?.Invoke(mapped);
        await app.StartAsync(TestContext.Current.CancellationToken);

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new BrowserHost(app, clock, store, findings, new Uri(address.TrimEnd('/') + "/"), dashboardPath);
    }

    /// <summary>A job moved into <paramref name="state"/> through the store's operations.</summary>
    public Task<JobId> InStateAsync(JobState state) => MemoryJobs.InStateAsync(Store, state, Clock.Jump);

    /// <summary>
    /// The job whose detail page every page check opens, stored on the first call through the store's own operations:
    /// it has a parent, a payload, a trace context, a parameter, an attempt that failed with an exception and one whose
    /// lease expired, the <see cref="FamilyLog"/> they wrote and the second's progress, two children, a batch it is a member
    /// of with one other enqueued job, and it is enqueued again. Storing it moves the clock on past its lease.
    /// </summary>
    public Task<JobFamily> FamilyAsync() => _family.Value;

    /// <summary>
    /// What the operate pages show in every page check, stored on the first call: a recurring job in local time with
    /// its actions, and a dead-lettered job; for the notifications page, the <see cref="NotificationExamples"/>
    /// published by a lease holder that then released the lease, so the page shows its warning and the rules; for the
    /// launch page's recent launches, a launch of each of them; for the tags page, a tag on the dead-lettered job; and for
    /// the throttles page, a concurrency key with a Max, a job holding it and one waiting for it, and a rate limit.
    /// </summary>
    public Task<OperatedExamples> ExamplesAsync() => _examples.Value;

    /// <summary>
    /// The occurrences the page of the examples' recurring job shows in every page check, stored on the first call:
    /// one whose job succeeded after a 1.5 s run, one whose job was dead-lettered, one whose job is enqueued, and one
    /// the overlap policy skipped for it; the job's name. Kept apart from <see cref="ExamplesAsync"/>, whose recurring
    /// job the recurring page's tests trigger and count the jobs of.
    /// </summary>
    public Task<string> RecurringHistoryAsync() => _history.Value;

    /// <summary>
    /// Publishes <paramref name="rules"/> as the node <see cref="NotificationExamples.Node"/> would while it holds the
    /// notification lease, taking the lease first unless this host still holds it; then releases it unless
    /// <paramref name="holdLease"/>, as a stopping alerts node does.
    /// </summary>
    public async Task PublishRulesAsync(IReadOnlyList<PublishedNotificationRule> rules, bool holdLease)
    {
        var ct = TestContext.Current.CancellationToken;
        _notificationLease ??= await Store.HoldNotificationLeaseAsync(NotificationExamples.Node, _notificationLeaseDuration, ct)
            ?? throw new InvalidOperationException("Another node holds the notification lease, which only this host takes.");
        (await Store.PublishNotificationRulesAsync(_notificationLease.Token, rules, ct)).Should().BeTrue("the host holds the lease");
        if (!holdLease)
        {
            await ReleaseNotificationLeaseAsync();
        }
    }

    /// <summary>Releases the notification lease this host holds, so no node holds it.</summary>
    public async Task ReleaseNotificationLeaseAsync()
    {
        if (_notificationLease is { } lease)
        {
            (await Store.ReleaseNotificationLeaseAsync(lease.Token, TestContext.Current.CancellationToken)).Should().BeTrue();
            _notificationLease = null;
        }
    }

    /// <summary>A heartbeat of a node with the worker, recorded as its worker would.</summary>
    public Task HeartbeatAsync(string node = "worker-1") =>
        Store.RecordHeartbeatAsync(new NodeHeartbeat(node, ["PlainJob"]), TestContext.Current.CancellationToken);

    /// <summary>The overview the JSON API answers, read past the browser.</summary>
    public async Task<JsonElement> OverviewAsync()
    {
        var body = await _client.GetStringAsync(DashboardPath + "/api/overview", TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    /// <summary>Stops the host, which ends its streams, so every response has been scanned once this returns. Idempotent.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _client.Dispose();
        await _app.DisposeAsync();

        // The suite fails at its end on any finding, besides the test that asserts there is none.
        foreach (var finding in Findings)
        {
            SecretScan.Findings.Enqueue(finding);
        }
    }

    private async Task<JobFamily> StoreFamilyAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var queue = $"family-{Guid.NewGuid():N}";
        var parent = (await Store.CreateJobAsync(new NewJob("PlainJob", "{}", queue), "client", ct)).JobId;
        var batch = await Store.CreateBatchAsync(
            new NewBatch(
                FamilyBatchName,
                [
                    new NewJob("PlainJob", FamilyPayload, queue, parentId: parent, traceParent: $"00-{FamilyTraceId}-b7ad6b7169203331-01"),
                    new NewJob("PlainJob", "{}", queue),
                ],
                []),
            "client",
            ct);
        var job = batch.Members[0].JobId;
        var first = (await Store.ClaimJobByIdAsync(job, "node-a", _lease, ct)).Claimed!;
        (await Store.AppendJobLogAsync(job, first.LeaseToken, new JobLogAppend { Lines = FamilyLog.Where(l => l.Attempt == 1).ToList(), Limit = _logLimit }, ct))
            .Should().Be(JobLogAppendOutcome.Appended);
        var parameters = new Dictionary<string, string> { ["step"] = "1" };
        (await Store.EndRunAsync(job, first.LeaseToken, "node-a", RunOutcome.Failed(FamilyFailure, TimeSpan.Zero, JobTransitionReason.Failed, parameters), ct)).Should().NotBeNull();
        (await Store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "promoter", ct)).Promoted.Should().Contain(job);
        var second = (await Store.ClaimJobByIdAsync(job, "node-b", _lease, ct)).Claimed!;
        var cut = new JobLogAppend { Lines = FamilyLog.Where(l => l.Attempt == 2).ToList(), Truncated = true, Limit = _logLimit };
        (await Store.AppendJobLogAsync(job, second.LeaseToken, cut, ct)).Should().Be(JobLogAppendOutcome.Truncated);
        (await Store.SetJobProgressAsync(job, second.LeaseToken, 0.5, FamilyProgressMessage, ct)).Should().BeTrue();
        Clock.Jump(_lease + TimeSpan.FromSeconds(1));
        (await Store.RecoverExpiredLeasesAsync(100, "sweeper", ct)).Should().Contain(j => j.Id == job && j.State == JobState.Enqueued);
        var children = new List<JobId>();
        for (var i = 0; i < 2; i++)
        {
            children.Add((await Store.CreateJobAsync(new NewJob("PlainJob", "{}", queue, parentId: job), "node-b", ct)).JobId);
        }

        return new JobFamily(parent, job, children, batch.BatchId!, batch.Members[1].JobId);
    }

    private async Task<OperatedExamples> StoreExamplesAsync()
    {
        const string name = "nightly-report";
        await Recurring.AddAsync(
            name,
            "30 2 * * *",
            new SendWelcomeEmail("report@example.com"),
            new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Sofia" },
            TestContext.Current.CancellationToken);
        await PublishRulesAsync(NotificationExamples.Rules, holdLease: false);
        var dead = await InStateAsync(JobState.DeadLettered);
        var ct = TestContext.Current.CancellationToken;
        var jobName = (await Store.GetJobAsync(dead, ct))!.Name;
        await Store.RecordLaunchAsync(
            new NewLaunch { Kind = LaunchKind.Recurring, JobName = jobName, RecurringJobName = name, LaunchedBy = "anonymous", LaunchedAt = Clock.GetUtcNow() },
            keep: 1000,
            ct);
        await Store.RecordLaunchAsync(
            new NewLaunch { Kind = LaunchKind.RunNow, JobName = jobName, JobId = dead, LaunchedBy = "apikey:deploy-bot", LaunchedAt = Clock.GetUtcNow() },
            keep: 1000,
            ct);
        (await Store.AddAsync(dead, IJobIndex.TagIndex, "customer:42", ct)).Should().BeTrue();
        (await Store.SetConcurrencyKeyMaxAsync("reports", 2, ct)).Should().BeTrue();
        (await Store.SetRateLimitAsync("mail", new RateLimit(100, TimeSpan.FromMinutes(1), RateLimitWindow.Sliding), ct)).Should().BeTrue();
        var holder = (await Store.CreateJobAsync(new NewJob("PlainJob", "{}", "throttled", concurrencyKey: "reports"), "client", ct)).JobId;
        (await Store.ClaimJobByIdAsync(holder, "node-examples", TimeSpan.FromHours(1), ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);
        await Store.CreateJobAsync(new NewJob("PlainJob", "{}", "throttled", concurrencyKey: "reports"), "client", ct);
        return new OperatedExamples(name, dead);
    }

    private async Task<string> StoreRecurringHistoryAsync()
    {
        const string node = "examples-node";
        var ct = TestContext.Current.CancellationToken;
        var name = (await ExamplesAsync()).Recurring;
        var job = (await Store.GetRecurringJobsAsync(ct)).Single(j => j.Name == name);
        NewOccurrence Occurrence(OverlapPolicy policy) => new(name, new NewJob(job.JobName, job.Payload ?? "{}", "default", maxAttempts: 1), policy);

        // Each claim's lease outlives the clock's jumps, so the attempt ends under it.
        var succeeded = (await Store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Skip), node, ct)).Job!.Id;
        var run = (await Store.ClaimJobByIdAsync(succeeded, node, _notificationLeaseDuration, ct)).Claimed!;
        Clock.Jump(TimeSpan.FromSeconds(1.5));
        (await Store.EndRunAsync(succeeded, run.LeaseToken, node, RunOutcome.Succeeded(), ct)).Should().NotBeNull();
        var dead = (await Store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Skip), node, ct)).Job!.Id;
        run = (await Store.ClaimJobByIdAsync(dead, node, _notificationLeaseDuration, ct)).Claimed!;
        (await Store.EndRunAsync(dead, run.LeaseToken, node, RunOutcome.Failed(FamilyFailure, null, JobTransitionReason.AttemptsExhausted), ct)).Should().NotBeNull();
        (await Store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Skip), node, ct)).Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        (await Store.CreateOccurrenceAsync(Occurrence(OverlapPolicy.Skip), node, ct)).Occurrence.SkipReason.Should().Be(RecurringOccurrenceSkipReason.Overlap);
        return name;
    }

    private static async Task ServeAsync(HttpContext context, RequestDelegate next, ConcurrentQueue<string> findings)
    {
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.Append("Content-Security-Policy", ScriptPolicy);
            return Task.CompletedTask;
        });

        var body = new ScanningResponseBody(context.Response.Body, $"The response to {context.Request.Method} {context.Request.Path}", findings);
        context.Response.Body = body;
        try
        {
            await next(context);
        }
        finally
        {
            body.Scan();
        }
    }
}
