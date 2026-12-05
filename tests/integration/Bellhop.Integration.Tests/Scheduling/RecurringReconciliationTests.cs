using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// The scheduler keeps the stored code-defined recurring jobs in line with what running worker nodes declare. Worker
/// and non-worker nodes on different code share one in-memory store, whose clock the test sets; a node stops counting
/// once NodeLostAfter has passed since its last heartbeat.
/// </summary>
public sealed class RecurringReconciliationTests
{
    private static readonly Release _withWeekly = new(("weekly-report", Cron.Hourly(), new PlainJob("ops", 1), null));

    private static readonly Release _withWeeklyChanged = new(("weekly-report", Cron.Hourly(), new PlainJob("ops", 2), null));

    private static readonly Release _withoutWeekly = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "SCN-204")]
    [Trait("Req", "REQ-202")]
    [InlineData(RecurringJobState.Active, false)]
    [InlineData(RecurringJobState.Paused, false)]
    [InlineData(RecurringJobState.Active, true)]
    [InlineData(RecurringJobState.Paused, true)]
    public async Task JobThatNoRunningWorkerNodeDeclaresAnyMore_IsOrphaned_KeptAndPaused_WithItsEarlierStateRecorded(RecurringJobState state, bool orphanPolicySet)
    {
        var release = orphanPolicySet
            ? new Release(("weekly-report", Cron.Hourly(), null, new RecurringJobOptions { OrphanPolicy = OrphanPolicy.Orphan }))
            : _withWeekly;
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var old = await StartWorkerAsync(store, release);
        await store.EditDirectlyAsync("weekly-report", j => j with { State = state });
        await using var next = await StartWorkerAsync(store, _withoutWeekly);
        await old.DisposeAsync();
        var before = (await store.RecurringAsync("weekly-report"))!;

        await PassAsync(storeClock, NodeLost, next);

        var job = (await store.RecurringAsync("weekly-report"))!;
        job.Should().BeEquivalentTo(
            before with { State = RecurringJobState.Orphaned, StateBeforeOrphan = state },
            o => o.Excluding(j => j.Version),
            "the job is kept, with its definition, origin and next run, only orphaned");
        store.FindDueRecurringJobs(storeClock.Now.AddYears(1)).Should().NotContain("weekly-report", "an orphaned job creates no occurrence");
        var orphaned = next.Logged("RecurringJobOrphaned").Should().ContainSingle().Subject;
        (orphaned.Level, orphaned.EventId.Id).Should().Be((LogLevel.Warning, 2103));
        orphaned.Message.Should().Contain("\"weekly-report\"").And.Contain(state.ToString());
    }

    [Theory]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-207")]
    [Trait("Req", "SCN-208")]
    [InlineData(OrphanPolicy.Orphan)]
    [InlineData(OrphanPolicy.Delete)]
    public async Task JobThatAnOldWorkerNodeStillDeclares_IsNeverOrphanedOrRemoved_DuringARollingDeploy(OrphanPolicy policy)
    {
        var oldRelease = new Release(("weekly-report", Cron.Hourly(), null, new RecurringJobOptions { OrphanPolicy = policy }));
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var b = await StartWorkerAsync(store, oldRelease);
        await using var a = await StartWorkerAsync(store, _withoutWeekly);
        var before = (await store.RecurringAsync("weekly-report"))!;

        await PassAsync(storeClock, TimeSpan.FromMinutes(15), a, b);

        (await store.RecurringAsync("weekly-report")).Should().Be(before, "node B, on the old release, still declares it");
        a.Logged("RecurringJobOrphaned").Concat(a.Logged("RecurringJobRemoved")).Should().BeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-207")]
    [Trait("Req", "REQ-203")]
    [InlineData(OrphanPolicy.Orphan)]
    [InlineData(OrphanPolicy.Delete)]
    public async Task JobThatOnlyANodeWithoutTheWorkerDeclares_CountsAsNotDeclared(OrphanPolicy policy)
    {
        var release = new Release(("weekly-report", Cron.Hourly(), null, new RecurringJobOptions { OrphanPolicy = policy }));
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await (await StartWorkerAsync(store, release)).DisposeAsync();
        await using var web = await JobNode.StartAsync(store, configure: release.Configure);
        await using var worker = await StartWorkerAsync(store, _withoutWeekly);

        await PassAsync(storeClock, NodeLost, worker);

        var job = await store.RecurringAsync("weekly-report");
        if (policy == OrphanPolicy.Orphan)
        {
            job!.State.Should().Be(RecurringJobState.Orphaned);
        }
        else
        {
            job.Should().BeNull();
        }
    }

    [Theory]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-207")]
    [Trait("Req", "REQ-241")]
    [Trait("Req", "REQ-202")]
    [InlineData(OrphanPolicy.Orphan)]
    [InlineData(OrphanPolicy.Delete)]
    public async Task RuntimeDefinedJob_IsNeverOrphanedRemovedOrUpdatedByReconciliation(OrphanPolicy policy)
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var undeclared = await store.AddDirectlyAsync(_withWeekly["weekly-report"].Create(storeClock.Now) with
        {
            Name = "ad-hoc-export",
            Origin = RecurringJobOrigin.Runtime,
            OrphanPolicy = policy,
            DefinitionHash = null,
        });
        await using var worker = await StartWorkerAsync(store, _withWeekly);

        // A start fails on a runtime job with a declared name, but a client can add one once the node has started.
        var declared = await store.EditDirectlyAsync("weekly-report", _ => _withWeeklyChanged["weekly-report"].Create(storeClock.Now) with
        {
            Origin = RecurringJobOrigin.Runtime,
            OrphanPolicy = policy,
            DefinitionHash = null,
        });

        await PassAsync(storeClock, NodeLost, worker);

        (await store.RecurringAsync("ad-hoc-export")).Should().Be(undeclared, "no node declares it, but it was not defined in code");
        (await store.RecurringAsync("weekly-report")).Should().Be(declared, "a job defined at runtime is not reconciled with code that declares its name");
    }

    [Fact]
    [Trait("Req", "REQ-40")]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-206")]
    [Trait("Req", "REQ-241")]
    public async Task WithNoWorkerNodeRunning_NothingIsCreatedOrphanedRestoredOrUpdated_HoweverLongItWaits()
    {
        var release = new Release(
            ("monthly-report", Cron.Daily(1), null, null),
            ("daily-report", Cron.Daily(2), null, null),
            ("fresh-report", Cron.Daily(3), null, null));
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var now = storeClock.Now;
        var stored = new[]
        {
            await store.AddDirectlyAsync(_withWeekly["weekly-report"].Create(now)),
            await store.AddDirectlyAsync(release["monthly-report"].Create(now) with { State = RecurringJobState.Orphaned, StateBeforeOrphan = RecurringJobState.Active }),
            await store.AddDirectlyAsync(release["daily-report"].Create(now) with { DefinitionHash = "an-older-release" }),
        };
        await using var web = await JobNode.StartAsync(store, configure: release.Configure);
        await using var dashboard = await JobNode.StartAsync(store, configure: release.Configure);

        for (var i = 0; i < 50; i++)
        {
            storeClock.Now += TimeSpan.FromHours(1);
            web.Clock.Advance(TimeSpan.FromHours(1));
            dashboard.Clock.Advance(TimeSpan.FromHours(1));
            await Task.Delay(1, Ct);
        }

        (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Should().BeEquivalentTo(stored, "the scheduler runs only on worker nodes");
        (web.Store.RecurringReads + dashboard.Store.RecurringReads).Should().Be(0);
    }

    [Theory]
    [Trait("Req", "REQ-207")]
    [InlineData(RecurringJobState.Active)]
    [InlineData(RecurringJobState.Paused)]
    public async Task JobWithOrphanPolicyDelete_ThatNoRunningWorkerNodeDeclares_IsRemoved(RecurringJobState state)
    {
        var release = new Release(("weekly-report", Cron.Hourly(), null, new RecurringJobOptions { OrphanPolicy = OrphanPolicy.Delete }));
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var old = await StartWorkerAsync(store, release);
        await store.EditDirectlyAsync("weekly-report", j => j with { State = state });
        await using var next = await StartWorkerAsync(store, _withoutWeekly);
        await old.DisposeAsync();

        await PassAsync(storeClock, NodeLost, next);

        (await store.RecurringAsync("weekly-report")).Should().BeNull();
        var removed = next.Logged("RecurringJobRemoved").Should().ContainSingle().Subject;
        (removed.Level, removed.EventId.Id).Should().Be((LogLevel.Warning, 2104));
        removed.Message.Should().Contain("\"weekly-report\"");
    }

    [Fact]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-207")]
    public async Task DeclaredJobThatIsNotStored_IsCreatedAgainAtTheNextPass_ActiveWithNextRunAtFromNow_AndNoPauseRestored()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var node = await StartWorkerAsync(store, _withWeekly);
        var before = await store.EditDirectlyAsync("weekly-report", j => j with { State = RecurringJobState.Paused });

        // The removal lands late, or an operator removes it, after this node, which declares it, has started.
        await store.EditDirectlyAsync("weekly-report", _ => null);
        storeClock.Now = At(2026, 11, 10, 14, 20);
        await node.RunHeartbeatsAsync();

        var job = (await store.RecurringAsync("weekly-report"))!;
        job.Should().BeEquivalentTo(_withWeekly["weekly-report"].Definition, o => o.Excluding(j => j.NextRunAt).Excluding(j => j.Version));
        (job.State, job.NextRunAt).Should().Be((RecurringJobState.Active, (DateTimeOffset?)At(2026, 11, 10, 15)), "it is created anew from now, not caught up");
        job.Version.Should().BeGreaterThan(before!.Version);
        node.Logged("RecurringJobCreated").Should().Contain(e => e.Message.Contains("\"weekly-report\"", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "REQ-203")]
    public async Task DeclaredJobThatIsNotStored_WithTwoRunningNodesOnDifferentCode_IsCreatedFromTheCodeOfOneOfThem()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var a = await StartWorkerAsync(store, _withWeekly);
        await using var b = await StartWorkerAsync(store, _withWeeklyChanged);
        await store.EditDirectlyAsync("weekly-report", _ => null);

        await PassAsync(storeClock, TimeSpan.FromMinutes(2), a, b);

        var job = (await store.RecurringAsync("weekly-report"))!;
        var creator = new[] { _withWeekly, _withWeeklyChanged }.Should().ContainSingle(r => r.HashOf("weekly-report") == job.DefinitionHash).Subject;
        job.Should().BeEquivalentTo(creator["weekly-report"].Definition, o => o.Excluding(j => j.NextRunAt).Excluding(j => j.Version));
    }

    [Fact]
    [Trait("Req", "REQ-203")]
    public async Task JobThatOnlyANodeWithoutTheWorkerDeclares_IsNeverCreatedByTheScheduler()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var web = await JobNode.StartAsync(store, configure: _withWeekly.Configure);
        await using var worker = await StartWorkerAsync(store, _withoutWeekly);

        await PassAsync(storeClock, NodeLost, worker);

        (await store.RecurringAsync("weekly-report")).Should().BeNull();
    }

    [Theory]
    [Trait("Req", "REQ-206")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "SCN-209")]
    [InlineData(RecurringJobState.Paused)]
    [InlineData(RecurringJobState.Active)]
    public async Task RolledBackRemoval_ReturnsTheJobToItsEarlierState_WithNextRunAtFromNow_AndNoCatchUp(RecurringJobState state)
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var old = await StartWorkerAsync(store, _withWeekly);
        await store.EditDirectlyAsync("weekly-report", j => j with { State = state });
        await using var dropping = await StartWorkerAsync(store, _withoutWeekly);
        await old.DisposeAsync();
        await PassAsync(storeClock, NodeLost, dropping);
        var orphaned = (await store.RecurringAsync("weekly-report"))!;
        orphaned.State.Should().Be(RecurringJobState.Orphaned);

        // Hourly instants fall due while it is orphaned; then the release that declares it is rolled back.
        storeClock.Now = At(2026, 11, 10, 14, 20);
        await dropping.RunHeartbeatsAsync();
        await using var rolledBack = await StartWorkerAsync(store, _withWeekly);
        await JobNode.RunHeartbeatsAsync([dropping, rolledBack]);

        var job = (await store.RecurringAsync("weekly-report"))!;
        job.Should().BeEquivalentTo(
            orphaned with { State = state, StateBeforeOrphan = null, NextRunAt = At(2026, 11, 10, 15) },
            o => o.Excluding(j => j.Version),
            "it is as it was before it was orphaned, next due from now: 10:00 to 14:00 are not caught up");
        var restored = rolledBack.Logged("RecurringJobRestored").Should().ContainSingle().Subject;
        (restored.Level, restored.EventId.Id).Should().Be((LogLevel.Information, 2105));
        restored.Message.Should().Contain("\"weekly-report\"").And.Contain(state.ToString());
    }

    [Fact]
    [Trait("Req", "REQ-206")]
    [Trait("Req", "REQ-204")]
    public async Task OrphanRestoredByCodeWithTheStoredHash_KeepsTheStoredDefinition_IncludingARuntimeEdit()
    {
        var release = new Release(("weekly-report", Cron.Hourly(), null, new RecurringJobOptions { AllowRuntimeOverride = true }));
        var storeClock = new ManualClock(At(2026, 11, 10, 14, 20));
        var store = new InMemoryJobStore(storeClock);
        var edited = await store.AddDirectlyAsync(release["weekly-report"].Create(JobNode.Start) with
        {
            Schedule = "45 * * * *",
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Active,
        });

        await using var node = await StartWorkerAsync(store, release);
        await node.RunHeartbeatsAsync();

        var job = (await store.RecurringAsync("weekly-report"))!;
        job.Should().BeEquivalentTo(
            edited with { State = RecurringJobState.Active, StateBeforeOrphan = null, NextRunAt = At(2026, 11, 10, 14, 45) },
            o => o.Excluding(j => j.Version),
            "the code did not change, so the operator's edit survives, and nextRunAt comes from the edited schedule");
    }

    [Theory]
    [Trait("Req", "REQ-206")]
    [InlineData(RecurringJobState.Active)]
    [InlineData(RecurringJobState.Paused)]
    public async Task OrphanRestoredByChangedCode_TakesThatCode(RecurringJobState earlier)
    {
        var storeClock = new ManualClock(At(2026, 11, 10, 14, 20));
        var store = new InMemoryJobStore(storeClock);
        await store.AddDirectlyAsync(_withWeekly["weekly-report"].Create(JobNode.Start) with
        {
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = earlier,
        });
        var changed = new Release(("weekly-report", Cron.Daily(8), new PlainJob("ops", 3), null));

        await using var node = await StartWorkerAsync(store, changed);
        await node.RunHeartbeatsAsync();

        var job = (await store.RecurringAsync("weekly-report"))!;
        job.Should().BeEquivalentTo(
            changed["weekly-report"].Definition with { State = earlier, NextRunAt = At(2026, 11, 11, 8) },
            o => o.Excluding(j => j.Version));
        node.Logged("RecurringJobRestored").Should().ContainSingle().Which.Message.Should().Contain("True");
    }

    [Fact]
    [Trait("Req", "REQ-206")]
    public async Task OrphanThatNoRunningWorkerNodeDeclares_StaysOrphaned()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var orphaned = await store.AddDirectlyAsync(_withWeekly["weekly-report"].Create(JobNode.Start) with
        {
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Paused,
        });
        await using var web = await JobNode.StartAsync(store, configure: _withWeekly.Configure);
        await using var worker = await StartWorkerAsync(store, _withoutWeekly);

        await PassAsync(storeClock, TimeSpan.FromMinutes(10), worker);

        (await store.RecurringAsync("weekly-report")).Should().Be(orphaned);
    }

    [Theory]
    [Trait("Req", "REQ-241")]
    [Trait("Req", "REQ-204")]
    [InlineData(RecurringJobState.Active, false)]
    [InlineData(RecurringJobState.Paused, false)]
    [InlineData(RecurringJobState.Active, true)]
    [InlineData(RecurringJobState.Paused, true)]
    public async Task DefinitionOfAReleaseNoRunningNodeRuns_IsMovedToARunningRelease_OnceTheOldNodeIsGone(RecurringJobState state, bool scheduleChanged)
    {
        var newRelease = scheduleChanged ? new Release(("weekly-report", Cron.Daily(8), new PlainJob("ops", 1), null)) : _withWeeklyChanged;
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var current = await StartWorkerAsync(store, newRelease);

        // An old node restarts late in the deploy, and its start writes its own code back.
        var late = await StartWorkerAsync(store, _withWeekly);
        var written = (await store.EditDirectlyAsync("weekly-report", j => j with { State = state }))!;
        written.DefinitionHash.Should().Be(_withWeekly.HashOf("weekly-report"), "the last node to start wrote its code");
        await PassAsync(storeClock, TimeSpan.FromMinutes(3), current, late);
        (await store.RecurringAsync("weekly-report")).Should().Be(written, "while the old node runs, its code is a running release's");

        await late.DisposeAsync();
        storeClock.Now = At(2026, 11, 10, 9, 30);
        await PassAsync(storeClock, NodeLost, current);

        var job = (await store.RecurringAsync("weekly-report"))!;
        job.Should().BeEquivalentTo(newRelease["weekly-report"].Definition, o => o.Excluding(j => j.State).Excluding(j => j.NextRunAt).Excluding(j => j.Version));
        job.State.Should().Be(state);
        job.NextRunAt.Should().Be(scheduleChanged ? At(2026, 11, 11, 8) : written.NextRunAt, "nextRunAt is computed from now only when the schedule changed");
        var reapplied = current.Logged("RecurringJobReapplied").Should().ContainSingle().Subject;
        (reapplied.Level, reapplied.EventId.Id).Should().Be((LogLevel.Information, 2102));
        late.Logged("RecurringJobReapplied").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-241")]
    public async Task DefinitionThatNoRunningReleaseHas_WithNodesOnSeveralReleases_BecomesTheCodeOfOneOfThem_AndSettles()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var a = await StartWorkerAsync(store, _withWeekly);
        await using var b = await StartWorkerAsync(store, _withWeeklyChanged);
        await store.EditDirectlyAsync("weekly-report", j => j with { DefinitionHash = "a-release-no-node-runs", Payload = "{}" });

        await PassAsync(storeClock, TimeSpan.FromMinutes(2), a, b);
        var settled = (await store.RecurringAsync("weekly-report"))!;
        await PassAsync(storeClock, TimeSpan.FromMinutes(5), a, b);

        var release = new[] { _withWeekly, _withWeeklyChanged }.Should().ContainSingle(r => r.HashOf("weekly-report") == settled.DefinitionHash).Subject;
        settled.Payload.Should().Be(release["weekly-report"].Definition.Payload);
        (await store.RecurringAsync("weekly-report")).Should().Be(settled, "it no longer goes back and forth once a running release's code is stored");
    }

    [Fact]
    [Trait("Req", "REQ-241")]
    public async Task DefinitionThatARunningDeclaringNodeHashesTo_IsLeftAlone_IncludingARuntimeEdit()
    {
        var release = new Release(("weekly-report", Cron.Hourly(), null, new RecurringJobOptions { AllowRuntimeOverride = true }));
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var b = await StartWorkerAsync(store, _withWeeklyChanged);
        await using var a = await StartWorkerAsync(store, release);
        var stored = await store.EditDirectlyAsync("weekly-report", j => j with { Schedule = "45 * * * *", NextRunAt = At(2026, 11, 10, 9, 45) });

        await PassAsync(storeClock, TimeSpan.FromMinutes(10), a, b);

        (await store.RecurringAsync("weekly-report")).Should().Be(stored, "node A's code hashes to the stored hash, so the edit stays");
    }

    [Theory]
    [Trait("Req", "REQ-206")]
    [Trait("Req", "REQ-241")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnderTheMaintenancePause_RestoreAndReapplyStillHappen(bool orphaned)
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var node = await StartWorkerAsync(store, _withWeeklyChanged);
        await ((IJobStore)store).SetMaintenanceAsync(true, Ct);
        await store.EditDirectlyAsync("weekly-report", j => orphaned
            ? _withWeekly["weekly-report"].Create(JobNode.Start) with { State = RecurringJobState.Orphaned, StateBeforeOrphan = RecurringJobState.Active }
            : _withWeekly["weekly-report"].Create(JobNode.Start));

        await node.RunHeartbeatsAsync();

        var job = (await store.RecurringAsync("weekly-report"))!;
        (job.State, job.DefinitionHash).Should().Be((RecurringJobState.Active, _withWeeklyChanged.HashOf("weekly-report")));
    }

    [Fact]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-241")]
    public async Task NodesOnOtherReleases_AreKnownByTheHashesTheyPublish()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var node = await StartWorkerAsync(store, _withWeekly);
        await store.EditDirectlyAsync("weekly-report", j => j with { DefinitionHash = _withWeeklyChanged.HashOf("weekly-report") });
        var stored = await store.RecurringAsync("weekly-report");

        await ((IJobStore)store).RecordHeartbeatAsync(_withWeeklyChanged.Heartbeat("node-elsewhere"), Ct);
        await node.RunHeartbeatsAsync();
        (await store.RecurringAsync("weekly-report")).Should().Be(stored, "a live node elsewhere runs the stored release");

        storeClock.Now += NodeLost;
        await node.RunHeartbeatsAsync();
        (await store.RecurringAsync("weekly-report"))!.DefinitionHash.Should().Be(_withWeekly.HashOf("weekly-report"), "once that node is lost, no running node runs it");

        var published = (await ((IJobStore)store).GetNodesAsync(Ct)).Single(n => n.Node == node.Id).RecurringJobs;
        published.Should().ContainKey("weekly-report").WhoseValue.Should().Be(_withWeekly.HashOf("weekly-report"));
        published.Keys.Should().BeEquivalentTo("weekly-report", "nightly", "hourly");
    }

    [Fact]
    [Trait("Req", "REQ-205")]
    public async Task ReconciliationThatFails_IsLoggedWithTheFailure_AndItsRecoveryToo_WhileHeartbeatsGoOn()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        await using var node = await StartWorkerAsync(store, _withWeekly);
        var heartbeats = node.Store.HeartbeatCalls;

        node.Store.RecurringReadFailure = new IOException("connection reset");
        await node.RunHeartbeatsAsync();

        node.Logged("RecurringReconciliationFailed").Should().NotBeEmpty().And.AllSatisfy(failed =>
        {
            (failed.Level, failed.EventId.Id).Should().Be((LogLevel.Warning, 2107));
            failed.Exception.Should().BeOfType<IOException>();
        });
        node.Store.HeartbeatCalls.Should().BeGreaterThan(heartbeats);

        node.Store.RecurringReadFailure = null;
        await node.RunHeartbeatsAsync();

        var recovered = node.Logged("RecurringReconciliationRecovered").Should().ContainSingle().Subject;
        (recovered.Level, recovered.EventId.Id).Should().Be((LogLevel.Information, 2109));
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-205")]
    public async Task PassWhoseOrphaningLosesToAnotherWrite_ChangesNothing_AndTheNextPassDecidesOnTheJobAsItThenIs()
    {
        var storeClock = new ManualClock(JobNode.Start);
        var memory = new InMemoryJobStore(storeClock);
        var store = new ObservedStore(memory);
        await memory.AddDirectlyAsync(_withWeekly["weekly-report"].Create(JobNode.Start));
        store.BeforeRecurringWrite = async name =>
        {
            store.BeforeRecurringWrite = null;
            await memory.EditDirectlyAsync(name, j => j with { State = RecurringJobState.Paused });
        };
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var reconciler = _withoutWeekly.Reconciler(factory);

        await reconciler.ReconcilePassAsync(store, Ct);

        (await memory.RecurringAsync("weekly-report"))!.State.Should().Be(RecurringJobState.Paused, "the orphaning read an Active job, which the other write paused first");
        logs.Entries.Should().ContainSingle(e => e.EventId.Name == "RecurringWriteLost").Which.Level.Should().Be(LogLevel.Debug);

        await reconciler.ReconcilePassAsync(store, Ct);

        var job = (await memory.RecurringAsync("weekly-report"))!;
        (job.State, job.StateBeforeOrphan).Should().Be((RecurringJobState.Orphaned, RecurringJobState.Paused), "the orphaning records the state it read");
    }

    [Fact]
    [Trait("Req", "REQ-205")]
    public async Task Pass_WithACancelledToken_ThrowsAndWritesNothing()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var stored = await store.AddDirectlyAsync(_withWeekly["weekly-report"].Create(JobNode.Start));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => _withoutWeekly.Reconciler().ReconcilePassAsync(store, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await store.RecurringAsync("weekly-report")).Should().Be(stored);
    }

    [Fact]
    [Trait("Req", "REQ-241")]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-205")]
    public async Task PassWithSchedulesThatThrow_LeavesThoseJobs_ReconcilesEveryOtherJob_AndThenFailsNamingThem()
    {
        var release = new Release(
            ("a-report", new Throwing(), null, null),
            ("m-report", new Throwing(), null, null),
            ("z-report", Cron.Hourly(), null, null));
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var stale = await store.AddDirectlyAsync(_withWeekly["weekly-report"].Create(JobNode.Start) with { Name = "a-report" });
        await store.AddDirectlyAsync(_withWeekly["weekly-report"].Create(JobNode.Start));

        var failure = await FluentActions.Awaiting(() => release.Reconciler().ReconcilePassAsync(store, Ct)).Should().ThrowAsync<AggregateException>();

        failure.Which.InnerExceptions.Should().SatisfyRespectively(
            first => first.Message.Should().Contain("\"a-report\""),
            second => second.Message.Should().Contain("\"m-report\""));
        failure.Which.InnerExceptions.Should().AllSatisfy(e => e.InnerException.Should().BeOfType<TimeoutException>());
        (await store.RecurringAsync("a-report")).Should().Be(stale, "the update to this node's code needs its schedule");
        (await store.RecurringAsync("m-report")).Should().BeNull("the creation needs its schedule");
        (await store.RecurringAsync("weekly-report"))!.State.Should().Be(RecurringJobState.Orphaned, "a job sorted after a failing one is still reconciled");
        (await store.RecurringAsync("z-report")).Should().NotBeNull("a job created after a failing one is still created");
    }

    [Fact]
    [Trait("Req", "REQ-206")]
    public async Task OrphanWhoseEditedScheduleCannotBeRead_StaysOrphaned_AndFailsEachPass_WithNoWarningOfItsOwn()
    {
        var release = new Release(("weekly-report", Cron.Hourly(), null, new RecurringJobOptions { AllowRuntimeOverride = true }));
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        var orphaned = await store.AddDirectlyAsync(release["weekly-report"].Create(JobNode.Start) with
        {
            Schedule = "not a schedule",
            State = RecurringJobState.Orphaned,
            StateBeforeOrphan = RecurringJobState.Active,
        });
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var reconciler = release.Reconciler(factory);

        for (var pass = 0; pass < 3; pass++)
        {
            // The heartbeat duty logs a failing pass, warning once and then at Debug while the failures last.
            var failure = await FluentActions.Awaiting(() => reconciler.ReconcilePassAsync(store, Ct)).Should().ThrowAsync<AggregateException>();
            var unreadable = failure.Which.InnerExceptions.Should().ContainSingle().Subject;
            unreadable.Message.Should().Contain("\"weekly-report\"");
            unreadable.InnerException.Should().BeOfType<FormatException>();
        }

        (await store.RecurringAsync("weekly-report")).Should().Be(orphaned);
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning, "a warning on every pass would flood the log");
    }

    [Theory]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-241")]
    [InlineData(" padded", "hash")]
    [InlineData("weekly-report", null)]
    [InlineData("weekly-report", "")]
    public void Heartbeat_WithARecurringJobThatCannotBePublished_IsRefused(string name, string? hash)
    {
        var act = () => new NodeHeartbeat("node-a", [], new Dictionary<string, string> { [name] = hash! });

        act.Should().Throw<ArgumentException>().WithParameterName("recurringJobs");
    }

    /// <summary>
    /// Starts a worker node on the release and waits until its heartbeat is published and the passes its start began
    /// are over, so it is idle until the test moves its clock.
    /// </summary>
    private static async Task<JobNode> StartWorkerAsync(IJobStore store, Release release)
    {
        var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: release.Configure);
        await node.RunHeartbeatsAsync();
        return node;
    }

    /// <summary>An application's schedule whose calendar service is down.</summary>
    private sealed class Throwing : ISchedule
    {
        public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone) =>
            throw new TimeoutException("calendar service did not answer");

        public override string ToString() => "calendar";
    }
}
