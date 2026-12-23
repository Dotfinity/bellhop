using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// A Redis store of <see cref="Jobs"/> jobs and everything else a busy month leaves, on a server of its own, seeded in two
/// halves of the same shape, with a dashboard over it and a janitor store whose clock is two days ahead. After the first
/// half every case of <see cref="InventoryCases"/> is measured once (<see cref="AtHalf"/>), so a test measures it again
/// with twice the jobs and compares.
/// </summary>
/// <remarks>
/// <para>
/// The jobs are copies (<see cref="JobClones"/>) of about 210 templates the store wrote: jobs in every state but
/// Processing, Awaiting and Unroutable, of three common names and 50 rare ones, in three common queues and 150 small ones,
/// some tagged, some with a correlation id, about a thousand children of one parent, and many waiting on one concurrency
/// key. Copies of the common templates make up nearly all of them; each small queue, rare name and rare tag holds about
/// 40 at the full size.
/// </para>
/// <para>
/// Besides jobs, written through the store: 150 Unroutable jobs, 150 Awaiting continuations of one Enqueued job, 150
/// Processing jobs holding 150 concurrency keys with two waiting each and a Max set, 40 nodes' heartbeats, 151 recurring
/// jobs, then in each half 300 occurrences of one recurring job, 1,200 missed instants of another, 1,200 node samples,
/// 150 launches, 120 notification deliveries (60 failed), 120 API keys of the dashboard and 300 single-member batches
/// that succeeded. Written directly, as only a worker's reconciliation writes them: the generation marker and the
/// unacknowledged record of the reset that wrote it.
/// </para>
/// </remarks>
public sealed class RedisInventory : IAsyncLifetime
{
    /// <summary>The jobs stored once both halves are seeded, about.</summary>
    public const int Jobs = 1_000_000;

    /// <summary>Where the dashboard is mapped.</summary>
    public const string DashboardPath = "/jobs";

    public const string Prefix = "inventory:";

    /// <summary>The recurring job with an occurrence history.</summary>
    public const string BusyRecurringJob = "recurring-busy";

    /// <summary>The recurring job with missed instants.</summary>
    public const string MissingRecurringJob = "recurring-misses";

    public const string Node = "seeder";

    /// <summary>Every client's name starts with this, so the recordings keep only the store's and the dashboard's commands.</summary>
    public const string ClientStem = "inventory-";

    private const int _rareTemplates = 150;
    private const int _bulkTemplates = 60;
    private const int _rareCopies = 20;
    private const int _childCopies = 250;
    private const int _rounds = 5_000;
    private const int _roundsPerCall = 100;
    private const int _nodes = 40;

    private static readonly string[] _commonNames = ["send-email", "resize-image", "sync-crm"];
    private static readonly string[] _commonQueues = ["default", "mail", "reports"];
    private static readonly TimeSpan _lease = TimeSpan.FromDays(1);
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    // Of every 20 common templates: 13 succeeded, 3 enqueued, 2 dead-lettered, a cancelled one, a scheduled one, a failed
    // one waiting to retry; the third is enqueued, the one with the concurrency key.
    private static readonly char[] _commonKinds = ['S', 'S', 'E', 'S', 'D', 'S', 'S', 'C', 'S', 'F', 'S', 'E', 'S', 'P', 'S', 'S', 'D', 'S', 'E', 'S'];
    private static readonly char[] _rareKinds = ['S', 'E', 'C', 'S'];

    private readonly InventoryServer _server = new();
    private readonly RedisTimeOffset _janitorOffset = new();
    private readonly List<IAsyncDisposable> _owned = [];
    private readonly Dictionary<string, InventoryCommands> _atHalf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Exception> _failedAtHalf = new(StringComparer.Ordinal);
    private string _notificationLease = "";
    private int _connections;

    /// <summary>Why the tests skip, when the suite was given a server and so started no container of the class's own.</summary>
    public string? Unavailable { get; private set; }

    internal RedisServer Server => _server;

    /// <summary>The store's time when the seed began: the end of the month the jobs' creation times span.</summary>
    public DateTimeOffset Anchor { get; private set; }

    /// <summary>The store the seed writes through, and the cases read through.</summary>
    internal RedisJobStore Store { get; private set; } = null!;

    /// <summary>A store of the same namespace whose time is two days ahead, for the cleanups.</summary>
    internal RedisJobStore Janitor { get; private set; } = null!;

