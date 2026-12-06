using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The scenario run's deliberate failures of a Redis server, on Redis only: the new server the cluster starts on is
/// initialised without a report; a FLUSHALL while a job runs is detected, pauses claims, brings the code-defined
/// recurring job back and cancels a unique-key duplicate created during the pause; an operator acknowledges the reset
/// through the dashboard's API, as its page calls it; a restore of a snapshot saved before the flush is detected; and a
/// node started on a server whose maxmemory-policy evicts does not start.
/// </summary>
public sealed class RedisResetTests(DemoApps apps)
{
    private const string _recurring = "scenario-tick";
    private const string _uniqueKey = "invoice-7";
    private const string _snapshot = "before-flush.rdb";
    private const string _resetReason = "was reset at";

    // A reset pauses claims for one lease, and a node needs its passing health runs in a row, on a machine that may be loaded.
    private static readonly TimeSpan _recoveryTimeout = TimeSpan.FromSeconds(120);

    /// <summary>The Redis store, when the run selected it; no data, so the test is skipped, when it did not.</summary>
    public static TheoryData<ScenarioStore> Redis => [.. ScenarioStores.Selected.Select(r => r.Data).Where(s => s == ScenarioStore.Redis)];

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(Redis))]
    [Trait("Req", "SCN-503")]
    [Trait("Req", "SCN-500")]
    [Trait("Req", "REQ-526")]
    [Trait("Req", "SCN-508")]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "SCN-505")]
    [Trait("Req", "REQ-505")]
    public async Task ARedisServerFlushedRestoredOrEvicting_IsDetectedRecoveredAndAcknowledged_OrRefused(ScenarioStore store)
    {
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-redis-failures");
        var record = cluster.Record;
        using var dashboard = cluster.DashboardClient(cluster.AdminToken);

        await record.StepAsync(
            "Start on a new, empty server",
            "SCN-503: the first worker initialises the store (4316), no node reports a reset (4315, 4320), the dashboard shows none, and every node becomes Healthy",
            async observed =>
            {
                var initialised = await cluster.WaitForEventAsync(4316, "a worker initialised the store");
                var reset = await ReadResetAsync(dashboard);
                var health = await AllHealthyAsync(cluster);
                observed.Add($"{initialised.Node} logged 4316; events {RedisEvents(cluster, new())}; GET store/reset: {reset}; then {health}");
                cluster.Logged(4316).Should().ContainSingle("one node initialises the new server");
                cluster.Logged(4315, 4320).Should().BeEmpty("a new server is no reset");
                reset.Should().Be("""{"reset":null}""");
            });

        // What the flush step leaves for the steps after it.
        string? held = null;
        string? duplicate = null;
        string? duplicateAnswer = null;
        string? afterFlush = null;
        NodeProcess? runner = null;
        LogLine? detected = null;
        string? detectorName = null;
        DateTimeOffset? firstResetAt = null;
        var flushMarks = Marks(cluster);

        await record.StepAsync(
            "FLUSHALL under load",
            "SCN-500: the reset is detected once (4315, 4320, Error), the nodes reconcile (4317, 4318), and the code-defined recurring job scenario-tick is stored again and runs",
            async observed =>
            {
                await cluster.Server.SaveRedisSnapshotAsync(_snapshot);
                var created = (await cluster.Client.AskForAsync($"hold-unique default {_uniqueKey} unique-held", "created ")).Split(' ');
                created[1].Should().Be("new");
                held = created[0];
                runner = await cluster.RunOfAsync(held, timeout: _recoveryTimeout);

                // The runner is frozen across the flush and the enqueue, so its lease renewal, every third of a lease,
                // cannot re-create its job's record, and take the key back, before the duplicate is created.
                await runner.SuspendAsync();
                string flushed;
                try
                {
                    flushed = (await cluster.Server.RedisCliAsync("flushall")).Trim();
                    duplicateAnswer = await cluster.Client.AskForAsync($"hold-unique default {_uniqueKey} unique-dup", "created ");
                    afterFlush = await cluster.Client.CreateJobAsync("enqueue after-flush");
                }
                finally
                {
                    await runner.ResumeAsync();
                }

                duplicate = duplicateAnswer.Split(' ')[0];
                observed.Add($"job {held} (unique key {_uniqueKey}) ran on {runner.Name}, which was paused while FLUSHALL answered {flushed}, " +
                    $"a duplicate was created ({duplicateAnswer}) and job {afterFlush} enqueued");
                flushed.Should().Be("OK");

                var (detector, line) = await cluster.WaitForEventAsync(4315, "a worker detected the reset", timeout: _recoveryTimeout);
                detected = line;
                detectorName = detector;
                var workers = cluster.Workers.Select(w => w.Name).ToList();
                var reconciled = await Poll.UntilAsync(
                    () => Task.FromResult(Since(cluster, flushMarks).Where(l => l.Line.EventId == 4318).Select(l => l.Node).Distinct().ToList()),
                    nodes => workers.All(nodes.Contains),
                    "every worker finished reconciling",
                    _recoveryTimeout);
                var joined = Since(cluster, flushMarks).Where(l => l.Line.EventId == 4317).Select(l => l.Node).Distinct().ToList();
                var ticksBefore = cluster.Runs().Count(r => r.Tag == "tick");
                var tick = await Poll.UntilAsync(
                    () => cluster.Client.GetRecurringAsync(_recurring),
                    r => r is not null,
                    $"{_recurring} is stored again",
                    _recoveryTimeout);
                var ticks = await Poll.UntilAsync(
                    () => Task.FromResult(cluster.Runs().Count(r => r.Tag == "tick")),
                    n => n > ticksBefore,
                    $"{_recurring} runs again after the reconciliation",
                    _recoveryTimeout);
                observed.Add($"{detector} logged 4315 {line.Level} (LastSeen {line.State.GetValueOrDefault("LastSeen")}, Marker {line.State.GetValueOrDefault("Marker")}); " +
                    $"4317 by {string.Join(", ", joined)}, 4318 by {string.Join(", ", reconciled)}; {_recurring} reads {tick}; tick runs {ticksBefore} when they had, then {ticks}; events {RedisEvents(cluster, flushMarks)}");
                cluster.Logged(4315).Should().ContainSingle("one node reports the reset");
                line.Level.Should().Be("Error");
                cluster.Logged(4320).Should().ContainSingle().Which.Node.Should().Be(detector, "the node that detected the reset says what it erased");
                joined.Should().Contain(workers.Where(w => w != detector), "every other worker joins the reconciliation the detecting one started");
                (tick!.Origin, tick.State).Should().Be(("Code", "Active"));
            });

        await record.StepAsync(
            "Claims pause after the flush",
            "redis REQ-526: no job is claimed until one LeaseDuration after the reset, by the store's clock; a job enqueued during the pause waits, then runs",
            async observed =>
            {
                var id = afterFlush ?? throw new InvalidOperationException("The flush step did not enqueue its job.");
                var job = await cluster.Client.UntilFinishedAsync(id, _recoveryTimeout);
                var history = (await cluster.Client.ReadHistoryAsync(id))!;
                var resetAt = ResetAt(await ReadResetAsync(dashboard));
                firstResetAt = resetAt;
                observed.Add($"reset at {resetAt:O}; job {id}: {history.Describe()}; runs {cluster.RunsOf(id)}");
                job.State.Should().Be(JobState.Succeeded);
                history.Should().ContainSingle(t => t.Reason == JobTransitionReason.Claimed)
                    .Which.At.Should().BeOnOrAfter(resetAt + ScenarioCluster.LeaseDuration, "claims resume one LeaseDuration after the reset");
            });

        await record.StepAsync(
            "A unique-key duplicate created during the pause",
            "SCN-508: the duplicate is accepted while the running job's record is gone; the run's renewal re-creates the record (4323) and cancels the duplicate with reason DuplicateAfterReset (4324); the duplicate never runs",
            async observed =>
            {
                var running = runner ?? throw new InvalidOperationException("The flush step did not run its held job.");
                var cancelled = await running.WaitForLogAsync(
                    l => l.IsBellhop && l.EventId == 4324 && l.State.GetValueOrDefault("CancelledJobId") == duplicate,
                    "logs that it cancelled the duplicate",
                    _recoveryTimeout);
                var recreated = running.Logs.FirstOrDefault(l => l.IsBellhop && l.EventId == 4323 && l.State.GetValueOrDefault("JobId") == held);
                var job = (await cluster.Client.GetJobAsync(duplicate!))!;
                var history = (await cluster.Client.ReadHistoryAsync(duplicate!))!;
                observed.Add($"duplicate {duplicateAnswer}; {running.Name} logged {(recreated is null ? "no 4323" : "4323 " + recreated.Level)}, 4324 {cancelled.Level} " +
                    $"for job {cancelled.State.GetValueOrDefault("JobId")}; the duplicate: {history.Describe()}; runs {cluster.RunsOf(duplicate!)}");
                duplicateAnswer.Should().EndWith(" new", "the flush took the key's lock with it, so the store accepts the duplicate");
                cancelled.State["JobId"].Should().Be(held);
                recreated.Should().NotBeNull("the run's renewal re-creates its record");
                job.State.Should().Be(JobState.Cancelled);
                history[^1].Reason.Should().Be(JobTransitionReason.DuplicateAfterReset);
                history.Should().NotContain(t => t.To == JobState.Processing, "the duplicate was never claimed");
                cluster.Runs().Should().NotContain(r => r.Tag == "unique-dup");

                await running.ReleaseAsync("unique-held");
                var finished = await cluster.Client.UntilFinishedAsync(held!, _recoveryTimeout);
                observed.Add($"held job released: {finished.State}, attempt {finished.Attempt}; runs {cluster.RunsOf(held!)}");
                finished.State.Should().Be(JobState.Succeeded, "the re-created run goes on and records its outcome");
            });

        await record.StepAsync(
            "Acknowledge the reset on the dashboard",
            "redis REQ-525: every node is Degraded naming the reset until an Admin acknowledges it with POST store/reset/acknowledge; then the dashboard shows it acknowledged (3012), the detecting node lets it go (4322) and every node becomes Healthy",
            async observed =>
            {
                var marks = Marks(cluster);
                var degraded = new List<string>();
                foreach (var node in cluster.Nodes)
                {
                    degraded.Add(await Poll.UntilAsync(
                        () => node.AskAsync("health"),
                        a => a.Contains(_resetReason, StringComparison.Ordinal),
                        $"{node.Name} reports the unacknowledged reset",
                        _recoveryTimeout));
                }

                var read = await ReadResetAsync(dashboard);
                observed.Add($"health: {string.Join(" / ", degraded.Distinct())}; GET store/reset: {read}");
                degraded.Should().OnlyContain(a => a.StartsWith("health Degraded ", StringComparison.Ordinal));
                read.Should().Contain("\"acknowledged\":false");

                var (status, answer) = await AcknowledgeAsync(dashboard, ResetAtText(read));
                var performed = await cluster.Client.WaitForEventAsync(3012, "logs the acknowledgement");
                var released = await cluster.WaitForEventAsync(4322, "the detecting node found the reset acknowledged", timeout: _recoveryTimeout);
                var health = await AllHealthyAsync(cluster);
                observed.Add($"POST store/reset/acknowledge: {(int)status} {answer}; {cluster.Client.Name} logged 3012 \"{performed.Message}\"; " +
                    $"{released.Node} logged 4322; events {RedisEvents(cluster, marks)}; then {health}");
                status.Should().Be(HttpStatusCode.OK);
                answer.Should().Contain("\"acknowledged\":true");
                released.Node.Should().Be(detectorName, "the node that detected the reset kept it to write its record again");
            });

        await record.StepAsync(
            "Restore a snapshot older than the marker the workers saw",
            "SCN-505: the server restarted on the snapshot saved before the flush is detected as a reset (4315, LastSeen past the restored marker) and recorded unacknowledged; claims pause again",
            async observed =>
            {
                var marks = Marks(cluster);
                await cluster.Server.RestartRedisFromSnapshotAsync(_snapshot);
                var (detector, line) = await Poll.UntilAsync(
                    () => Task.FromResult(Since(cluster, marks).FirstOrDefault(l => l.Line.EventId == 4315)),
                    l => l.Line is not null,
                    "a worker detected the restore",
                    _recoveryTimeout);
                var afterRestore = await cluster.Client.CreateJobAsync("enqueue after-restore");
                var read = await Poll.UntilAsync(
                    () => ReadResetAsync(dashboard),
                    r => r.Contains("\"acknowledged\":false", StringComparison.Ordinal),
                    "the dashboard shows the new reset",
                    _recoveryTimeout);
                var degraded = await Poll.UntilAsync(
                    () => cluster.Client.AskAsync("health"),
                    a => a.Contains(_resetReason, StringComparison.Ordinal),
                    $"{cluster.Client.Name} reports the reset",
                    _recoveryTimeout);
                observed.Add($"{detector} logged 4315 {line.Level} (LastSeen {line.State.GetValueOrDefault("LastSeen")}, Marker {line.State.GetValueOrDefault("Marker")}); " +
                    $"GET store/reset: {read}; {cluster.Client.Name}: {degraded}; events {RedisEvents(cluster, marks)}");
                var resetAt = ResetAt(read);
                var job = await cluster.Client.UntilFinishedAsync(afterRestore, _recoveryTimeout);
                var history = (await cluster.Client.ReadHistoryAsync(afterRestore))!;
                observed.Add($"job {afterRestore}, enqueued once the restore was detected: {history.Describe()}; runs {cluster.RunsOf(afterRestore)}");
                job.State.Should().Be(JobState.Succeeded);
                history.Should().ContainSingle(t => t.Reason == JobTransitionReason.Claimed)
                    .Which.At.Should().BeOnOrAfter(resetAt + ScenarioCluster.LeaseDuration, "claims resume one LeaseDuration after the restore's reset too");
                var lastSeen = long.Parse(line.State["LastSeen"], CultureInfo.InvariantCulture);
                var flushMarker = long.Parse((detected ?? throw new InvalidOperationException("The flush step saw no reset.")).State["Marker"], CultureInfo.InvariantCulture);
                lastSeen.Should().BeGreaterThanOrEqualTo(flushMarker, "the worker had seen the marker written after the flush, which the snapshot predates");
                resetAt.Should().BeAfter(firstResetAt ?? DateTimeOffset.MinValue, "the restore is a reset of its own");
            });

        await record.StepAsync(
            "Start a node on a server whose maxmemory-policy evicts",
            "redis REQ-505: the node refuses the server at its start, with a message naming maxmemory-policy; the host does not start",
            async observed =>
            {
                (await cluster.Server.RedisCliAsync("config", "set", "maxmemory-policy", "allkeys-lru")).Trim().Should().Be("OK");
                try
                {
                    var node = await cluster.SpawnNodeAsync("evicting-start", ScenarioRoles.Worker);
                    var exitCode = await node.WaitForExitAsync(_recoveryTimeout);
                    var failed = node.Logs.FirstOrDefault(l => l.IsBellhop && l.EventId == 1002);
                    var events = node.Logs.Where(l => l.Level is "Error" or "Critical" || (l.IsBellhop && l.EventId >= 1000))
                        .Select(l => $"{l.EventId} {l.Level} ({l.Category})").Distinct();
                    observed.Add($"maxmemory-policy allkeys-lru; {node.Name} exited with {exitCode}; logged {string.Join(", ", events)}; " +
                        $"1002 \"{failed?.Message}\": {Lines.FirstLine(failed?.Error)}");
                    exitCode.Should().NotBe(0);
                    failed.Should().NotBeNull("the node logs that it failed to start");
                    failed!.Error.Should().Contain("maxmemory-policy").And.Contain("allkeys-lru");
                    node.Logs.Should().NotContain(l => l.IsBellhop && l.EventId == 1004, "the node never runs");
                }
                finally
                {
                    await cluster.Server.RedisCliAsync("config", "set", "maxmemory-policy", "noeviction");
                }
            });

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }

    // GET store/reset, as the dashboard's page reads it: {"reset":null}, or the reset with resetAt and acknowledged.
    private static async Task<string> ReadResetAsync(HttpClient dashboard)
    {
        using var response = await dashboard.GetAsync(new Uri("api/store/reset", UriKind.Relative), AcceptanceRun.Ct);
        var body = await response.Content.ReadAsStringAsync(AcceptanceRun.Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "an Admin reads the store's reset: {0}", body);
        return body;
    }

    // POST store/reset/acknowledge with the resetAt as read, as the page sends it.
    private static async Task<(HttpStatusCode Status, string Body)> AcknowledgeAsync(HttpClient dashboard, string resetAt)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { resetAt }), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await dashboard.PostAsync(new Uri("api/store/reset/acknowledge", UriKind.Relative), content, AcceptanceRun.Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(AcceptanceRun.Ct));
    }

    private static string ResetAtText(string read)
    {
        using var document = JsonDocument.Parse(read);
        return document.RootElement.GetProperty("reset").GetProperty("resetAt").GetString()!;
    }

    private static DateTimeOffset ResetAt(string read) => DateTimeOffset.Parse(ResetAtText(read), CultureInfo.InvariantCulture);

    // Every node's health once each answers Healthy, as "node: answer" for the record.
    private static async Task<string> AllHealthyAsync(ScenarioCluster cluster)
    {
        var answers = new List<string>();
        foreach (var node in cluster.Nodes.Where(n => !n.HasExited))
        {
            var answer = await Poll.UntilAsync(
                () => node.AskAsync("health"),
                a => a.StartsWith("health Healthy", StringComparison.Ordinal),
                $"{node.Name} reports Healthy",
                _recoveryTimeout);
            answers.Add($"{node.Name}: {answer}");
        }

        return string.Join(" / ", answers);
    }

    // How many lines each node has logged so far, to read what it logs after.
    private static Dictionary<string, int> Marks(ScenarioCluster cluster) => cluster.Nodes.ToDictionary(n => n.Name, n => n.Logs.Count);

    private static List<(string Node, LogLine Line)> Since(ScenarioCluster cluster, Dictionary<string, int> marks) =>
        [.. cluster.Nodes.SelectMany(n => n.Logs.Skip(marks.GetValueOrDefault(n.Name)).Where(l => l.IsBellhop).Select(l => (n.Name, l)))];

    // The Redis store's events, and the dashboard's actions, each node logged since the marks, as "node: id id ...".
    private static string RedisEvents(ScenarioCluster cluster, Dictionary<string, int> marks) => string.Join(
        ", ",
        Since(cluster, marks)
            .Where(l => l.Line.EventId is (>= 4300 and < 4400) or 3012)
            .GroupBy(l => l.Node)
            .Select(g => $"{g.Key}: {string.Join(' ', g.Select(l => l.Line.EventId))}"));
}
