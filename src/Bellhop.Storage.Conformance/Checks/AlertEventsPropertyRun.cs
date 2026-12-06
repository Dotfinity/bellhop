using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.EvaluationStore;
using static Bellhop.Storage.Conformance.Checks.NotificationEvaluationStoreChecks;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A seeded random run of the alerts' moves against a store: three alerts nodes take the notification lease,
/// pause past LeaseDuration (their token goes stale), crash and restart (their token is forgotten), and are configured
/// with rule versions that are edited, rolled back, renamed and removed, while jobs are dead-lettered (each also a failed
/// first attempt), requeued and dead-lettered again, and occurrences are missed, at random moments between the nodes'
/// evaluations. Observed throughout: an evaluation refused for its token changes nothing, and a version starts once;
/// at the end, no event has two deliveries for one rule name, and once every node runs one
/// version of each name for good, every event that version watches after its start is delivered.
/// </summary>
internal static class AlertEventsPropertyRun
{
    private static readonly TimeSpan _leaseDuration = TimeSpan.FromMinutes(1);

    private static readonly ImmutableArray<string> _nodeIds = ["a1", "a2", "a3"];

    // Each name's versions. Every version of a name watches one kind of event, but "fail" at 2, which a job of one
    // attempt never reaches: its edit to 1 and back moves the name between owing everything and owing nothing.
    private static readonly IReadOnlyList<(string Name, ImmutableArray<NotificationRule> Versions)> _names =
    [
        ("dl", [DeadLetters("dl")]),
        ("dl-renamed", [DeadLetters("dl-renamed")]),
        ("fail", [Failures(1, "fail"), Failures(2, "fail")]),
        ("late", [Late(TimeSpan.FromMinutes(1), "late"), Late(TimeSpan.FromMinutes(2), "late")]),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs <paramref name="steps"/> random moves from <paramref name="seed"/> on the store and checks what is observed; counts each kind of move in <paramref name="seen"/>.</summary>
    public static async Task RunAsync(EvaluationStore s, int seed, int steps, IDictionary<string, int> seen)
    {
        var random = new Random(seed);
        var nodes = _nodeIds.ToDictionary(id => id, _ => new Node());
        foreach (var node in nodes.Values)
        {
            foreach (var (name, versions) in _names)
            {
                node.Versions[name] = versions[0];
            }
        }

        var events = new List<(string Kind, string Subject)>();
        var starts = new Dictionary<NotificationRule, int>();
        var lastEvaluated = new Dictionary<string, NotificationRule>();
        var deadLettered = new List<JobId>();
        var lastTaker = _nodeIds[0];

        void Count(string move) => seen[move] = seen.TryGetValue(move, out var n) ? n + 1 : 1;

        for (var step = 0; step < steps; step++)
        {
            // Most moves are the latest taker's, so most evaluations land; the others' are refused or take a free lease.
            var nodeId = random.Next(4) == 0 ? _nodeIds[random.Next(_nodeIds.Length)] : lastTaker;
            var node = nodes[nodeId];
            switch (random.Next(16))
            {
                case 0 or 1:
                {
                    var id = await DeadLetterAsync(s.Store);
                    deadLettered.Add(id);
                    events.Add(("dead-letter", id.Value));
                    events.Add(("failure", id.Value));
                    Count("dead-lettered");
                    break;
                }

                case 2 when deadLettered.Count > 0:
                {
                    var id = deadLettered[random.Next(deadLettered.Count)];
                    await RequeueAsync(s.Store, id);
                    await EndAttemptAsync(s.Store, id, await ClaimAsync(s.Store, id), JobTransitionReason.AttemptsExhausted, retry: false);
                    events.Add(("dead-letter", id.Value));
                    events.Add(("failure", id.Value));
                    Count("dead-lettered again");
                    break;
                }

                case 3 or 4:
                {
                    var name = $"r-{seed}-{step}";
                    await RecordMissAsync(s.Store, name, RecurringMissDropReason.Paused);
                    events.Add(("miss", name));
                    Count("missed");
                    break;
                }

                case 5:
                    if (await s.Store.TakeNotificationLeaseAsync(nodeId, _leaseDuration, Ct) is { } taken)
                    {
                        node.Token = taken.Token;
                        lastTaker = nodeId;
                        Count("lease taken");
                    }

                    break;

                case 6 or 7 or 8 or 9 or 10 or 11 when node.Token is { } token:
                {
                    var name = _names[random.Next(_names.Count)].Name;
                    if (node.Versions[name] is not { } rule)
                    {
                        break;
                    }

                    var before = await s.DeliveriesAsync();
                    await s.SettleAsync();
                    var result = await s.Store.EvaluateNotificationRuleAsync(token, Evaluation(rule, maxFirings: 1 + random.Next(3)), Ct);
                    if (result is null)
                    {
                        (await s.DeliveriesAsync()).Should().Equal(before, "seed {0} step {1}: a refused evaluation changes nothing", seed, step);
                        Count("refused for its token");
                        break;
                    }

                    if (result.Started)
                    {
                        starts.Should().NotContainKey(rule, "seed {0} step {1}: a version starts once", seed, step);
                        starts[rule] = events.Count;
                        Count("version started");
                    }
                    else
                    {
                        starts.Should().ContainKey(rule, "seed {0} step {1}: only a version the store records fires", seed, step);
                        if (lastEvaluated.TryGetValue(name, out var last) && last != rule)
                        {
                            Count("version came back");
                        }
                    }

                    lastEvaluated[name] = rule;
                    if (result.More)
                    {
                        Count("page full");
                    }

                    if (result.Deliveries.Count > 0)
                    {
                        Count("delivered");
                    }

                    break;
                }

                case 12:
                    await s.PassTimeAsync(_leaseDuration + TimeSpan.FromSeconds(1));
                    Count("paused past the lease");
                    break;

                case 13:
                    node.Token = null;
                    Count("crashed");
                    break;

                case 14:
                {
                    // A rolling deploy of an edit, or its rollback: the node runs the name's other version.
                    var (name, versions) = _names.Where(n => n.Versions.Length == 2).ElementAt(random.Next(2));
                    node.Versions[name] = node.Versions[name] == versions[0] ? versions[1] : versions[0];
                    Count("edited or rolled back");
                    break;
                }

                case 15:
                {
                    var (name, versions) = _names[random.Next(_names.Count)];
                    var pick = random.Next(versions.Length + 1);
                    node.Versions[name] = pick < versions.Length ? versions[pick] : null;
                    Count(pick < versions.Length ? "configured" : "removed");
                    break;
                }
            }
        }

        // Every node now runs one version of each name for good, and the lease stays with one of them.
        var final = _names.ToDictionary(n => n.Name, n => n.Versions[random.Next(n.Versions.Length)]);
        await s.PassTimeAsync(_leaseDuration + TimeSpan.FromSeconds(1));
        var lease = await s.LeaseAsync(_nodeIds[random.Next(_nodeIds.Length)], _leaseDuration);
        foreach (var rule in final.Values)
        {
            NotificationEvaluationResult result;
            do
            {
                result = await s.EvaluateAsync(lease, rule);
                if (result.Started)
                {
                    starts[rule] = events.Count;
                }
            }
            while (result.More || result.Started);
        }

        var delivered = (await s.DeliveriesAsync()).GroupBy(d => (d.Rule, d.Subject)).ToDictionary(g => g.Key, g => g.Count());
        foreach (var ((name, subject), count) in delivered)
        {
            var kind = Kind(_names.Single(n => n.Name == name).Versions[0]);
            count.Should().BeLessThanOrEqualTo(
                events.Count(e => e.Kind == kind && e.Subject == subject), "seed {0}: no event is delivered twice for {1} ({2})", seed, name, subject);
        }

        foreach (var (name, rule) in final)
        {
            if (Kind(rule) is not { } kind || !starts.TryGetValue(rule, out var start))
            {
                continue;
            }

            foreach (var owed in events.Skip(start).Where(e => e.Kind == kind).GroupBy(e => e.Subject))
            {
                delivered.GetValueOrDefault((name, owed.Key)).Should().BeGreaterThanOrEqualTo(
                    owed.Count(), "seed {0}: {1}'s final version owes every {2} after its start, {3} included", seed, name, kind, owed.Key);
                Count("owed and delivered");
            }
        }
    }

    // The kind of event a version watches: none for a threshold no job of one attempt reaches.
    private static string? Kind(NotificationRule rule) => rule.Trigger switch
    {
        NotificationTrigger.DeadLettered => "dead-letter",
        NotificationTrigger.RepeatedFailures => rule.Threshold == 1 ? "failure" : null,
        _ => "miss",
    };

    private sealed class Node
    {
        public string? Token { get; set; }

        public Dictionary<string, NotificationRule?> Versions { get; } = [];
    }
}
