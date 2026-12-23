using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.RecurringConfiguration;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Recurring jobs defined in configuration section Bellhop:RecurringJobs on running worker nodes whose configuration
/// the test reloads, without a restart: the next scheduler pass applies a reload as a whole, as a start would, and
/// reconciles and orphans the jobs as it does those of code. The nodes share one in-memory store whose clock the test
/// sets apart from the nodes' own, so a next run shows which clock decided it.
/// </summary>
public sealed class ConfiguredRecurringJobTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "TECH-120")]
    public async Task ANodeStartedWithAnEntry_StoresItWithOriginConfiguration_AndPublishesItInItsHeartbeat()
    {
        var (clock, store) = Store();
        var settings = Plain("r1", "0 3 * * *", Payload(new PlainJob("ops", 1)));

        await using var node = await StartAsync(store, new ReloadableConfiguration(settings));

        var stored = (await store.RecurringAsync("r1"))!;
        var declared = Declared(settings, "r1");
        stored.Should().BeEquivalentTo(declared.Create(clock.Now), o => o.Excluding(j => j.Version));
        (stored.Origin, stored.State).Should().Be((RecurringJobOrigin.Configuration, RecurringJobState.Active));
        stored.DefinitionHash.Should().StartWith("configuration:");
        (await HeartbeatOfAsync(store, node)).Should().Contain("r1", declared.DefinitionHash);
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "TECH-120")]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "REQ-203")]
    public async Task AnEntryAddedWhileTheNodeRuns_IsStoredWithoutARestart_ActiveWithOriginConfiguration_NextDueFromNow()
    {
        var (clock, store) = Store();
        var r1 = Plain("r1", "0 3 * * *");
        var configuration = new ReloadableConfiguration(r1);
        await using var node = await StartAsync(store, configuration);
        var before = (await store.RecurringAsync("r1"))!;
        clock.Now = At(2026, 11, 10, 12, 45);

        var settings = Of(r1, Plain("r2", "*/20 * * * *"));
        configuration.Reload(settings);
        await node.RunHeartbeatsAsync();

        var r2 = (await store.RecurringAsync("r2"))!;
        r2.Should().BeEquivalentTo(Declared(settings, "r2").Create(clock.Now), o => o.Excluding(j => j.Version));
        (r2.Origin, r2.State, r2.NextRunAt).Should().Be((RecurringJobOrigin.Configuration, RecurringJobState.Active, (DateTimeOffset?)At(2026, 11, 10, 13)));
        (await store.RecurringAsync("r1")).Should().Be(before, "r1's entry did not change");
        var applied = node.Logged("RecurringConfigurationApplied").Should().ContainSingle().Subject;
        (applied.Level, applied.EventId.Id).Should().Be((LogLevel.Information, 2172));
        (applied.Value("Added"), applied.Value("Changed"), applied.Value("Removed")).Should().Be(("\"r2\"", "none", "none"));
        node.Host.Node().State.Should().Be(Bellhop.Hosting.NodeState.Running, "the node was never restarted");

        await node.RunHeartbeatsAsync();
        (await HeartbeatOfAsync(store, node)).Should().Contain("r2", Declared(settings, "r2").DefinitionHash, "the heartbeat publishes what the reload declared");
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-227")]
    [Trait("Req", "TECH-120")]
    public async Task AScheduleChangedInConfiguration_TakesTheNewDefinitionAndHash_KeepsActiveOrPaused_AndRunsFromNow_WithNoCatchUp()
    {
        var (clock, store) = Store();
        var configuration = new ReloadableConfiguration(Of(Plain("r1", "0 * * * *"), Plain("r1-paused", "0 * * * *")));
        await using var node = await StartAsync(store, configuration);
        (await Manager(node).PauseAsync("r1-paused", Ct)).Should().BeTrue("a configuration job can be paused");
        var pausedBefore = (await store.RecurringAsync("r1-paused"))!;
        pausedBefore.NextRunAt.Should().Be(At(2026, 11, 10, 13));
        clock.Now = At(2026, 11, 10, 12, 50);

        var settings = Of(Plain("r1", "0 3 * * *", Payload(new PlainJob("ops", 2))), Plain("r1-paused", "0 3 * * *"));
        configuration.Reload(settings);
        await node.RunHeartbeatsAsync();

        foreach (var (name, state) in new[] { ("r1", RecurringJobState.Active), ("r1-paused", RecurringJobState.Paused) })
        {
            var stored = (await store.RecurringAsync(name))!;
            stored.Should().BeEquivalentTo(
                Declared(settings, name).Definition with { State = state, NextRunAt = At(2026, 11, 11, 3) },
                o => o.Excluding(j => j.Version),
                "{0} takes the new definition and hash, keeps its state, and runs from now, not from 13:00", name);
        }

        clock.Now = At(2026, 11, 10, 13, 0, 5);
        await node.RunTriggersAsync();
        clock.Now = At(2026, 11, 10, 14, 0, 5);
        await node.RunTriggersAsync();
        (await store.AllOccurrencesAsync("r1", Ct)).Should().BeEmpty("no instant of the old schedule is caught up");
        (await store.GetRecurringMissesAsync(0, 100, Ct)).Should().NotContain(m => m.RecurringJobName == "r1");
        node.Logged("RecurringJobUpdated").Should().HaveCount(2).And.AllSatisfy(e => e.Value("ScheduleChanged").Should().Be(true));
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-204")]
    public async Task AChangeOtherThanTheSchedule_UpdatesTheStoredDefinition_AndLeavesTheNextRun()
    {
        var (clock, store) = Store();
        var configuration = new ReloadableConfiguration(Plain("r1", "0 * * * *", Payload(new PlainJob("ops", 1))));
        await using var node = await StartAsync(store, configuration);
        var before = (await store.RecurringAsync("r1"))!;
        clock.Now = At(2026, 11, 10, 12, 50);

        var settings = Plain("r1", "0 * * * *", Payload(new PlainJob("ops", 2)), ("MisfirePolicy", "Skip"));
        configuration.Reload(settings);
        await node.RunHeartbeatsAsync();

        var stored = (await store.RecurringAsync("r1"))!;
        stored.Should().BeEquivalentTo(Declared(settings, "r1").Definition with { NextRunAt = before.NextRunAt }, o => o.Excluding(j => j.Version));
        (stored.Payload, stored.MisfirePolicy, stored.NextRunAt).Should().Be((PayloadOf(new PlainJob("ops", 2)), MisfirePolicy.Skip, (DateTimeOffset?)At(2026, 11, 10, 13)));
        stored.DefinitionHash.Should().NotBe(before.DefinitionHash);
    }

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-204")]
    public async Task AWindowSetOrChangedInConfiguration_IsStored_AndTheNextRunIsTheFirstInstantInItFromNow()
    {
        var (_, store) = Store();
        var configuration = new ReloadableConfiguration(Plain("r1", "0 * * * *"));
        await using var node = await StartAsync(store, configuration);

        configuration.Reload(Plain("r1", "0 * * * *", ("ActiveFrom", "2026-11-10T17:00:00+01:00")));
        await node.RunHeartbeatsAsync();

        var later = (await store.RecurringAsync("r1"))!;
        (later.ActiveFrom, later.ActiveUntil, later.NextRunAt).Should().Be(((DateTimeOffset?)At(2026, 11, 10, 16), (DateTimeOffset?)null, (DateTimeOffset?)At(2026, 11, 10, 16)));

        configuration.Reload(Plain("r1", "0 * * * *", ("ActiveUntil", "2026-11-10T12:00:00Z")));
        await node.RunHeartbeatsAsync();

        var ended = (await store.RecurringAsync("r1"))!;
        (ended.ActiveFrom, ended.ActiveUntil, ended.State, ended.NextRunAt).Should().Be(
            ((DateTimeOffset?)null, (DateTimeOffset?)At(2026, 11, 10, 12), RecurringJobState.Active, (DateTimeOffset?)null), "the window ended before now");
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-211")]
    [Trait("Req", "INV-209")]
    public async Task AReloadThatLeavesAnEntryUnchanged_WritesNothingForIt_SoARuntimeEditUnderAllowRuntimeOverrideLasts_UntilTheEntryChanges()
    {
        var (clock, store) = Store();
        var r1 = Plain("r1", "0 * * * *", ("AllowRuntimeOverride", "true"));
        var configuration = new ReloadableConfiguration(r1);
        await using var node = await StartAsync(store, configuration);
        var declared = (await store.RecurringAsync("r1"))!;
        (await Manager(node).AddOrUpdateAsync<PlainJob>("r1", "30 4 * * *", ct: Ct)).Should().BeFalse("the stored job was updated");
        var edited = (await store.RecurringAsync("r1"))!;
        (edited.Schedule, edited.DefinitionHash).Should().Be(("30 4 * * *", declared.DefinitionHash), "the edit keeps the hash");
        var writes = node.Store.RecurringWrites.Count(w => w.Write.Read.Name == "r1");

        configuration.ReloadUnchanged();
        await node.RunHeartbeatsAsync();
        configuration.Reload(Of(r1, Plain("r2", "0 3 * * *")));
        await node.RunHeartbeatsAsync();
        await node.RunHeartbeatsAsync();

        (await store.RecurringAsync("r1")).Should().Be(edited, "nothing was written for r1, so the operator's edit is still stored");
        node.Store.RecurringWrites.Count(w => w.Write.Read.Name == "r1").Should().Be(writes);
        (await store.RecurringAsync("r2")).Should().NotBeNull("the reload was applied");

        var changed = Of(Plain("r1", "0 * * * *", ("AllowRuntimeOverride", "true"), ("MisfirePolicy", "Skip")), Plain("r2", "0 3 * * *"));
        configuration.Reload(changed);
        await node.RunHeartbeatsAsync();

        var replaced = (await store.RecurringAsync("r1"))!;
        (replaced.Schedule, replaced.DefinitionHash).Should().Be(("0 * * * *", Declared(changed, "r1").DefinitionHash), "a change of the entry replaces the edit");
        replaced.NextRunAt.Should().Be(At(2026, 11, 10, 13), "the schedule changed back, so the next run is the entry's from now");
    }

    [Theory]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-207")]
    [Trait("Req", "INV-209")]
    [InlineData(OrphanPolicy.Orphan, RecurringJobState.Active)]
    [InlineData(OrphanPolicy.Orphan, RecurringJobState.Paused)]
    [InlineData(OrphanPolicy.Delete, RecurringJobState.Active)]
    public async Task AnEntryRemovedFromTheOnlyLiveNode_IsOrphanedAndKept_OrRemovedUnderDelete(OrphanPolicy policy, RecurringJobState state)
    {
        var (_, store) = Store();
        var r2 = Plain("r2", "0 3 * * *");
        var configuration = new ReloadableConfiguration(Of(Plain("r1", "0 * * * *", ("OrphanPolicy", policy.ToString())), r2));
        await using var node = await StartAsync(store, configuration);
        if (state == RecurringJobState.Paused)
        {
            await Manager(node).PauseAsync("r1", Ct);
        }

        var before = (await store.RecurringAsync("r1"))!;

        configuration.Reload(r2);
        await node.RunHeartbeatsAsync();
        await node.RunHeartbeatsAsync();

        var after = await store.RecurringAsync("r1");
        if (policy == OrphanPolicy.Orphan)
        {
            after.Should().BeEquivalentTo(before with { State = RecurringJobState.Orphaned, StateBeforeOrphan = state }, o => o.Excluding(j => j.Version));
            node.Logged("RecurringJobOrphaned").Should().ContainSingle().Which.EventId.Id.Should().Be(2103);
        }
        else
        {
            after.Should().BeNull();
            node.Logged("RecurringJobRemoved").Should().ContainSingle().Which.EventId.Id.Should().Be(2104);
        }

        node.Logged("RecurringConfigurationApplied").Should().ContainSingle().Which.Value("Removed").Should().Be("\"r1\"");
        (await HeartbeatOfAsync(store, node)).Should().NotContainKey("r1");
    }

    [Theory]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-207")]
    [Trait("Req", "INV-209")]
    [InlineData(OrphanPolicy.Orphan)]
    [InlineData(OrphanPolicy.Delete)]
    public async Task AnEntryRemovedFromOneNode_StaysAsItIsWhileAnotherLiveNodeDeclaresIt_AndIsOrphanedOrRemovedOnceNoneDoes(OrphanPolicy policy)
    {
        var (clock, store) = Store();
        var r1 = Plain("r1", "0 * * * *", ("OrphanPolicy", policy.ToString()));
        var configuration = new ReloadableConfiguration(r1);
        await using var a = await StartAsync(store, configuration);
        var b = await StartAsync(store, new ReloadableConfiguration(r1));
        var before = (await store.RecurringAsync("r1"))!;

        configuration.Reload(new Dictionary<string, string?>());
        await PassAsync(clock, TimeSpan.FromMinutes(15), a, b);

        (await store.RecurringAsync("r1")).Should().Be(before, "node B still declares it");
        await b.DisposeAsync();
        await PassAsync(clock, NodeLost, a);

        var after = await store.RecurringAsync("r1");
        if (policy == OrphanPolicy.Orphan)
        {
            after!.State.Should().Be(RecurringJobState.Orphaned);
        }
        else
        {
            after.Should().BeNull();
        }
    }

    [Fact]
    [Trait("Req", "REQ-206")]
    [Trait("Req", "INV-209")]
    [Trait("Req", "REQ-232")]
    public async Task AnOrphanedConfigurationJob_IsRestored_WhenAReloadDeclaresItAgain()
    {
        var (_, store) = Store();
        var r1 = Plain("r1", "0 * * * *");
        var configuration = new ReloadableConfiguration(r1);
        await using var node = await StartAsync(store, configuration);
        configuration.Reload(new Dictionary<string, string?>());
        await node.RunHeartbeatsAsync();
        await node.RunHeartbeatsAsync();
        (await store.RecurringAsync("r1"))!.State.Should().Be(RecurringJobState.Orphaned);

        configuration.Reload(r1);
        await node.RunHeartbeatsAsync();
        await node.RunHeartbeatsAsync();

        (await store.RecurringAsync("r1"))!.State.Should().Be(RecurringJobState.Active);
        node.Logged("RecurringJobRestored").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-241")]
    [Trait("Req", "INV-209")]
    public async Task AStoredDefinitionThatNoRunningDeclaringNodeRuns_IsMovedToThisNodesEntry()
    {
        var (clock, store) = Store();
        var mine = Plain("r1", "0 * * * *", Payload(new PlainJob("ops", 1)));
        await using var a = await StartAsync(store, new ReloadableConfiguration(mine));
        var b = await StartAsync(store, new ReloadableConfiguration(Plain("r1", "0 * * * *", Payload(new PlainJob("ops", 2)))));
        (await store.RecurringAsync("r1"))!.Payload.Should().Be(PayloadOf(new PlainJob("ops", 2)), "B's start stored its own entry");

        await b.DisposeAsync();
        await PassAsync(clock, NodeLost, a);

        var stored = (await store.RecurringAsync("r1"))!;
        (stored.Payload, stored.DefinitionHash).Should().Be((PayloadOf(new PlainJob("ops", 1)), Declared(mine, "r1").DefinitionHash));
        a.Logged("RecurringJobReapplied").Should().ContainSingle();
    }

    public static TheoryData<string> RefusedReloads => ["an invalid entry", "the name of a runtime job", "a name declared in code"];

    [Theory]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-210")]
    [Trait("Req", "REQ-236")]
    [MemberData(nameof(RefusedReloads))]
    public async Task AReloadWithAProblem_ChangesNothing_KeepsThePreviousDeclarations_AndIsReportedOnceWhileItsProblemsStayTheSame(string problem)
    {
        var (_, store) = Store();
        var r1 = Plain("r1", "0 * * * *", Payload(new PlainJob("ops", 1)));
        var configuration = new ReloadableConfiguration(r1);
        await using var node = await StartAsync(store, configuration);
        await Manager(node).AddAsync<PlainJob>("ad-hoc", "0 5 * * *", ct: Ct);
        var storedBefore = await store.GetRecurringJobsAsync(Ct);
        var heartbeatBefore = await HeartbeatOfAsync(store, node);
        var (bad, says) = problem switch
        {
            "an invalid entry" => (Plain("r3", "0 3 * *"), "\"r3\" in configuration section Bellhop:RecurringJobs has an invalid schedule"),
            "the name of a runtime job" => (Plain("ad-hoc", "0 3 * * *"), "\"ad-hoc\" in configuration has the name of a recurring job already defined at runtime"),
            _ => (Plain("nightly", "0 3 * * *"), "\"nightly\" is declared both in code and in configuration"),
        };

        // The rest of the reload is valid: a payload change and a new job, neither of which is applied.
        configuration.Reload(Of(Plain("r1", "0 * * * *", Payload(new PlainJob("ops", 2))), Plain("r2", "0 4 * * *"), bad));
        await node.RunHeartbeatsAsync();
        await node.RunHeartbeatsAsync();
        await node.RunHeartbeatsAsync();

        (await store.GetRecurringJobsAsync(Ct)).Should().BeEquivalentTo(storedBefore, "a reload with a problem changes nothing");
        (await HeartbeatOfAsync(store, node)).Should().BeEquivalentTo(heartbeatBefore, "the node still declares what it declared before");
        var refused = node.Logged("RecurringConfigurationRefused").Should().ContainSingle("it is tried again at each pass, but reported again only when its problems change").Subject;
        (refused.Level, refused.EventId.Id).Should().Be((LogLevel.Warning, 2173));
        refused.Message.Should().Contain(says);
        node.Logged("RecurringConfigurationApplied").Should().BeEmpty();

        configuration.Reload(Of(Plain("r1", "0 * * * *", Payload(new PlainJob("ops", 2))), Plain("r2", "0 4 * * *")));
        await node.RunHeartbeatsAsync();

        (await store.RecurringAsync("r1"))!.Payload.Should().Be(PayloadOf(new PlainJob("ops", 2)), "the corrected configuration is applied");
        (await store.RecurringAsync("r2")).Should().NotBeNull();
        node.Logged("RecurringConfigurationRefused").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "INV-209")]
    [Trait("Req", "REQ-205")]
    public async Task AnEntryWithTheNameOfAStoredCodeJob_LeavesItAsItIs_WithAWarning_AndTheCodeJobIsOrphanedOnceNoNodeDeclaresItInCode()
    {
        var (clock, store) = Store();
        var codeJob = await store.AddDirectlyAsync(Declared("weekly-report", clock.Now));

        await using var node = await StartAsync(store, new ReloadableConfiguration(Plain("weekly-report", "0 3 * * *")));

        var warning = node.Logged("RecurringDeclarationNotApplied").Should().ContainSingle().Subject;
        (warning.Level, warning.EventId.Id).Should().Be((LogLevel.Warning, 2174));
        (warning.Value("Origin"), warning.Value("StoredOrigin")).Should().Be((RecurringJobOrigin.Configuration, RecurringJobOrigin.Code));

        await PassAsync(clock, NodeLost, node);

        var stored = (await store.RecurringAsync("weekly-report"))!;
        stored.Should().BeEquivalentTo(codeJob with { State = RecurringJobState.Orphaned, StateBeforeOrphan = RecurringJobState.Active }, o => o.Excluding(j => j.Version),
            "a declaration counts only for a stored job of its own origin");
    }

    [Fact]
    [Trait("Req", "TECH-120")]
    [Trait("Req", "REQ-232")]
    public void TheDeclarations_FollowTheOptionsMonitorsChangeNotification_KeepingAReloadPendingUntilItIsApplied_AndUnsubscribeWhenDisposed()
    {
        var monitor = new FakeOptionsMonitor<RecurringJobsConfiguration>(Read(Plain("r1", "0 * * * *")));
        var declared = new DeclaredRecurringJobs(Registry(), Payloads(), monitor);

        declared.Declared.Keys.Should().Equal("r1");
        monitor.Listeners.Should().Be(1, "the declarations listen for the monitor's change notification");
        declared.TakeConfigurationChange().Should().BeNull("nothing changed since the start");

        monitor.Set(Read(Of(Plain("r1", "0 * * * *"), Plain("r2", "0 3 * * *"))));
        var change = declared.TakeConfigurationChange()!;

        change.Previous.Keys.Should().Equal("r1");
        change.Configured!.Keys.Should().BeEquivalentTo(["r1", "r2"]);
        change.Problems.Should().BeEmpty();
        var again = declared.TakeConfigurationChange();
        again.Should().NotBeNull("a reload stays pending until it is applied, so one the store interrupted is taken again");
        again!.Configured!.Keys.Should().BeEquivalentTo(["r1", "r2"]);
        declared.Declared.Keys.Should().Equal(["r1"], "nothing changes until the change is applied");
        declared.Apply(change);
        declared.Declared.Keys.Should().BeEquivalentTo(["r1", "r2"]);
        declared.TakeConfigurationChange().Should().BeNull("applying the change settled the reload");

        declared.Dispose();
        monitor.Listeners.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "TECH-120")]
    [Trait("Req", "REQ-232")]
    public void AReloadThatLeavesEveryConfiguredJobAsItWas_SettlesItself_AndALaterChangeIsStillTaken()
    {
        var settings = Of(Plain("r1", "0 * * * *"), Plain("r2", "0 3 * * *"));
        var monitor = new FakeOptionsMonitor<RecurringJobsConfiguration>(Read(settings));
        var declared = new DeclaredRecurringJobs(Registry(), Payloads(), monitor);
        var before = declared.Declared;

        monitor.Set(Read(Of(settings, new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Debug" })));

        declared.TakeConfigurationChange().Should().BeNull("the reload changed no configured job");
        declared.TakeConfigurationChange().Should().BeNull("and it is settled");
        declared.Declared.Should().BeSameAs(before, "nothing was declared anew");

        monitor.Set(Read(Plain("r1", "0 * * * *")));

        declared.TakeConfigurationChange()!.Configured!.Keys.Should().Equal("r1");
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-210")]
    public void ARefusedReload_IsTakenAgainAtEachCall_UntilTheConfigurationIsCorrected()
    {
        var monitor = new FakeOptionsMonitor<RecurringJobsConfiguration>(Read(Plain("r1", "0 * * * *")));
        var declared = new DeclaredRecurringJobs(Registry(), Payloads(), monitor);
        _ = declared.Declared;

        monitor.Set(Read(Of(Plain("r1", "0 * * * *"), Plain("r3", "0 3 * *"))));

        foreach (var call in new[] { "first", "second", "third" })
        {
            var refused = declared.TakeConfigurationChange();
            refused.Should().NotBeNull($"the {call} call still finds the refused reload pending");
            refused!.Configured.Should().BeNull(call);
            refused.Problems.Should().ContainSingle(call).Which.Should().Contain("\"r3\"");
        }

        declared.Declared.Keys.Should().Equal(["r1"], "a refused reload declares nothing");

        monitor.Set(Read(Of(Plain("r1", "0 * * * *"), Plain("r3", "0 3 * * *"))));
        var corrected = declared.TakeConfigurationChange()!;

        corrected.Problems.Should().BeEmpty();
        declared.Apply(corrected);
        declared.TakeConfigurationChange().Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "TECH-120")]
    public async Task AReloadThatTheStoreFailsToRead_IsAppliedAtALaterPass()
    {
        var (clock, store) = Store();
        var configuration = new ReloadableConfiguration(Plain("r1", "0 * * * *", Payload(new PlainJob("ops", 1))));
        await using var node = await StartAsync(store, configuration);
        node.Store.FailNextRecurringReads(new TimeoutException("the store did not answer"));
        clock.Now = At(2026, 11, 10, 12, 45);

        var settings = Of(Plain("r1", "0 * * * *", Payload(new PlainJob("ops", 2))), Plain("r2", "*/20 * * * *"));
        configuration.Reload(settings);
        await node.RunHeartbeatsAsync();
        await node.RunHeartbeatsAsync();

        node.Store.FailingRecurringReads.Should().Be(0, "the read after the reload failed");
        node.Logged("RecurringReconciliationFailed").Should().NotBeEmpty();
        (await store.RecurringAsync("r1"))!.Payload.Should().Be(PayloadOf(new PlainJob("ops", 2)), "the reload was not lost with the failed read");
        (await store.RecurringAsync("r2")).Should().BeEquivalentTo(Declared(settings, "r2").Create(clock.Now), o => o.Excluding(j => j.Version));
        (await HeartbeatOfAsync(store, node)).Should().Contain("r2", Declared(settings, "r2").DefinitionHash);
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-241")]
    [Trait("Req", "INV-209")]
    public async Task AScheduleChangeAppliedByOneNode_IsNotMovedBackByANodeStillOnTheOldConfiguration_WhileTheFirstNodeRuns()
    {
        var (clock, store) = Store();
        var old = Plain("r1", "0 * * * *");
        var configuration = new ReloadableConfiguration(old);
        await using var a = await StartAsync(store, configuration);
        await using var b = await StartAsync(store, new ReloadableConfiguration(old));
        var changed = Plain("r1", "0 3 * * *");
        var hash = Declared(changed, "r1").DefinitionHash;

        // One iteration of A's heartbeat duty, and only one: its clock moves until its sweep, which follows its heartbeat.
        configuration.Reload(changed);
        var sweeps = a.Store.SweepCalls;
        await Eventually.Async(
            () => a.Store.SweepCalls > sweeps,
            "node A ran one heartbeat pass",
            () =>
            {
                if (a.Store.SweepCalls == sweeps)
                {
                    a.Clock.Advance(a.HeartbeatInterval);
                }
            });
        await Eventually.Async(() => store.Recurring("r1")?.DefinitionHash == hash, "node A applied the reload");

        // B passes now, with A idle, so A's record must already publish what A applied.
        await b.RunHeartbeatsAsync();

        var stored = (await store.RecurringAsync("r1"))!;
        (stored.Schedule, stored.DefinitionHash).Should().Be(("0 3 * * *", hash), "a node on the old configuration leaves a definition a live node declares");
        b.Logged("RecurringJobReapplied").Should().BeEmpty();

        await PassAsync(clock, TimeSpan.FromMinutes(15), a, b);

        (await store.RecurringAsync("r1"))!.DefinitionHash.Should().Be(hash, "it stays A's while A runs");
        (await HeartbeatOfAsync(store, a)).Should().Contain("r1", hash);
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-210")]
    public async Task ARefusedReload_ThatTheConfigurationUndoes_IsReportedAgain_WhenTheSameProblemComesBack()
    {
        var (_, store) = Store();
        var r1 = Plain("r1", "0 * * * *");
        var configuration = new ReloadableConfiguration(r1);
        await using var node = await StartAsync(store, configuration);
        var bad = Of(r1, Plain("r3", "0 3 * *"));

        configuration.Reload(bad);
        await node.RunHeartbeatsAsync();
        configuration.Reload(r1);
        await node.RunHeartbeatsAsync();
        node.Logged("RecurringConfigurationApplied").Should().BeEmpty("going back to what applies changes no configured job");
        configuration.Reload(bad);
        await node.RunHeartbeatsAsync();

        node.Logged("RecurringConfigurationRefused").Should().HaveCount(2, "the second reload with the problem is a new one");
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "TECH-120")]
    public async Task AReloadOfUnrelatedConfiguration_IsNotReported_AndWritesNothing()
    {
        var (_, store) = Store();
        var r1 = Plain("r1", "0 * * * *");
        var configuration = new ReloadableConfiguration(r1);
        await using var node = await StartAsync(store, configuration);
        var before = await store.GetRecurringJobsAsync(Ct);
        var writes = node.Store.RecurringWrites.Count;

        configuration.Reload(Of(r1, new Dictionary<string, string?> { ["Billing:Currency"] = "EUR" }));
        await node.RunHeartbeatsAsync();
        configuration.ReloadUnchanged();
        await node.RunHeartbeatsAsync();

        node.Logged("RecurringConfigurationApplied").Should().BeEmpty("no configured recurring job changed");
        node.Logged("RecurringConfigurationRefused").Should().BeEmpty();
        node.Store.RecurringWrites.Count.Should().Be(writes);
        (await store.GetRecurringJobsAsync(Ct)).Should().Equal(before);
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-236")]
    [Trait("Req", "REQ-213")]
    public async Task AReloadRefusedForTheNameOfARuntimeJob_IsAppliedOnceTheRuntimeJobIsRemoved_WithoutAnotherReload_AndReportedOnce()
    {
        var (_, store) = Store();
        var r1 = Plain("r1", "0 * * * *");
        var configuration = new ReloadableConfiguration(r1);
        await using var node = await StartAsync(store, configuration);
        await Manager(node).AddAsync<PlainJob>("ad-hoc", "0 5 * * *", ct: Ct);
        var settings = Of(r1, Plain("ad-hoc", "0 6 * * *"));

        configuration.Reload(settings);
        await node.RunHeartbeatsAsync();
        await node.RunHeartbeatsAsync();
        (await store.RecurringAsync("ad-hoc"))!.Origin.Should().Be(RecurringJobOrigin.Runtime, "the reload was refused");

        (await Manager(node).RemoveAsync("ad-hoc", Ct)).Should().BeTrue("a job defined at runtime can be removed");
        await node.RunHeartbeatsAsync();
        await node.RunHeartbeatsAsync();

        var configured = (await store.RecurringAsync("ad-hoc"))!;
        configured.Should().BeEquivalentTo(Declared(settings, "ad-hoc").Definition, o => o.Excluding(j => j.Version).Excluding(j => j.NextRunAt));
        configured.Origin.Should().Be(RecurringJobOrigin.Configuration);
        node.Logged("RecurringConfigurationRefused").Should().ContainSingle("the refusal stayed the same pass after pass");
        node.Logged("RecurringConfigurationApplied").Should().ContainSingle().Which.Value("Added").Should().Be("\"ad-hoc\"");
        (await HeartbeatOfAsync(store, node)).Should().Contain("ad-hoc", Declared(settings, "ad-hoc").DefinitionHash);
    }

    private static (ManualClock Clock, InMemoryJobStore Store) Store()
    {
        var clock = new ManualClock(_storeNow);
        return (clock, new InMemoryJobStore(clock));
    }

    private static IRecurringJobManager Manager(JobNode node) => node.Host.Services.GetRequiredService<IRecurringJobManager>();

    /// <summary>The recurring jobs the node published in its latest heartbeat.</summary>
    private static async Task<IReadOnlyDictionary<string, string>> HeartbeatOfAsync(IJobStore store, JobNode node) =>
        (await store.GetNodesAsync(Ct)).Single(n => n.Node == node.Id).RecurringJobs;
}
