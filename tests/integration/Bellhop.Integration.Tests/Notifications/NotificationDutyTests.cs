using Bellhop.Hosting;
using Bellhop.Notifications;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The alerts registration in hosts the tests build, on one in-memory store whose clock only the test moves: which node
/// holds the notification lease, how it renews and hands it over, and that only the holder evaluates the rules. Each
/// node's own clock paces its checks; a check is done when the node has started its wait for the next one.
/// </summary>
public sealed class NotificationDutyTests
{
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(20);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-129")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "REQ-54")]
    [Trait("Req", "REQ-19")]
    [Trait("Req", "REQ-40")]
    public async Task AnAlertsOnlyNode_StartsWithoutTheDoNothingWarning_NamesTheAlertsInItsSummary_HoldsTheLease_AndEvaluatesTheRules_WithNoWorker()
    {
        var (store, _) = NewStore();
        await using var node = await StartAsync(store, b => b.AddAlerts(a => a.AddRule(NotificationStoreChecks.Rule("dead-letters"))));
        await RunChecksAsync(node, 3);

        node.Host.Node().State.Should().Be(NodeState.Running);
        node.Logged("NothingRegistered").Should().BeEmpty("the alerts registration is something to do");
        node.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should()
            .Contain("Registered: client no, worker no, alerts yes (1 notification rule), dashboard no");
        (await store.GetNotificationLeaseAsync(Ct))!.Node.Should().Be(node.Id);
        node.Logged("NotificationLeaseTaken").Should().ContainSingle();
        node.Logged("NotificationRulesEvaluated").Should().HaveCount(4, "the holder evaluates the rules at each check, the one at its start included");
        (await store.GetNotificationRulesAsync(Ct))!.Rules.Select(r => r.Rule.Name).Should().Equal("dead-letters");

        node.Host.Services.GetService<Bellhop.Nodes.BellhopWorker>().Should().BeNull();
        (node.Store.PromoteCalls, node.Store.RecoverCalls, node.Store.HeartbeatCalls, node.Store.SweepCalls, node.Store.DueReads)
            .Should().Be((0, 0, 0, 0, 0), "a node with the alerts and no worker runs no duty of the worker");
    }