    /// <summary>The dashboard over the store, open as in Development, at <see cref="DashboardPath"/>.</summary>
    public WebApplication Dashboard { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    /// <summary>The job about a thousand others name as their parent.</summary>
    public JobId FanOutParent { get; private set; } = null!;

    /// <summary>A job in the middle of the ids, the cursor of the cases that read on from one.</summary>
    public JobId Middle { get; private set; } = null!;

    /// <summary>How long the seed of both halves took.</summary>
    public TimeSpan SeedTime { get; private set; }

    /// <summary>The server's memory after both halves, as INFO memory gives it.</summary>
    public string Memory { get; private set; } = "";

    /// <summary>What each case sent with half the jobs stored.</summary>
    internal IReadOnlyDictionary<string, InventoryCommands> AtHalf => _atHalf;

    /// <summary>The cases that failed with half the jobs stored, which their tests report rather than the fixture.</summary>
    internal IReadOnlyDictionary<string, Exception> FailedAtHalf => _failedAtHalf;

    /// <summary>The namespace's keys' start.</summary>
    internal const string Namespace = Prefix + "{_shared}{" + StoreNamespace.Default + "}:";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _server.InitializeAsync();
        if (!_server.IsContainer)
        {
            Unavailable = $"The suite was given a server ({RedisServer.ConnectionVariable}), and the inventory needs a container of its own.";
            return;
        }

        var watch = Stopwatch.StartNew();
        Store = CreateStore("store", _ => { });
        Janitor = CreateStore("janitor", _ => { }, _janitorOffset);
        _janitorOffset.Advance(TimeSpan.FromDays(2));
        Anchor = await Store.GetUtcNowAsync(Ct);
        var now = ((long)Anchor.ToUnixTimeMilliseconds() * 1000).ToString(CultureInfo.InvariantCulture);
        await _server.AdminDatabase.HashSetAsync(Namespace + "generation", [new("marker", now), new("last-reset", now)]);
        await _server.AdminDatabase.HashSetAsync(Namespace + "reset", [new("state", "unacknowledged"), new("reset", now)]);

        await SeedWaitingStatesAsync();
        var templates = await SeedTemplatesAsync();
        await SeedSettingsAsync();
        await SeedHalfAsync(0, templates);
        Middle = await Store.QueryJobsAsync(new JobQuery(), new JobIndexPage(1), Ct) is [{ } newest] ? newest.Id : throw new InvalidOperationException("No job is stored.");
        await StartDashboardAsync();
        foreach (var inventoryCase in InventoryCases.All.Where(c => c.Skip is null))
        {
            try
            {
                _atHalf[inventoryCase.Name] = await MeasureAsync(() => inventoryCase.Run(this));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _failedAtHalf[inventoryCase.Name] = e;
            }
        }

        await SeedHalfAsync(1, templates);
        SeedTime = watch.Elapsed;
        var memory = (await _server.AdminServer.InfoAsync("memory")).SelectMany(g => g).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        Memory = memory.GetValueOrDefault("used_memory_human", "?");
        TestContext.Current.SendDiagnosticMessage("Redis inventory: {0} keys, {1} used, seeded and measured at half in {2:F1} s", await _server.AdminServer.DatabaseSizeAsync(), Memory, SeedTime.TotalSeconds);
    }

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();
        if (Dashboard is not null)
        {
            await Dashboard.DisposeAsync();
        }

        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            await _owned[i].DisposeAsync();
        }

        await _server.DisposeAsync();
    }

    /// <summary>
    /// Runs <paramref name="action"/> and returns what the server received from the store's and the dashboard's clients
    /// meanwhile, recorded by a MONITOR started for it, and the server's command statistics over the same time.
    /// </summary>
    internal async Task<InventoryCommands> MeasureAsync(Func<Task> action)
    {
        var options = ConfigurationOptions.Parse(_server.ConnectionString);
        var endpoint = (IPEndPoint)(options.EndPoints[0] is IPEndPoint ip ? ip : new IPEndPoint(IPAddress.Parse(((DnsEndPoint)options.EndPoints[0]).Host), ((DnsEndPoint)options.EndPoints[0]).Port));
        await using var recorder = await MonitorRecorder.StartAsync(endpoint.Address.ToString(), endpoint.Port, options.Password, Ct);
        var start = await SyncAsync(recorder, 0);
        await _server.AdminServer.ExecuteAsync("CONFIG", "RESETSTAT");
        await action();
        var stats = await _server.AdminServer.InfoAsync("commandstats");
        var end = await SyncAsync(recorder, start);
        var names = (await _server.AdminServer.ClientListAsync())
            .Where(c => c.Name is not null && c.Address is IPEndPoint)
            .ToDictionary(c => $"{((IPEndPoint)c.Address!).Address}:{((IPEndPoint)c.Address!).Port}", c => c.Name!, StringComparer.Ordinal);
        var attributed = RecordingChecks.Attribute(recorder.Range(start, end), names)
            .Where(l => l.Name?.StartsWith(ClientStem, StringComparison.Ordinal) == true)
            .ToList();
        var lines = RecordingChecks.WithoutDetection([.. attributed.Select(l => l.Line)]).Where(l => !RecordingChecks.IsConnectionManagement(l)).ToList();
        var calls = stats.SelectMany(g => g)
            .Where(p => p.Key.StartsWith("cmdstat_", StringComparison.Ordinal))
            .ToDictionary(
                p => p.Key["cmdstat_".Length..],
                p => long.Parse(p.Value.Split(',')[0]["calls=".Length..], CultureInfo.InvariantCulture),
                StringComparer.Ordinal);
        return new InventoryCommands(lines, calls);
    }

    /// <summary>Reads a dashboard API path and returns its JSON, failing the test on any status but 200.</summary>
    public async Task<JsonElement> GetAsync(string path)
    {
        using var response = await Client.GetAsync(DashboardPath + path, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "GET {0} answers: {1}", path, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private async Task<int> SyncAsync(MonitorRecorder recorder, int from)
    {
        var marker = $"inventory-sync-{Guid.NewGuid():N}";
        await _server.AdminServer.ExecuteAsync("ECHO", marker);
        return await recorder.WaitForAsync(l => l.Command == "ECHO" && l.Arguments.Count == 2 && l.Arguments[1] == marker, from, Ct);
    }

    private RedisJobStore CreateStore(string name, Action<BellhopOptions> configure, RedisTimeOffset? offset = null)
    {
        var bellhop = new BellhopOptions();
        configure(bellhop);
        var store = new RedisJobStore(
            new RedisConnection(ConnectionString(name)),
            new RedisStoreOptions { KeyPrefix = Prefix },
            new FakeTimeProvider(),
            NullLoggerFactory.Instance,
            StoreNamespace.Default,
            bellhop,
            offset);
        _owned.Add(store);
        return store;
    }

    private string ConnectionString(string name) =>
        $"{_server.ConnectionString},name={ClientStem}{name}-{Interlocked.Increment(ref _connections)}";

    private async Task StartDashboardAsync()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "00:00:00.100" });
        builder.Services.AddRouting();
        var connection = ConnectionString("dashboard");
        builder.Services.AddBellhop(b => b.UseRedis(connection, o => o.KeyPrefix = Prefix).AddClient());
        Dashboard = builder.Build();
        Dashboard.UseRouting();
        Dashboard.MapBellhopDashboard(DashboardPath);
        await Dashboard.StartAsync(Ct);
        Client = Dashboard.GetTestServer().CreateClient();
    }

    /// <summary>
    /// The states no template is in: 150 jobs marked Unroutable by the janitor, whose clock is ahead, while they are the only
    /// jobs and no node has a heartbeat, so the mark takes them alone; and 150 Awaiting continuations of a job that stays
    /// Enqueued.
    /// </summary>
    private async Task SeedWaitingStatesAsync()
    {
        await Store.CreateJobsAsync([.. Enumerable.Range(0, 150).Select(_ => new NewJob("unhandled", "{}", "unrouted"))], Node, Ct);
        (await Janitor.MarkUnroutableJobsAsync(TimeSpan.FromDays(1), TimeSpan.FromDays(1), 150, Node, Ct)).Should().HaveCount(150);
        var parent = (await Store.CreateJobAsync(new NewJob("awaited", "{}", "held"), Node, Ct)).JobId;
        for (var i = 0; i < 150; i++)
        {
            (await Store.CreateContinuationAsync(new NewJob("follow-up", "{}", "held", parentId: parent), ContinuationCondition.OnSuccess, Node, Ct)).Should().NotBeNull();
        }
    }

    /// <summary>Writes the templates through the store and finds what lists each.</summary>
    private async Task<IReadOnlyList<JobClones.Template>> SeedTemplatesAsync()
    {
        // Enqueued, so no cleanup case removes the parent before the cases that read its children run with every job.
        var parent = await CreateAsync('E', new NewJob("fan-out", "{}", "default"));
        FanOutParent = new JobId(parent);
        var commonCopies = ((Jobs / 2) - (_rareTemplates * _rareCopies) - (2 * _childCopies)) / _bulkTemplates;
        var templates = new List<(string, int)>();
        for (var i = 0; i < _bulkTemplates; i++)
        {
            var kind = _commonKinds[i % _commonKinds.Length];
            string[] tags = (i % 4) switch
            {
                0 => [$"team:{i / 4 % 5}"],
                1 => [$"team:{i / 4 % 5}", "billing"],
                _ => [],
            };
            var job = new NewJob(
                _commonNames[i % 3],
                "{}",
                _commonQueues[i / 3 % 3],
                scheduledAt: kind == 'P' ? Anchor.AddDays(30) : null,
                tags: tags,
                correlationId: i % 5 == 0 ? $"flow-{i % 3}" : null,
                concurrencyKey: i == 2 ? "bulk-key" : null);
            templates.Add((await CreateAsync(kind, job), commonCopies));
        }

        for (var k = 0; k < _rareTemplates; k++)
        {
            var kind = k % 5 == 2 ? 'D' : _rareKinds[k % 4];
            var job = new NewJob($"task-{k % 50}", "{}", InventoryValues.SmallQueue(k), tags: [InventoryValues.RareTag(k)]);
            templates.Add((await CreateAsync(kind, job), _rareCopies));
        }

        templates.Add((await CreateAsync('S', new NewJob("child-step", "{}", "default", parentId: FanOutParent)), _childCopies));
        templates.Add((await CreateAsync('E', new NewJob("child-step", "{}", "default", parentId: FanOutParent)), _childCopies));
        var found = await JobClones.FindAsync(_server, Prefix, Namespace, templates);

        // Copies come before their template in the sets scored by a time, so the janitor removes copies, never a template
        // the second half still copies.
        return [.. found.Select(t => t with { ByTime = [.. t.ByTime.Select(e => (e.Key, (long.Parse(e.Score, CultureInfo.InvariantCulture) - 1).ToString(CultureInfo.InvariantCulture)))] })];
    }

    /// <summary>Creates a job and moves it to the state the kind names; returns its id.</summary>
    private async Task<string> CreateAsync(char kind, NewJob job)
    {
        var id = (await Store.CreateJobAsync(job, Node, Ct)).JobId;
        switch (kind)
        {
            case 'S' or 'D' or 'F':
                var claim = (await Store.ClaimJobByIdAsync(id, Node, _lease, Ct)).Claimed!;
                var ended = kind == 'S'
                    ? await Store.EndRunAsync(id, claim.LeaseToken, Node, RunOutcome.Succeeded(), Ct)
                    : await Store.EndRunAsync(id, claim.LeaseToken, Node, RunOutcome.Failed(_failure, kind == 'F' ? TimeSpan.FromDays(30) : null, kind == 'F' ? JobTransitionReason.Failed : JobTransitionReason.AttemptsExhausted), Ct);
                ended.Should().NotBeNull();
                break;
            case 'C':
                (await Store.CancelJobAsync(id, Node, Ct))!.Job.State.Should().Be(JobState.Cancelled);
                break;
        }

        return id.Value;
    }

    /// <summary>The records a deployment's size bounds, which the halves do not grow: throttles, nodes, recurring jobs.</summary>
    private async Task SeedSettingsAsync()
    {
        var keys = Enumerable.Range(0, 150).Select(InventoryValues.ConcurrencyKey).ToList();
        await Store.CreateJobsAsync([.. keys.Select(k => new NewJob("throttled", "{}", "throttled", concurrencyKey: k))], Node, Ct);
        for (var i = 0; i < keys.Count; i++)
        {
            (await Store.ClaimJobAsync(new JobClaim(Node, ["throttled"], ["throttled"], _lease), Ct)).Should().NotBeNull();
        }

        await Store.CreateJobsAsync([.. keys.SelectMany(k => new[] { new NewJob("throttled", "{}", "throttled", concurrencyKey: k), new NewJob("throttled", "{}", "throttled", concurrencyKey: k) })], Node, Ct);
        foreach (var key in keys)
        {
            await Store.SetConcurrencyKeyMaxAsync(key, 1, Ct);
        }

        // Every small queue has a job waiting, so the queues page lists each.
        await Store.CreateJobsAsync([.. Enumerable.Range(0, _rareTemplates).Select(k => new NewJob("PlainJob", "{}", InventoryValues.SmallQueue(k)))], Node, Ct);
        for (var n = 0; n < _nodes; n++)
        {
            await Store.RecordHeartbeatAsync(new NodeHeartbeat(InventoryValues.NodeName(n), ["send-email"]), Ct);
        }

        var due = Anchor.AddDays(1);
        foreach (var name in Enumerable.Range(0, 149).Select(i => $"recurring-{i:D3}").Append(BusyRecurringJob).Append(MissingRecurringJob))
        {
            (await Store.AddRecurringJobAsync(Bellhop.Storage.Conformance.Checks.RecurringTriggerChecks.Hourly(name, new DateTimeOffset(due.UtcTicks - (due.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero)), Ct)).Should().BeTrue();
        }

        _notificationLease = (await Store.TakeNotificationLeaseAsync(Node, _lease, Ct))!.Token;
    }

    /// <summary>One half's copies of the templates and its share of the records that grow with use.</summary>
    private async Task SeedHalfAsync(int half, IReadOnlyList<JobClones.Template> templates)
    {
        var copies = await JobClones.WriteAsync(_server.AdminDatabase, Namespace, templates, half, _rounds, _roundsPerCall, Anchor, TimeSpan.FromDays(30));
        copies.Should().Be(templates.Sum(t => (long)t.Copies));

        for (var i = 0; i < 300; i++)
        {
            await Store.CreateOccurrenceAsync(new NewOccurrence(BusyRecurringJob, new NewJob("PlainJob", "{}", "recurring"), OverlapPolicy.Skip, 1), Node, Ct);
        }

        var missing = (await Store.GetRecurringJobAsync(MissingRecurringJob, Ct))!;
        for (var i = 0; i < 1_200; i++)
        {
            var at = missing.NextRunAt!.Value;
            var write = await Store.WriteRecurringJobAsync(
                new RecurringJobWrite(missing, missing with { NextRunAt = at.AddHours(1) }, missed: new MissedInstants(at, at, 1, 1, RecurringMissDropReason.ScheduleChange)), Node, Ct);
            missing = write!.Written!;
        }

        for (var i = 0; i < 1_200; i++)
        {
            await Store.WriteNodeSampleAsync(InventoryValues.Sample(InventoryValues.NodeName(i % _nodes), Anchor.AddMinutes(-((2 * i) + half))), Ct);
        }

        for (var i = 0; i < 150; i++)
        {
            await Store.RecordLaunchAsync(
                new NewLaunch { Kind = LaunchKind.RunNow, JobName = "send-email", JobId = FanOutParent, LaunchedBy = "operator", LaunchedAt = Anchor }, NewLaunch.MaxKeep, Ct);
        }

        for (var i = 0; i < 60; i++)
        {
            var delivery = await Store.CreateNotificationDeliveryAsync(_notificationLease, new NewNotificationDelivery { Rule = "dead-letters", Subject = $"subject-{half}-{i}" }, Ct);
            (await Store.UpdateNotificationDeliveryAsync(_notificationLease, new NotificationDeliveryUpdate { Id = delivery!.Id, State = NotificationDeliveryState.Failed, Attempts = 1, LastError = "refused" }, Ct)).Should().NotBeNull();
            await Store.CreateNotificationDeliveryAsync(_notificationLease, new NewNotificationDelivery { Rule = "dead-letters", Subject = $"quiet-{half}-{i}", State = NotificationDeliveryState.Suppressed }, Ct);
        }

        for (var i = 0; i < 120; i++)
        {
            (await Store.CreateApiKeyAsync(Bellhop.Storage.Conformance.Checks.ApiKeyStoreChecks.Key($"key-{half}-{i:D3}", dashboard: DashboardPath), Ct)).Should().BeTrue();
        }

        await Parallel.ForAsync(0, 300, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = Ct }, async (i, ct) =>
        {
            var batch = await Store.CreateBatchAsync(new NewBatch("nightly", [new NewJob("batch-step", "{}", "batches")], []), Node, ct);
            var member = batch.Members[0].JobId!;
            var claim = (await Store.ClaimJobByIdAsync(member, Node, _lease, ct)).Claimed!;
            (await Store.EndRunAsync(member, claim.LeaseToken, Node, RunOutcome.Succeeded(), ct)).Should().NotBeNull();
        });
    }
}
