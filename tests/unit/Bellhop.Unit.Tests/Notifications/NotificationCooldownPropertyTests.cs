using Bellhop.Notifications;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// Random runs against the in-memory store on a fake clock: firings for random rules and subjects, floods, test
/// requests, channel outcomes (accepted, rejected, claimed and then unreachable), digest passes and clock moves shorter
/// and longer than the cooldown. Every decision and every digest is compared with a reference model of the cooldowns,
/// written from the specification's sentences as IntegrationsNotifications.tla's RuleFires, ChannelAccepts,
/// ChannelRejects, SubjectCooldownEnds and RuleCooldownEnds, with the ends timed; and the model's invariants are checked
/// on what the store recorded.
/// </summary>
public sealed class NotificationCooldownPropertyTests
{
    private static readonly TimeSpan _cooldown = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan[] _moves =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(9), _cooldown - TimeSpan.FromTicks(1), _cooldown, TimeSpan.FromMinutes(11), TimeSpan.FromMinutes(25),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The model's bounds (one rule, two subjects, cap 1 or 2, two attempts) and the defaults.</summary>
    [Theory]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "INV-410")]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "TECH-12")]
    [InlineData(1, 2, 1, 2, 150, 120)]
    [InlineData(1, 2, 2, 2, 150, 120)]
    [InlineData(2, 15, 10, 5, 60, 400)]
    public async Task RandomFiringsOutcomesTestsDigestsAndClockMoves_MatchTheReferenceModel_AndKeepTheCooldownInvariants(
        int rules, int subjects, int cap, int maxAttempts, int seeds, int steps)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);

        await RandomCases.ForAllAsync(seeds, random => RunAsync(random, new(rules, subjects, cap, maxAttempts, steps), seen));

        var floors = new Dictionary<string, int>
        {
            ["pending"] = seeds,
            ["duplicate"] = seeds,
            ["capped"] = seeds,
            ["duplicate with the cap reached"] = 5,
            ["digest"] = seeds / 2,
            ["digest delayed by a pending delivery"] = 5,
            ["firing held by a pending opener past the length"] = 5,
            ["opener failed"] = 5,
            ["pending after a failed opener"] = 5,
            ["capped after a failed opener"] = 2,
            ["sent after the length"] = 5,
            ["test delivery created"] = 5,
            ["test delivery sent"] = 5,
            ["digest sent"] = 5,
            ["digest failed"] = 1,
            ["test delivery failed"] = 1,
        };
        var summary = string.Join(", ", seen.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"));
        foreach (var (move, floor) in floors)
        {
            seen.GetValueOrDefault(move).Should().BeGreaterThanOrEqualTo(floor, "the runs must exercise \"{0}\"; seen {1}", move, summary);
        }
    }

    private static async Task RunAsync(Random random, Bounds bounds, Dictionary<string, int> seen)
    {
        var time = new FakeTimeProvider(ConformanceTime.Start);
        var store = new InMemoryJobStore(time);
        var lease = (await store.TakeNotificationLeaseAsync("a1", TimeSpan.FromDays(3650), Ct))!;
        var rules = Enumerable.Range(0, bounds.Rules).Select(r => $"rule-{r}").ToList();
        var subjects = Enumerable.Range(0, bounds.Subjects).Select(s => $"s{s}").ToList();
        (await store.PublishNotificationRulesAsync(
            lease.Token, [.. rules.Select(r => new PublishedNotificationRule(NotificationStoreChecks.Rule(r), NotificationRuleOrigin.Code, false))], Ct)).Should().BeTrue();
        var model = new CooldownModel(bounds.Cap, _cooldown);
        var sentAt = new Dictionary<long, DateTimeOffset>();
        var failedOpener = new HashSet<(string Rule, string Subject)>();

        void Count(string move) => seen[move] = seen.GetValueOrDefault(move) + 1;

        async Task FireAsync(string rule, string subject)
        {
            var now = time.GetUtcNow();
            var expected = model.Fire(rule, subject, now);
            var created = (await store.CreateRuleNotificationDeliveryAsync(lease.Token, NotificationCooldownStoreChecks.Firing(subject, bounds.Cap, rule), Ct))!;
            (created.State, created.IsCapped).Should().Be(expected, "the firing for ({0}, {1}) at {2} is decided as the model decides", rule, subject, now);
            model.Created(created.Id, rule, subject, expected.State, expected.IsCapped, now);
            Count(NotificationCooldownStoreChecks.Kind(created));
            if (expected.State == NotificationDeliveryState.Suppressed && !expected.IsCapped && model.CapReached(rule, now))
            {
                Count("duplicate with the cap reached");
            }

            if (expected.State == NotificationDeliveryState.Suppressed && !expected.IsCapped && model.OpenerIsPendingPastItsLength(rule, subject, now))
            {
                Count("firing held by a pending opener past the length");
            }

            if (failedOpener.Contains((rule, subject)))
            {
                NotificationCooldownStoreChecks.Kind(created).Should().NotBe(
                    NotificationCooldownStoreChecks.Duplicate, "a failed opener leaves no subject cooldown, so ({0}, {1}) is never a duplicate of it", rule, subject);
                Count(created.State == NotificationDeliveryState.Pending ? "pending after a failed opener" : "capped after a failed opener");
                if (created.State == NotificationDeliveryState.Pending)
                {
                    failedOpener.Remove((rule, subject));
                }
            }

            if (created.State == NotificationDeliveryState.Pending)
            {
                model.Deliveries.Values.Where(d => d.Id != created.Id && d.Counted && d.Rule == rule && d.Subject == subject)
                    .Should().NotContain(d => d.State == NotificationDeliveryState.Pending, "no subject cooldown ends while the delivery that opened it is pending");
            }
        }

        async Task WriteAsync(ModelDelivery delivery, NotificationDeliveryState state, int attempts, TimeSpan retryAfter)
        {
            var written = await store.UpdateNotificationDeliveryAsync(
                lease.Token,
                new() { Id = delivery.Id, State = state, Attempts = attempts, RetryAfter = retryAfter, LastError = state == NotificationDeliveryState.Sent ? null : "The channel answered 503." },
                Ct);
            written.Should().NotBeNull("delivery {0} is pending in the model", delivery.Id);
            (written!.State, written.Attempts, written.IsCapped).Should().Be((state, attempts, false));
            delivery.State = state;
            delivery.Attempts = attempts;
        }

        async Task OutcomeAsync(bool accepted, bool claimFirst)
        {
            var pending = model.Deliveries.Values.Where(d => d.State == NotificationDeliveryState.Pending).ToList();
            if (pending.Count == 0)
            {
                return;
            }

            var delivery = random.Pick(pending);
            var attempt = delivery.Attempts + 1;
            if (claimFirst)
            {
                await WriteAsync(delivery, NotificationDeliveryState.Pending, attempt, TimeSpan.FromMinutes(2));
            }

            var now = time.GetUtcNow();
            if (accepted)
            {
                await WriteAsync(delivery, NotificationDeliveryState.Sent, attempt, TimeSpan.Zero);
                sentAt[delivery.Id] = now;
                Count(delivery.IsTest ? "test delivery sent" : delivery.IsDigest ? "digest sent" : "counted delivery sent");
                if (delivery.Counted && now >= delivery.CreatedAt + _cooldown)
                {
                    Count("sent after the length");
                }

                return;
            }

            var failed = attempt >= bounds.MaxAttempts;
            await WriteAsync(delivery, failed ? NotificationDeliveryState.Failed : NotificationDeliveryState.Pending, attempt, TimeSpan.FromSeconds(10));
            if (failed && delivery.Counted)
            {
                failedOpener.Add((delivery.Rule, delivery.Subject));
                Count("opener failed");
            }
            else if (failed)
            {
                Count(delivery.IsTest ? "test delivery failed" : "digest failed");
            }
        }

        async Task TestAsync(string rule)
        {
            var existing = model.Deliveries.Values.SingleOrDefault(d => d.IsTest && d.Rule == rule && d.State == NotificationDeliveryState.Pending);
            var test = (await store.RequestNotificationTestAsync(rule, "dash-1", Ct))!;
            test.Should().BeEquivalentTo(new { Rule = rule, IsTest = true, IsCapped = false, State = NotificationDeliveryState.Pending }, "a test delivery is outside every cooldown");
            if (existing is not null)
            {
                test.Id.Should().Be(existing.Id, "a request while a test delivery is pending returns it");
                return;
            }

            model.Deliveries.Should().NotContainKey(test.Id);
            model.Deliveries[test.Id] = new(test.Id, rule, NotificationDelivery.TestSubject, IsTest: true, IsDigest: false, time.GetUtcNow()) { State = NotificationDeliveryState.Pending };
            Count("test delivery created");
        }

        async Task DigestPassAsync()
        {
            var now = time.GetUtcNow();
            if (model.HasRuleCooldownDelayedByAPendingDelivery(now))
            {
                Count("digest delayed by a pending delivery");
            }

            var (expected, ended) = model.EndRuleCooldowns(now);
            var digests = (await store.CreateNotificationDigestsAsync(lease.Token, Ct))!;
            digests.Select(Said).Should().Equal(expected, "the digest pass at {0} creates the digests the model expects, in order", now);
            foreach (var digest in digests)
            {
                (digest.State, digest.IsDigest, digest.IsTest, digest.IsCapped, digest.Subject).Should().Be(
                    (NotificationDeliveryState.Pending, true, false, false, NotificationDelivery.DigestSubject));
                model.Deliveries[digest.Id] = new(digest.Id, digest.Rule, digest.Subject, IsTest: false, IsDigest: true, now) { State = NotificationDeliveryState.Pending };
                Count("digest");
            }

            ended.Should().NotContain(d => d.State == NotificationDeliveryState.Pending, "no rule cooldown ends while a delivery created in it is pending");
        }

        for (var step = 0; step < bounds.Steps; step++)
        {
            var roll = random.Next(100);
            switch (roll)
            {
                case < 40:
                    await FireAsync(random.Pick(rules), random.Pick(subjects));
                    break;
                case < 44:
                    {
                        // A flood: one rule fires for many subjects at one moment.
                        var rule = random.Pick(rules);
                        for (var i = random.Next(1, (2 * bounds.Cap) + 2); i > 0; i--)
                        {
                            await FireAsync(rule, random.Pick(subjects));
                        }

                        break;
                    }

                case < 56:
                    await OutcomeAsync(accepted: true, claimFirst: random.Chance());
                    break;
                case < 66:
                    await OutcomeAsync(accepted: false, claimFirst: false);
                    break;
                case < 70:
                    await OutcomeAsync(accepted: false, claimFirst: true);
                    break;
                case < 75:
                    await TestAsync(random.Pick(rules));
                    break;
                case < 85:
                    await DigestPassAsync();
                    break;
                default:
                    time.Advance(random.Pick(_moves));
                    break;
            }
        }

        var stored = await store.AllDeliveriesAsync(Ct);
        stored.Select(d => (d.Id, d.State, d.IsCapped, d.IsTest, d.IsDigest, d.Attempts)).Should().Equal(
            model.Deliveries.Values.OrderBy(d => d.Id).Select(d => (d.Id, d.State, d.IsCapped, d.IsTest, d.IsDigest, d.Attempts)),
            "the store holds exactly the deliveries the model made, in the states written");
        ExpectOneSendPerSubjectCooldown(stored, sentAt);
        ExpectRuleCap(stored, model, bounds.Cap);
    }

    /// <summary>
    /// Inv_OneSendPerSubjectCooldown, from the store's record and the times of the sends alone: of two non-test deliveries
    /// sent for one rule and subject, the later was created only after the earlier one's subject cooldown had ended, which
    /// is once it was sent and its length had passed.
    /// </summary>
    private static void ExpectOneSendPerSubjectCooldown(IReadOnlyList<NotificationDelivery> stored, Dictionary<long, DateTimeOffset> sentAt)
    {
        foreach (var group in stored.Where(d => !d.IsTest && !d.IsDigest && d.State == NotificationDeliveryState.Sent).GroupBy(d => (d.Rule, d.Subject)))
        {
            var sent = group.OrderBy(d => d.Id).ToList();
            for (var i = 1; i < sent.Count; i++)
            {
                var (earlier, later) = (sent[i - 1], sent[i]);
                later.CreatedAt.Should().BeOnOrAfter(earlier.CreatedAt + _cooldown, "delivery {0} for {1} was sent within the subject cooldown of {2}", later.Id, group.Key, earlier.Id);
                later.CreatedAt.Should().BeOnOrAfter(sentAt[earlier.Id], "delivery {0} for {1} was created while {2} was still pending", later.Id, group.Key, earlier.Id);
            }
        }
    }

    /// <summary>
    /// Inv_RuleCap: within each rule cooldown the model saw open, the store created at most the cap non-test, non-digest
    /// deliveries Pending, so at most the cap were sent.
    /// </summary>
    private static void ExpectRuleCap(IReadOnlyList<NotificationDelivery> stored, CooldownModel model, int cap)
    {
        foreach (var (rule, from, until) in model.RuleCooldownSpans())
        {
            var made = stored.Where(d => d.Rule == rule && !d.IsTest && !d.IsDigest && d.Id >= from && d.Id < until && !d.IsCapped && d.State != NotificationDeliveryState.Suppressed).ToList();
            made.Should().HaveCountLessThanOrEqualTo(cap, "rule cooldown of {0} from delivery {1}", rule, from);
            made.Count(d => d.State == NotificationDeliveryState.Sent).Should().BeLessThanOrEqualTo(cap);
        }
    }

    private static (string Rule, int Deliveries, int Subjects, string Listed) Said(NotificationDelivery digest) =>
        (digest.Rule, digest.Digest!.SuppressedDeliveries, digest.Digest.SuppressedSubjects, string.Join(",", digest.Digest.Subjects));

    private sealed record Bounds(int Rules, int Subjects, int Cap, int MaxAttempts, int Steps);

    private sealed record ModelDelivery(long Id, string Rule, string Subject, bool IsTest, bool IsDigest, DateTimeOffset CreatedAt)
    {
        public NotificationDeliveryState State { get; set; }

        public bool IsCapped { get; init; }

        public int Attempts { get; set; }

        public bool Counted => !IsTest && !IsDigest;
    }

    /// <summary>
    /// The cooldowns as the specification states them, timed. A subject cooldown is open while the delivery that opened
    /// it is pending, or sent and its length has not passed; a failed one closes it. A rule cooldown is open while its
    /// length has not passed or a delivery created Pending in it is pending. Test deliveries and digests are outside.
    /// </summary>
    private sealed class CooldownModel(int cap, TimeSpan cooldown)
    {
        private readonly Dictionary<(string Rule, string Subject), long> _subjectOpeners = [];
        private readonly Dictionary<string, RuleCooldown> _latest = new(StringComparer.Ordinal);
        private readonly List<RuleCooldown> _notEnded = [];
        private readonly List<RuleCooldown> _all = [];

        public SortedDictionary<long, ModelDelivery> Deliveries { get; } = [];

        public (NotificationDeliveryState State, bool IsCapped) Fire(string rule, string subject, DateTimeOffset now)
        {
            if (SubjectOpen(rule, subject, now))
            {
                return (NotificationDeliveryState.Suppressed, false);
            }

            return CapReached(rule, now) ? (NotificationDeliveryState.Suppressed, true) : (NotificationDeliveryState.Pending, false);
        }

        public void Created(long id, string rule, string subject, NotificationDeliveryState state, bool capped, DateTimeOffset now)
        {
            Deliveries[id] = new(id, rule, subject, IsTest: false, IsDigest: false, now) { State = state, IsCapped = capped };
            if (capped)
            {
                Open(rule, now)!.Capped.Add(subject);
            }
            else if (state == NotificationDeliveryState.Pending)
            {
                _subjectOpeners[(rule, subject)] = id;
                if (Open(rule, now) is not { } open)
                {
                    open = new RuleCooldown(rule, id, now + cooldown);
                    _latest[rule] = open;
                    _notEnded.Add(open);
                    _all.Add(open);
                }

                open.Made.Add(id);
            }
        }

        public bool CapReached(string rule, DateTimeOffset now) => Open(rule, now) is { } open && open.Made.Count >= cap;

        public bool OpenerIsPendingPastItsLength(string rule, string subject, DateTimeOffset now) =>
            _subjectOpeners.TryGetValue((rule, subject), out var id) && Deliveries[id] is { State: NotificationDeliveryState.Pending } opener && now >= opener.CreatedAt + cooldown;

        public bool HasRuleCooldownDelayedByAPendingDelivery(DateTimeOffset now) =>
            _notEnded.Any(c => now >= c.EndsAt && c.Made.Any(id => Deliveries[id].State == NotificationDeliveryState.Pending));

        /// <summary>Ends the rule cooldowns that have ended, oldest first, and says the digest each one that capped gets.</summary>
        public (List<(string Rule, int Deliveries, int Subjects, string Listed)> Digests, List<ModelDelivery> CreatedInEnded) EndRuleCooldowns(DateTimeOffset now)
        {
            var digests = new List<(string, int, int, string)>();
            var createdInEnded = new List<ModelDelivery>();
            foreach (var ended in _notEnded.Where(c => !IsOpen(c, now)).ToList())
            {
                _notEnded.Remove(ended);
                createdInEnded.AddRange(ended.Made.Select(id => Deliveries[id]));
                if (ended.Capped.Count > 0)
                {
                    var distinct = ended.Capped.Distinct(StringComparer.Ordinal).ToList();
                    digests.Add((ended.Rule, ended.Capped.Count, distinct.Count, string.Join(",", distinct.Take(NotificationDigest.MaxSubjects))));
                }
            }

            return (digests, createdInEnded);
        }

        /// <summary>Each rule cooldown's rule, the id of the delivery that opened it, and the id that opened the rule's next.</summary>
        public IEnumerable<(string Rule, long From, long Until)> RuleCooldownSpans() =>
            _all.GroupBy(c => c.Rule).SelectMany(g =>
            {
                var spans = g.OrderBy(c => c.OpenerId).ToList();
                return spans.Select((c, i) => (c.Rule, c.OpenerId, i + 1 < spans.Count ? spans[i + 1].OpenerId : long.MaxValue));
            });

        private bool SubjectOpen(string rule, string subject, DateTimeOffset now) =>
            _subjectOpeners.TryGetValue((rule, subject), out var id) && Deliveries[id] switch
            {
                { State: NotificationDeliveryState.Pending } => true,
                { State: NotificationDeliveryState.Sent } opener => now < opener.CreatedAt + cooldown,
                _ => false,
            };

        private RuleCooldown? Open(string rule, DateTimeOffset now) => _latest.GetValueOrDefault(rule) is { } latest && IsOpen(latest, now) ? latest : null;

        private bool IsOpen(RuleCooldown cooldown, DateTimeOffset now) =>
            now < cooldown.EndsAt || cooldown.Made.Any(id => Deliveries[id].State == NotificationDeliveryState.Pending);

        private sealed record RuleCooldown(string Rule, long OpenerId, DateTimeOffset EndsAt)
        {
            public List<long> Made { get; } = [];

            public List<string> Capped { get; } = [];
        }
    }
}
