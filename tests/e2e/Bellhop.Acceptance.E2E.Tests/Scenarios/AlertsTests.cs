using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The scenario run's alerts, per store, on the cluster's alerts node (AddAlerts with rules and channels from configuration):
/// a dead-letter alerted once through each channel, the notification lease handed over mid-run without an alert
/// repeated or lost, and the node-lost alert once the last worker is down. The webhook, Slack and Teams channels post to
/// the test's loopback server, one path each; the Logger channel logs event 1065 on the node that sends.
/// </summary>
public sealed partial class AlertsTests(DemoApps apps)
{
    // Every rule's message names the rule, the subject and the delivery, so each request is matched to its delivery.
    private const string _template = "alert {rule} {subject} {deliveryId}";

    private static readonly (string Rule, string Channel)[] _deadLetterRules =
        [("dead-webhook", "webhook"), ("dead-slack", "slack"), ("dead-teams", "teams"), ("dead-logger", "logger")];

    private const string _lostRule = "lost-worker";

    // Short, so the lost worker is alerted within seconds; a heartbeat goes every NodeLostAfter / 3 at most.
    private static readonly TimeSpan _nodeLostAfter = TimeSpan.FromSeconds(15);

    // A check every LeaseDuration / 3 and a send poll every 5 s: a wait past both, on a machine that may be loaded.
    private static readonly TimeSpan _settle = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _alertTimeout = TimeSpan.FromSeconds(90);

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "TECH-129")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "TECH-117")]
    [Trait("Req", "TECH-118")]
    [Trait("Req", "SCN-406")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "SCN-404")]
    [Trait("Req", "REQ-404")]
    public async Task DeadLettersAndALostWorker_AreAlertedOncePerRuleThroughEachChannel_AcrossALeaseHandover(ScenarioStore store)
    {
        await using var server = LoopbackHttpServer.Start();
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-alerts", Settings(server.Address));
        var record = cluster.Record;
        // On SQLite and the in-memory store the one node is the worker, the client and the alerts node.
        var client = cluster.Client;
        var holder = cluster.Reader;

        await record.StepAsync("Alerts through each channel", "TECH-129, REQ-400, REQ-407, TECH-115 to TECH-118: a dead-lettered job is alerted once by each rule, through the webhook, Slack, Teams and Logger channels, by the alerts node", async observed =>
        {
            var taken = await holder.WaitForEventAsync(1035, "takes the notification lease");
            foreach (var rule in _deadLetterRules.Select(r => r.Rule).Append(_lostRule))
            {
                await cluster.WaitForEventAsync(1078, $"starts rule {rule}", l => l.State.GetValueOrDefault("Rule") == rule);
            }

            var id = await DeadLetterAsync(client, "e0");
            await AlertedAsync(cluster, server, id);
            // Read again once a resend would have come.
            await Task.Delay(_settle, AcceptanceRun.Ct);
            var alerts = Alerts(cluster, server).Where(a => a.Subject == id).ToList();
            observed.Add($"{holder.Name} logged {taken.EventId}: {taken.Message}; job {id} dead-lettered; {Describe(alerts)}");
            ShouldBeOncePerRule(alerts, id);
            alerts.Where(a => a.Channel == "logger").Should().OnlyContain(a => a.Node == holder.Name, "the lease holder sends");
        });
        record.NotRun("SMTP channel", "TECH-119: an alert through SMTP email", "1.0 offers no SMTP channel: it is ST-079, in M3 (TECH-119 is a should)");

        const string HandoverStep = "Move the notification lease mid-run";
        const string HandoverExpected = "SCN-406, REQ-438, INV-412: the lease holder alerts e1 and stops holding the lease; e2 is dead-lettered meanwhile; another alerts node takes the lease and alerts e2 once, and e1 is not alerted again";
        const string LostStep = "Stop the last worker";
        const string LostExpected = "SCN-404, REQ-404: once the last worker crashed and sent no heartbeat for NodeLostAfter, the alerts node alerts it once, though no worker runs; a worker that stopped cleanly is not alerted";
        if (store == ScenarioStore.InMemory)
        {
            const string Why = "the in-memory store lives in the one node's process, so no second node shares it and the store dies with its last worker";
            record.NotRun(HandoverStep, HandoverExpected, Why);
            record.NotRun(LostStep, LostExpected, Why);
        }
        else
        {
            NodeProcess lostWorker = null!;
            NodeProcess? cleanWorker = null;
            await record.StepAsync(HandoverStep, HandoverExpected, async observed =>
            {
                var e1 = await DeadLetterAsync(client, "e1");
                var first = await AlertedAsync(cluster, server, e1);
                string e2;
                NodeProcess taker;
                if (cluster.IsClustered)
                {
                    // The spec's handover: the holder pauses past the lease while another alerts node runs.
                    taker = await cluster.StartNodeAsync("alerts-2", ScenarioRoles.Alerts);
                    await holder.SuspendAsync();
                    try
                    {
                        e2 = await DeadLetterAsync(client, "e2");
                        observed.Add($"e1 {e1} alerted, then {holder.Name} was paused and e2 {e2} dead-lettered");
                        await taker.WaitForEventAsync(1035, "takes the notification lease", _alertTimeout);
                        await AlertedAsync(cluster, server, e2);
                    }
                    finally
                    {
                        await holder.ResumeAsync();
                    }

                    var lost = await holder.WaitForEventAsync(1036, "logs that it lost the notification lease");
                    observed.Add($"{taker.Name} took the lease; {holder.Name} resumed and logged {lost.EventId}");
                    lostWorker = cluster.Workers[0];
                    cleanWorker = cluster.Workers[1];
                }
                else
                {
                    // One node at a time on SQLite: the holder crashes, a worker without the alerts registration
                    // dead-letters e2 while no node can hold the lease, and an alerts node started after it takes it.
                    await holder.KillAsync();
                    var worker = await cluster.StartNodeAsync("worker-only", ScenarioRoles.Worker);
                    e2 = await DeadLetterAsync(worker, "e2");
                    (await worker.StopAsync()).Should().Be(0);
                    observed.Add($"e1 {e1} alerted, then {holder.Name} was killed; worker-only dead-lettered e2 {e2} and stopped");
                    taker = await cluster.StartNodeAsync("alerts-only", ScenarioRoles.Alerts);
                    await taker.WaitForEventAsync(1035, "takes the notification lease", _alertTimeout);
                    await AlertedAsync(cluster, server, e2);
                    lostWorker = holder;
                    cleanWorker = worker;
                }

                await Task.Delay(_settle, AcceptanceRun.Ct);
                var alerts = Alerts(cluster, server);
                observed.Add(Describe(alerts));
                ShouldBeOncePerRule(alerts, e1);
                ShouldBeOncePerRule(alerts, e2);
                alerts.Where(a => a.Subject == e1).Select(a => a.DeliveryId).Should().BeEquivalentTo(first.Select(a => a.DeliveryId), "e1 is not alerted again after the handover");
                alerts.Where(a => a.Subject == e2 && a.Channel == "logger").Should().OnlyContain(a => a.Node == taker.Name, "the node that took the lease alerts e2");
            });

            await record.StepAsync(LostStep, LostExpected, async observed =>
            {
                if (cluster.IsClustered)
                {
                    (await cleanWorker!.StopAsync()).Should().Be(0);
                    await lostWorker.KillAsync();
                }

                observed.Add($"{cleanWorker?.Name} (pid {cleanWorker?.Id}) stopped cleanly; {lostWorker.Name} (pid {lostWorker.Id}) crashed");
                var lost = await Poll.UntilAsync(
                    () => Task.FromResult(Alerts(cluster, server).Where(a => a.Rule == _lostRule).ToList()),
                    a => a.Any(x => x.Subject.Contains($":{lostWorker.Id}:", StringComparison.Ordinal)),
                    $"{_lostRule} alerts {lostWorker.Name}",
                    _alertTimeout);
                var running = cluster.Nodes.Where(n => !n.HasExited).Select(n => n.Name).ToList();
                await Task.Delay(_settle, AcceptanceRun.Ct);
                lost = [.. Alerts(cluster, server).Where(a => a.Rule == _lostRule)];
                observed.Add($"running when alerted: {string.Join(", ", running)}; {Describe(lost)}");
                lost.Should().ContainSingle("one worker crashed, and a clean stop is not a lost node")
                    .Which.Subject.Should().Contain($":{lostWorker.Id}:");
                cluster.Nodes.Where(n => n.Logs.Any(l => l.IsBellhop && l.EventId == 1004 && l.Message.Contains("worker yes", StringComparison.Ordinal)))
                    .Should().OnlyContain(n => n.HasExited, "no worker runs when the alert fires");
            });
        }

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }

    private static string Settings(Uri server)
    {
        var rules = _deadLetterRules.ToDictionary(r => r.Rule, r => (object)new { Trigger = "DeadLettered", r.Channel, Template = _template });
        rules[_lostRule] = new { Trigger = "NodeLost", Channel = "webhook", Template = _template };
        return JsonSerializer.Serialize(new
        {
            Bellhop = new
            {
                NodeLostAfter = _nodeLostAfter.ToString("c", CultureInfo.InvariantCulture),
                Notifications = new
                {
                    Rules = rules,
                    Channels = new Dictionary<string, object>
                    {
                        ["webhook"] = new { Type = "Webhook", Url = new Uri(server, "webhook") },
                        ["slack"] = new { Type = "Slack", Url = new Uri(server, "slack") },
                        ["teams"] = new { Type = "Teams", Url = new Uri(server, "teams") },
                        ["logger"] = new { Type = "Logger" },
                    },
                },
            },
        });
    }

    private static async Task<string> DeadLetterAsync(NodeProcess node, string tag)
    {
        var id = await node.CreateJobAsync($"doom {tag}");
        (await node.UntilFinishedAsync(id)).State.Should().Be(JobState.DeadLettered);
        return id;
    }

    // Waits until every dead-letter rule has alerted the job, and returns those alerts.
    private static async Task<List<(string Channel, string Rule, string Subject, string DeliveryId, string Node)>> AlertedAsync(
        ScenarioCluster cluster, LoopbackHttpServer server, string job) =>
        await Poll.UntilAsync(
            () => Task.FromResult(Alerts(cluster, server).Where(a => a.Subject == job).ToList()),
            alerts => _deadLetterRules.All(r => alerts.Any(a => a.Rule == r.Rule)),
            $"every dead-letter rule alerts job {job}",
            _alertTimeout);

    // Every alert received so far: the loopback server's requests, by path, and the Logger channel's 1065 entries.
    private static List<(string Channel, string Rule, string Subject, string DeliveryId, string Node)> Alerts(ScenarioCluster cluster, LoopbackHttpServer server)
    {
        var alerts = new List<(string Channel, string Rule, string Subject, string DeliveryId, string Node)>();
        foreach (var request in server.Received)
        {
            using var body = JsonDocument.Parse(request.Body);
            var message = Strings(body.RootElement).Select(s => AlertMessage().Match(s)).First(m => m.Success);
            alerts.Add((request.Target.Trim('/'), message.Groups["rule"].Value, message.Groups["subject"].Value, message.Groups["delivery"].Value, "http"));
        }

        foreach (var node in cluster.Nodes)
        {
            alerts.AddRange(node.Logs
                .Where(l => l.IsBellhop && l.EventId == 1065)
                .Select(l => ("logger", l.State["Rule"], Plain(l.State["Subject"]), l.State["DeliveryId"], node.Name)));
        }

        return alerts;
    }

    private static void ShouldBeOncePerRule(List<(string Channel, string Rule, string Subject, string DeliveryId, string Node)> alerts, string job)
    {
        foreach (var (rule, channel) in _deadLetterRules)
        {
            // Every request counts, so a delivery sent twice fails as two deliveries would.
            alerts.Where(a => a.Subject == job && a.Rule == rule)
                .Should().ContainSingle("rule {0} alerts job {1} with one request", rule, job);
            alerts.Where(a => a.Subject == job && a.Rule == rule).Should().OnlyContain(a => a.Channel == channel, "rule {0} sends through {1}", rule, channel);
        }
    }

    private static string Describe(IEnumerable<(string Channel, string Rule, string Subject, string DeliveryId, string Node)> alerts) =>
        "alerts: " + string.Join(", ", alerts.Select(a => $"{a.Channel} {a.Rule} {a.Subject} delivery {a.DeliveryId}{(a.Node == "http" ? "" : " on " + a.Node)}"));

    private static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => [Plain(element.GetString()!)],
        JsonValueKind.Object => element.EnumerateObject().SelectMany(p => Strings(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
        _ => [],
    };

    // Slack and Teams defang every value with a zero-width space after each '.', ':' and '@'.
    private static string Plain(string text) => text.Replace("\u200B", "", StringComparison.Ordinal);

    [GeneratedRegex(@"^alert (?<rule>\S+) (?<subject>\S+) (?<delivery>\d+)$")]
    private static partial Regex AlertMessage();
}