    [Theory]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "INV-411")]
    [InlineData(2)]
    [InlineData(3)]
    public async Task OfSeveralAlertsNodes_OneTakesTheLease_AndRenewsItEveryHeartbeatInterval_WhileNoOtherTakesIt(int count)
    {
        var (store, clock) = NewStore();
        var nodes = new List<JobNode>();
        try
        {
            for (var i = 0; i < count; i++)
            {
                nodes.Add(await StartAsync(store, b => b.AddAlerts(a => a.AddRule(NotificationStoreChecks.Rule("dead-letters")))));
            }

            await RunChecksAsync(nodes, 1);
            var holder = (await store.GetNotificationLeaseAsync(Ct))!;
            holder.ExpiresAt.Should().Be(clock.Now + _lease, "the lease lasts LeaseDuration from its take, by the store's clock");

            for (var step = 1; step <= 6; step++)
            {
                clock.Now += _interval;
                await RunChecksAsync(nodes, 1);
                var lease = (await store.GetNotificationLeaseAsync(Ct))!;
                lease.Token.Should().Be(holder.Token, "step {0}: the holder keeps the lease by renewing it", step);
                lease.ExpiresAt.Should().Be(clock.Now + _lease, "step {0}: renewed every HeartbeatInterval", step);
            }

            nodes.Single(n => n.Id == holder.Node).Logged("NotificationRulesEvaluated").Should().HaveCount(8);
            foreach (var other in nodes.Where(n => n.Id != holder.Node))
            {
                other.Logged("NotificationLeaseTaken").Should().BeEmpty();
                other.Logged("NotificationRulesEvaluated").Should().BeEmpty("only the holder evaluates the rules");
            }
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "INV-411")]
    public async Task AHolderThatPausesPastTheLease_LosesItToAnotherNode_OnlyOnceLeaseDurationHasPassedSinceItsLastRenewal_AndItsPreparedWriteFails()
    {
        var (store, clock) = NewStore();
        await using var a1 = await StartAsync(store, Alerts);
        await RunChecksAsync(a1, 1);
        await using var a2 = await StartAsync(store, Alerts);
        await RunChecksAsync(a2, 1);
        var held = (await store.GetNotificationLeaseAsync(Ct))!;
        held.Node.Should().Be(a1.Id);

        // A long pause: a1's checks no longer reach the store, and it has a write ready from before.
        a1.Store.NotificationFailure = new TimeoutException("a1 is paused");
        var prepared = await RuleFirings.StartAsync(store, held.Token, "prepared", cap: 1);
        await RuleFirings.MissAsync(store, "job-1");
        clock.Now += _lease;
        await RunChecksAsync([a1, a2], 1);
        (await store.GetNotificationLeaseAsync(Ct))!.Token.Should().Be(held.Token, "at exactly LeaseDuration after the last renewal the lease still holds");
        a2.Logged("NotificationLeaseTaken").Should().BeEmpty();

        clock.Now += TimeSpan.FromTicks(1);
        await RunChecksAsync([a1, a2], 1);
        var taken = (await store.GetNotificationLeaseAsync(Ct))!;
        taken.Node.Should().Be(a2.Id, "once the lease expired, the other node takes it");
        a2.Logged("NotificationRulesEvaluated").Should().ContainSingle();

        a1.Store.NotificationFailure = null;
        await RunChecksAsync(a1, 1);
        a1.Logged("NotificationLeaseLost").Should().ContainSingle("a1 learns at its renewal that its lease ended");
        a1.Logged("NotificationRulesEvaluated").Should().HaveCount(2, "a1 evaluated at its two checks before its pause, and not since");
        (await RuleFirings.EvaluateAsync(store, held.Token, prepared)).Should().BeNull("a write a1 prepared under its old lease fails");
        (await store.AllDeliveriesAsync(Ct)).Should().BeEmpty();
        (await store.GetNotificationLeaseAsync(Ct))!.Token.Should().Be(taken.Token, "a1 does not take the lease back while a2 holds it");
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "INV-411")]
    public async Task AHolderThatCrashesAndIsRestarted_IsANewNode_ThatTakesTheLeaseOnlyOnceTheCrashedOnesExpired()
    {
        var (store, clock) = NewStore();
        var crashed = await StartAsync(store, Alerts);
        await RunChecksAsync(crashed, 1);
        var held = (await store.GetNotificationLeaseAsync(Ct))!;
        var crashedId = crashed.Id;

        // A crash leaves the lease behind: the process ends without reaching the store.
        crashed.Store.NotificationFailure = new IOException("the process died");
        await crashed.DisposeAsync();
        crashed.Logged("NotificationLeaseReleaseFailed").Should().ContainSingle();
        await using var restarted = await StartAsync(store, Alerts);
        await RunChecksAsync(restarted, 1);
        restarted.Id.Should().NotBe(crashedId, "a restarted process is a new instance");
        (await store.GetNotificationLeaseAsync(Ct))!.Token.Should().Be(held.Token, "the crashed node's lease has not expired");

        clock.Now += _lease + TimeSpan.FromTicks(1);
        await RunChecksAsync(restarted, 1);

        var taken = (await store.GetNotificationLeaseAsync(Ct))!;
        (taken.Node, taken.Token == held.Token).Should().Be((restarted.Id, false));
        restarted.Logged("NotificationRulesEvaluated").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    public async Task AStoppingHolder_ReleasesTheLease_SoAnotherNodeTakesItAtItsNextCheck_WithoutWaitingForItToExpire()
    {
        var (store, _) = NewStore();
        var a1 = await StartAsync(store, Alerts);
        await RunChecksAsync(a1, 1);
        await using var a2 = await StartAsync(store, Alerts);
        await RunChecksAsync(a2, 1);

        await a1.DisposeAsync();
        a1.Logged("NotificationLeaseReleased").Should().ContainSingle().Which.Message.Should().Contain("because it is stopping");
        await RunChecksAsync(a2, 1);

        (await store.GetNotificationLeaseAsync(Ct))!.Node.Should().Be(a2.Id, "the store's clock has not moved, so the lease was released, not expired");
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    public async Task WithLeaseDurationOf30Seconds_TheLeaseLasts30Seconds_AndIsRenewedEvery10()
    {
        var (store, clock) = NewStore();
        await using var node = await StartAsync(store, b => Alerts(b.Configure(o => o.LeaseDuration = TimeSpan.FromSeconds(30))), TimeSpan.FromSeconds(10));
        await RunChecksAsync(node, 1, TimeSpan.FromSeconds(10));
        (await store.GetNotificationLeaseAsync(Ct))!.ExpiresAt.Should().Be(clock.Now + TimeSpan.FromSeconds(30));

        clock.Now += TimeSpan.FromSeconds(10);
        await RunChecksAsync(node, 1, TimeSpan.FromSeconds(10));

        (await store.GetNotificationLeaseAsync(Ct))!.ExpiresAt.Should().Be(clock.Now + TimeSpan.FromSeconds(30));
        node.Timers!.StartsOf(TimeSpan.FromSeconds(10)).Should().HaveCount(3, "a check runs every LeaseDuration / 3");
        node.Logged("NotificationLeaseTaken").Should().ContainSingle().Which.Message.Should().Contain("lasts 00:00:30").And.Contain("every 00:00:10");
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    public async Task WithNoNotificationRules_AnAlertsNodeTakesNoLease()
    {
        var (store, _) = NewStore();
        await using var node = await StartAsync(store, b => b.AddAlerts());

        await RunChecksAsync(node, 3);

        node.Store.NotificationLeaseCalls.Should().Be(0);
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull();
        node.Logged("NotificationRulesEvaluated").Should().BeEmpty();
        node.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain("alerts yes (0 notification rules)");
    }

    public static TheoryData<bool, bool> WithoutAlerts => new() { { false, false }, { true, false }, { false, true }, { true, true } };

    [Theory]
    [Trait("Req", "REQ-59")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "INV-411")]
    [MemberData(nameof(WithoutAlerts))]
    public async Task ANodeWithoutTheAlertsRegistration_RunsNoNotificationCheck_WithOrWithoutTheWorker_WhileAnAlertsNodeBesideItDoes(bool client, bool worker)
    {
        var (store, clock) = NewStore();
        var configured = new Dictionary<string, string?>
        {
            ["Bellhop:Notifications:Rules:dead-letters:Trigger"] = "DeadLettered",
            ["Bellhop:Notifications:Rules:dead-letters:Channel"] = "ops",
        };
        await using var plain = await JobNode.StartAsync(store, worker: worker, client: client, configuration: configured, claims: false);
        for (var i = 0; i < 3; i++)
        {
            clock.Now += _interval;
            plain.Clock.Advance(_interval);
            if (worker)
            {
                await plain.RunHeartbeatsAsync();
            }
        }

        plain.Host.Services.GetService<NotificationDuty>().Should().BeNull();
        plain.Store.NotificationLeaseCalls.Should().Be(0);
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull();
        (await store.GetNotificationRulesAsync(Ct)).Should().BeNull();
        (await store.AllDeliveriesAsync(Ct)).Should().BeEmpty();
        plain.Logs.Entries.Where(e => e.EventId.Id is >= 1035 and <= 1044).Should().BeEmpty();

        await using var alerts = await StartAsync(store, b => b.AddAlerts(), configuration: configured);
        await RunChecksAsync(alerts, 1);
        (await store.GetNotificationLeaseAsync(Ct))!.Node.Should().Be(alerts.Id, "the node with the alerts registration takes the lease");
        plain.Store.NotificationLeaseCalls.Should().Be(0, "the others still run no check");
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-438")]
    public async Task AnAlertsNodeStillStarting_EvaluatesNoRuleAndTakesNoLease_UntilItIsMarkedRunning()
    {
        var (store, _) = NewStore();
        var observed = new ObservedStore(store) { SchemaFailure = new TimeoutException("the store is down") };
        await using var node = await StartAsync(observed, Alerts);

        for (var i = 0; i < 3; i++)
        {
            var reads = observed.SchemaReads;
            await Eventually.Async(() => observed.SchemaReads > reads, "the node tried the store again", () => node.Clock.Advance(TimeSpan.FromSeconds(30)));
        }

        node.Host.Node().State.Should().Be(NodeState.Starting);
        observed.NotificationLeaseCalls.Should().Be(0);
        node.Logged("NotificationRulesEvaluated").Should().BeEmpty();

        observed.SchemaFailure = null;
        await Eventually.Async(() => node.Host.Node().State == NodeState.Running, "the node started", () => node.Clock.Advance(TimeSpan.FromSeconds(30)));
        await Eventually.Async(() => node.Logged("NotificationRulesEvaluated").Count > 0, "the running node evaluated the rules");
        (await store.GetNotificationLeaseAsync(Ct))!.Node.Should().Be(node.Id);
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task AConfiguredRuleThatIsNotValid_FailsTheStart_NamingIt_BeforeTheStoreIsTouched()
    {
        var (store, _) = NewStore();
        var node = JobNode.Create(store, client: false, configure: b => Alerts(b), configuration: new Dictionary<string, string?>
        {
            ["Bellhop:Notifications:Rules:late:Trigger"] = "RecurringLate",
            ["Bellhop:Notifications:Rules:late:Channel"] = "ops",
        });
        await using (node)
        {
            var failure = await FluentActions.Awaiting(() => node.Host.StartAsync(Ct)).Should().ThrowAsync<InvalidOperationException>();

            failure.Which.Message.Should().Contain("The notification rule \"late\" in configuration section Bellhop:Notifications:Rules has no tolerance");
            node.Store.SchemaReads.Should().Be(0, "the rules are checked before the store is touched");
        }
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task TheHolderPublishesTheMergedRules_TheCodesDefinitionReplacingTheConfigurationsOfTheSameName()
    {
        var (store, _) = NewStore();
        var code = new NotificationRule { Name = "backlog", Trigger = NotificationTrigger.QueueDepth, Channel = "pager", Threshold = 50 };
        await using var node = await StartAsync(
            store,
            b => b.AddAlerts(a => a.AddRule(code)),
            configuration: new Dictionary<string, string?>
            {
                ["Bellhop:Notifications:Rules:Backlog:Trigger"] = "QueueDepth",
                ["Bellhop:Notifications:Rules:Backlog:Channel"] = "ops",
                ["Bellhop:Notifications:Rules:Backlog:Threshold"] = "1000",
                ["Bellhop:Notifications:Rules:nodes:Trigger"] = "NodeLost",
                ["Bellhop:Notifications:Rules:nodes:Channel"] = "ops",
            });
        await RunChecksAsync(node, 1);

        var published = (await store.GetNotificationRulesAsync(Ct))!;
        published.Node.Should().Be(node.Id);
        published.Rules.Should().Equal(
            new PublishedNotificationRule(code, NotificationRuleOrigin.Code, OverridesConfiguration: true),
            new PublishedNotificationRule(new NotificationRule { Name = "nodes", Trigger = NotificationTrigger.NodeLost, Channel = "ops" }, NotificationRuleOrigin.Configuration, false));
        node.Logged("NodeRunning").Should().ContainSingle().Which.Message.Should().Contain("alerts yes (2 notification rules)");
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task AReloadOfTheConfiguredRules_IsPublishedAtTheNextCheck_AndOneThatIsNotValid_IsRefusedAsAWhole_AndLoggedOnce()
    {
        var (store, _) = NewStore();
        var configuration = new ReloadableConfiguration(new Dictionary<string, string?>
        {
            ["Bellhop:Notifications:Rules:nodes:Trigger"] = "NodeLost",
            ["Bellhop:Notifications:Rules:nodes:Channel"] = "ops",
        });
        var node = JobNode.Create(store, client: false, configure: b => b.AddAlerts(), recordTimers: true);
        ((Microsoft.Extensions.Configuration.IConfigurationBuilder)node.Host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()).Add(configuration);
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => Checks(node, _interval) >= 1, "the node's first notification check was done");

            configuration.Reload(new Dictionary<string, string?>
            {
                ["Bellhop:Notifications:Rules:nodes:Trigger"] = "NodeLost",
                ["Bellhop:Notifications:Rules:nodes:Channel"] = "pager",
                ["Bellhop:Notifications:Rules:backlog:Trigger"] = "QueueDepth",
                ["Bellhop:Notifications:Rules:backlog:Channel"] = "ops",
                ["Bellhop:Notifications:Rules:backlog:Threshold"] = "10",
            });
            await RunChecksAsync(node, 1);

            (await store.GetNotificationRulesAsync(Ct))!.Rules.Select(r => (r.Rule.Name, r.Rule.Channel)).Should().Equal(("backlog", "ops"), ("nodes", "pager"));
            node.Logged("NotificationRulesApplied").Should().ContainSingle().Which.Message.Should()
                .Contain("Added: \"backlog\"; changed: \"nodes\"; removed: none.");

            configuration.Reload(new Dictionary<string, string?>
            {
                ["Bellhop:Notifications:Rules:nodes:Trigger"] = "NodeLost",
                ["Bellhop:Notifications:Rules:nodes:Channel"] = "ops",
                ["Bellhop:Notifications:Rules:backlog:Trigger"] = "QueueDepth",
            });
            await RunChecksAsync(node, 2);

            (await store.GetNotificationRulesAsync(Ct))!.Rules.Select(r => (r.Rule.Name, r.Rule.Channel)).Should().Equal(
                [("backlog", "ops"), ("nodes", "pager")], "a reload with a rule that is not valid changes no rule");
            node.Logged("NotificationRulesRefused").Should().ContainSingle("a refusal is logged once until its problems change")
                .Which.Message.Should().Contain("The notification rule \"backlog\" in configuration section Bellhop:Notifications:Rules has no Channel");
            node.Logged("NotificationRulesEvaluated").Should().HaveCount(4, "the node keeps evaluating the rules it had");

            configuration.Reload(new Dictionary<string, string?>());
            await RunChecksAsync(node, 1);

            node.Logged("NotificationLeaseReleased").Should().ContainSingle().Which.Message.Should().Contain("because it has no notification rules");
            (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull();
            (await store.GetNotificationRulesAsync(Ct))!.Rules.Should().BeEmpty("the node published that it has no rules before it let the lease go");
        }
    }

    [Fact]
    [Trait("Req", "INV-411")]
    public async Task AFailingCheck_IsAWarningOnce_ThenDebugWhileItLasts_AndItsEndIsLogged_AndAFailedCheckEvaluatesNothing()
    {
        var (store, _) = NewStore();
        await using var node = await StartAsync(store, Alerts);
        await RunChecksAsync(node, 1);

        node.Store.NotificationFailure = new TimeoutException("the store is slow");
        await RunChecksAsync(node, 3);
        node.Store.NotificationFailure = null;
        await RunChecksAsync(node, 1);

        node.Logged("NotificationCheckFailed").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        node.Logged("NotificationCheckStillFailing").Should().HaveCount(2);
        node.Logged("NotificationCheckRecovered").Should().ContainSingle().Which.Message.Should().Contain("after 3 failed checks");
        node.Logged("NotificationRulesEvaluated").Should().HaveCount(3, "the checks that failed evaluated nothing");
    }

    /// <summary>
    /// Hosted nodes: two or three alerts nodes, whose checks run at random moments while the store's time
    /// moves on, a node pausing past the lease and resuming, and a node crashing and being restarted; and at each step
    /// every node lands a delivery write it prepared under the lease it last held. At each instant of the store's clock
    /// at most one node evaluates, the holder, and a prepared write lands only while its lease is the one held.
    /// </summary>
    [Theory]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "TECH-12")]
    [MemberData(nameof(Clusters))]
    public async Task AlertsNodesPausingCrashingAndWritingAtRandomMoments_EvaluateAndWriteOnlyWhileHoldingTheLease(int count, int seed)
    {
        var random = new Random(seed);
        var (store, clock) = NewStore();
        var nodes = new List<JobNode>();
        var lastHeld = new Dictionary<string, string>(StringComparer.Ordinal);
        NotificationEvaluation? prepared = null;
        try
        {
            for (var i = 0; i < count; i++)
            {
                nodes.Add(await StartAsync(store, Alerts));
            }

            for (var step = 0; step < 40; step++)
            {
                clock.Now += TimeSpan.FromSeconds(random.Next(0, 40));
                var index = random.Next(nodes.Count);
                switch (random.Next(8))
                {
                    case 0:
                        nodes[index].Store.NotificationFailure = new TimeoutException("paused");
                        break;
                    case 1:
                        nodes[index].Store.NotificationFailure = null;
                        break;
                    case 2:
                        nodes[index].Store.NotificationFailure = new IOException("crashed");
                        await nodes[index].DisposeAsync();
                        nodes[index] = await StartAsync(store, Alerts);
                        break;
                }

                var evaluated = nodes.ToDictionary(n => n, n => n.Logged("NotificationRulesEvaluated").Count);
                var checking = nodes.Where(_ => random.Next(3) > 0).ToList();
                await RunChecksAsync(checking, 1);
                var lease = await store.GetNotificationLeaseAsync(Ct);

                var evaluators = nodes.Where(n => n.Logged("NotificationRulesEvaluated").Count > evaluated[n]).ToList();
                evaluators.Should().HaveCountLessThanOrEqualTo(1, "seed {0}, step {1}: one node evaluates at an instant of the store's clock", seed, step);
                if (evaluators is [var evaluator])
                {
                    lease.Should().NotBeNull("seed {0}, step {1}", seed, step);
                    lease!.Node.Should().Be(evaluator.Id, "seed {0}, step {1}: only the holder evaluates", seed, step);
                }

                foreach (var node in nodes)
                {
                    if (!lastHeld.TryGetValue(node.Id, out var token))
                    {
                        continue;
                    }

                    await RuleFirings.MissAsync(store, $"{node.Id}-{step}");
                    var written = await RuleFirings.EvaluateAsync(store, token, prepared!);
                    (written is not null).Should().Be(lease?.Token == token, "seed {0}, step {1}: a prepared write lands only under the lease held", seed, step);
                }

                if (lease is not null)
                {
                    lastHeld[lease.Node] = lease.Token;
                    prepared ??= await RuleFirings.StartAsync(store, lease.Token, "prepared", cap: 1000);
                }
            }
        }
        finally
        {
            foreach (var node in nodes)
            {
                node.Store.NotificationFailure = null;
                await node.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    public async Task ATakeWhoseAnswerIsLost_IsTheNodesAtItsNextCheck_AndIsReleasedWhenItStops()
    {
        var (store, _) = NewStore();
        var node = JobNode.Create(store, client: false, configure: b => Alerts(b), recordTimers: true);
        node.Store.LoseNotificationLeaseAnswers = true;
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => Checks(node, _interval) >= 1, "the node's first notification check was done");
        var taken = (await store.GetNotificationLeaseAsync(Ct))!;

        taken.Node.Should().Be(node.Id, "the store made the take whose answer was lost");
        node.Logged("NotificationCheckFailed").Should().ContainSingle();
        node.Logged("NotificationLeaseTaken").Should().BeEmpty("the node does not know yet");
        node.Logged("NotificationRulesEvaluated").Should().BeEmpty("a failed check evaluates nothing");

        node.Store.LoseNotificationLeaseAnswers = false;
        await RunChecksAsync(node, 1);
        (await store.GetNotificationLeaseAsync(Ct))!.Token.Should().Be(taken.Token, "the node got the lease it had taken");
        node.Logged("NotificationLeaseTaken").Should().ContainSingle();
        node.Logged("NotificationLeaseLost").Should().BeEmpty();
        node.Logged("NotificationRulesEvaluated").Should().ContainSingle();

        await node.DisposeAsync();
        (await store.GetNotificationLeaseAsync(Ct)).Should().BeNull("the stopping node released it");
    }

    [Fact]
    [Trait("Req", "INV-411")]
    public async Task APublicationThatFailsAfterTheTake_EvaluatesNothing_AndIsMadeAgainAtTheNextCheck_UnderTheSameLease()
    {
        var (store, _) = NewStore();
        var node = JobNode.Create(store, client: false, configure: b => Alerts(b), recordTimers: true);
        node.Store.PublishFailure = new TimeoutException("the publication timed out");
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => Checks(node, _interval) >= 1, "the node's first notification check was done");
            var taken = (await store.GetNotificationLeaseAsync(Ct))!;
            node.Logged("NotificationRulesEvaluated").Should().BeEmpty();
            (await store.GetNotificationRulesAsync(Ct)).Should().BeNull();

            node.Store.PublishFailure = null;
            await RunChecksAsync(node, 1);

            (await store.GetNotificationLeaseAsync(Ct))!.Token.Should().Be(taken.Token);
            (await store.GetNotificationRulesAsync(Ct))!.Rules.Should().ContainSingle();
            node.Logged("NotificationRulesEvaluated").Should().ContainSingle();
            node.Logged("NotificationLeaseTaken").Should().ContainSingle();
        }
    }

    [Fact]
    [Trait("Req", "INV-411")]
    public async Task APublicationTheStoreRefuses_EndsTheNodesHold_AndEvaluatesNothing()
    {
        var (store, _) = NewStore();
        var node = JobNode.Create(store, client: false, configure: b => Alerts(b), recordTimers: true);
        node.Store.RefuseNotificationPublications = true;
        await using (node)
        {
            await node.Host.StartAsync(Ct);
            await Eventually.Async(() => Checks(node, _interval) >= 1, "the node's first notification check was done");

            node.Logged("NotificationLeaseLost").Should().ContainSingle();
            node.Logged("NotificationRulesEvaluated").Should().BeEmpty();
        }
    }

    [Fact]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "REQ-40")]
    public async Task ARelease_ThatTheStoreHoldsPastItsLimit_IsLoggedAsFailed_AndTheWorkerStillDrainsAndStops()
    {
        var (store, _) = NewStore();
        var node = JobNode.Create(store, worker: true, claims: false, configure: b => Alerts(b));
        await node.Host.StartAsync(Ct);
        await Eventually.Async(() => store.GetNotificationLeaseAsync(Ct).Result is not null, "the node took the lease");
        node.Store.HoldNotificationReleases = new TaskCompletionSource().Task;

        var stopping = node.Host.StopAsync(Ct);
        await Eventually.Async(() => stopping.IsCompleted, "the node stopped", () => node.Clock.Advance(TimeSpan.FromSeconds(1)));

        await stopping;
        node.Logged("NotificationLeaseReleaseFailed").Should().ContainSingle();
        node.Host.WorkerIsRunning().Should().BeFalse("the worker stopped after the alerts' release gave up");
        node.Logged("WorkerStopped").Should().ContainSingle();
        node.Host.Node().State.Should().Be(NodeState.Stopped);
        node.Store.HoldNotificationReleases = null;
        await node.DisposeAsync();
    }

    public static TheoryData<int, int> Clusters()
    {
        var data = new TheoryData<int, int>();
        foreach (var count in new[] { 2, 3 })
        {
            for (var seed = 1; seed <= 5; seed++)
            {
                data.Add(count, seed);
            }
        }

        return data;
    }

    private static BellhopBuilder Alerts(BellhopBuilder bellhop) => bellhop.AddAlerts(a => a.AddRule(NotificationStoreChecks.Rule("dead-letters")));

    private static (InMemoryJobStore Store, ManualClock Clock) NewStore()
    {
        var clock = new ManualClock(JobNode.Start);
        return (new InMemoryJobStore(clock), clock);
    }

    /// <summary>Starts an alerts node with no client or worker, and waits until its first check is done.</summary>
    private static async Task<JobNode> StartAsync(
        IJobStore store, Action<BellhopBuilder> configure, TimeSpan? interval = null, IDictionary<string, string?>? configuration = null)
    {
        var node = JobNode.Create(store, client: false, configure: configure, configuration: configuration, recordTimers: true);
        await node.Host.StartAsync(Ct);
        if (node.Host.Node().State == NodeState.Running)
        {
            await Eventually.Async(() => Checks(node, interval ?? _interval) >= 1, "the node's first notification check was done");
        }

        return node;
    }

    private static Task<JobNode> StartAsync(IJobStore store, Func<BellhopBuilder, BellhopBuilder> configure, TimeSpan? interval = null) =>
        StartAsync(store, (Action<BellhopBuilder>)(b => configure(b)), interval);

    private static Task RunChecksAsync(JobNode node, int checks, TimeSpan? interval = null) => RunChecksAsync([node], checks, interval);

    /// <summary>Runs that many more checks on each node, one after another: each is done once the node waits for the next.</summary>
    private static async Task RunChecksAsync(IReadOnlyList<JobNode> nodes, int checks, TimeSpan? interval = null)
    {
        var every = interval ?? _interval;
        for (var i = 0; i < checks; i++)
        {
            foreach (var node in nodes)
            {
                var done = Checks(node, every);
                node.Clock.Advance(every);
                await Eventually.Async(() => Checks(node, every) > done, "the node's notification check was done");
            }
        }
    }

    // A check ends by starting the wait for the next one; an alerts-only node starts no other timer of that length.
    private static int Checks(JobNode node, TimeSpan interval) => node.Timers!.StartsOf(interval).Count;
}
