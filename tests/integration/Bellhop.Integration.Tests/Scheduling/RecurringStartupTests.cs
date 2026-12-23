using Bellhop.Attributes;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

[Recurring("audit-trail", "0 4 * * *", MisfirePolicy = MisfirePolicy.Skip, OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 3)]
public sealed record AuditJob : IJob;

[Recurring("berlin-nightly", "0 3 * * *", TimeMode = TimeMode.Local, TimeZone = "Not/A_Zone")]
public sealed record BadZoneJob : IJob;

[Recurring("empty-queue", "0 3 * * *", OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 0)]
public sealed record EmptyQueueJob : IJob;

/// <summary>
/// A worker node creates the recurring jobs its code declares, or brings the stored ones up to date, before it is
/// marked running; a node whose declarations are invalid does not start. The store's clock is set apart from the
/// node's, so nextRunAt shows which clock decided it.
/// </summary>
public sealed class RecurringStartupTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static readonly Release _hourly = new(("weekly-report", Cron.Hourly(), new PlainJob("ops", 1), null));

    private static readonly Release _hourlyWithAnotherPayload = new(("weekly-report", Cron.Hourly(), new PlainJob("ops", 2), null));

    private static readonly Release _dailyAt8 = new(("weekly-report", Cron.Daily(8), new PlainJob("ops", 1), null));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "REQ-18")]
    public async Task WorkerNodeStart_OnAnEmptyStore_CreatesTheJobFromItsCode_WithNextRunAtByTheStoreClock()
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));
        var release = new Release(
            ("nightly-cleanup", Cron.Daily(3), new PlainJob("ops", 1), new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" }),
            ("weekly-report", Cron.Hourly(), null, null));

        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: release.Configure);

        var nightly = (await store.RecurringAsync("nightly-cleanup"))!;
        nightly.Should().BeEquivalentTo(new
        {
            Origin = RecurringJobOrigin.Code,
            State = RecurringJobState.Active,
            StateBeforeOrphan = (RecurringJobState?)null,
            JobName = release["nightly-cleanup"].Definition.JobName,
            Schedule = "0 3 * * *",
            TimeMode = TimeMode.Local,
            TimeZone = "Europe/Berlin",
            MisfirePolicy = MisfirePolicy.RunOnce,
            OverlapPolicy = OverlapPolicy.Skip,
            OrphanPolicy = OrphanPolicy.Orphan,
            DefinitionHash = release.HashOf("nightly-cleanup"),
            NextRunAt = (DateTimeOffset?)At(2026, 11, 11, 2),
        });
        nightly.Payload.Should().Contain("ops");
        var weekly = (await store.RecurringAsync("weekly-report"))!;
        weekly.NextRunAt.Should().Be(At(2026, 11, 10, 13), "the store's clock says 12:30; the node's own clock says 09:00");
        weekly.Payload.Should().BeNull();
        var created = node.Logged("RecurringJobCreated");
        created.Select(e => e.Message).Should().Contain(m => m.Contains("\"nightly-cleanup\"", StringComparison.Ordinal));
        created.Should().AllSatisfy(e => (e.Level, e.EventId.Id).Should().Be((LogLevel.Information, 2100)));
    }

    [Fact]
    [Trait("Req", "REQ-201")]
    [Trait("Req", "REQ-202")]
    public async Task JobsDeclaredWithTheAttributeOrAddRecurring_WithNoPolicies_AreStoredAsCodeWithRunOnceAndSkip()
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));

        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b.AddRecurring<PlainJob>("digest", Cron.Daily(6)));

        foreach (var name in new[] { "nightly", "digest" })
        {
            var job = (await store.RecurringAsync(name))!;
            (job.Origin, job.MisfirePolicy, job.OverlapPolicy, job.OrphanPolicy)
                .Should().Be((RecurringJobOrigin.Code, MisfirePolicy.RunOnce, OverlapPolicy.Skip, OrphanPolicy.Orphan), name);
        }
    }

    [Fact]
    [Trait("Req", "REQ-201")]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "REQ-233")]
    public async Task JobsDeclaredWithMisfireSkipAndOverlapQueue_InEitherForm_AreStoredWithThosePolicies()
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));

        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b
            .AddJob<AuditJob, NoopHandler<AuditJob>>()
            .AddRecurring<PlainJob>("digest", Cron.Daily(6), options: new RecurringJobOptions { MisfirePolicy = MisfirePolicy.Skip, OverlapPolicy = OverlapPolicy.Queue }));

        foreach (var (name, max) in new[] { ("audit-trail", 3), ("digest", 1) })
        {
            var job = (await store.RecurringAsync(name))!;
            (job.Origin, job.MisfirePolicy, job.OverlapPolicy, job.MaxQueuedOccurrences)
                .Should().Be((RecurringJobOrigin.Code, MisfirePolicy.Skip, OverlapPolicy.Queue, max), name);
        }
    }

    [Fact]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [Trait("Req", "REQ-203")]
    public async Task WorkerNodeStart_CreatesTheJobs_AfterTheSchemaIsAccepted_AndBeforeTheNodeIsRunning()
    {
        using var node = TestNode.Create(
            bellhop => bellhop.AddWorker().AddJob<PlainJob, PlainJobHandler>().AddRecurring<PlainJob>("digest", Cron.Daily(6)),
            storedVersion: 1,
            services: (services, events) => services.AddStepInEveryStage(events));

        await node.StartAsync();

        var order = node.Order;
        order.IndexOf("store WriteRecurringJobAsync").Should().BeGreaterThan(order.IndexOf("step ReadsStoredData"));
        order.IndexOf("store WriteRecurringJobAsync").Should().BeGreaterThan(order.LastIndexOf("store GetSchemaAsync"));
        order.IndexOf("log RecurringJobCreated").Should().BeLessThan(order.IndexOf("log WorkerStarted"));
        order.IndexOf("log RecurringJobCreated").Should().BeLessThan(order.IndexOf("log NodeRunning"));
        node.IsRunning.Should().BeTrue();
        await node.StopAsync();
    }

    [Fact]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-40")]
    public async Task NodeWithoutTheWorker_ThatDeclaresJobs_CreatesNothing_AtItsStartOrLater()
    {
        var storeClock = new ManualClock(_storeNow);
        var store = new InMemoryJobStore(storeClock);

        await using var web = await JobNode.StartAsync(store, configure: _hourly.Configure);
        for (var i = 0; i < 20; i++)
        {
            storeClock.Now += TimeSpan.FromMinutes(10);
            web.Clock.Advance(TimeSpan.FromMinutes(10));
            await Task.Delay(1, Ct);
        }

        (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Should().BeEmpty("a process without the worker neither declares nor reconciles");
        web.Store.RecurringReads.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-204")]
    public async Task WorkerNodeStart_WithChangedCodeButTheSameSchedule_UpdatesTheDefinition_KeepsActiveAndNextRunAt()
    {
        var storeClock = new ManualClock(_storeNow);
        var store = new InMemoryJobStore(storeClock);
        await (await StartWorkerAsync(store, _hourly)).DisposeAsync();
        var before = (await store.RecurringAsync("weekly-report"))!;
        storeClock.Now += TimeSpan.FromMinutes(10);

        await using var node = await StartWorkerAsync(store, _hourlyWithAnotherPayload);

        var after = (await store.RecurringAsync("weekly-report"))!;
        after.Should().BeEquivalentTo(_hourlyWithAnotherPayload["weekly-report"].Definition, o => o.Excluding(j => j.NextRunAt).Excluding(j => j.Version));
        after.State.Should().Be(RecurringJobState.Active);
        after.NextRunAt.Should().Be(before.NextRunAt, "the schedule did not change");
        var updated = node.Logged("RecurringJobUpdated").Should().ContainSingle().Subject;
        (updated.Level, updated.EventId.Id).Should().Be((LogLevel.Information, 2101));
        updated.Message.Should().Contain("\"weekly-report\"").And.NotContain("ops", "a log never prints the payload");
    }

    [Theory]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-227")]
    [Trait("Req", "SCN-203")]
    [InlineData(RecurringJobState.Active)]
    [InlineData(RecurringJobState.Paused)]
    public async Task WorkerNodeStart_WhoseCodeChangesHourlyToDailyAt8At0930_NextRunsTomorrowAt8_AndKeepsTheState(RecurringJobState state)
    {
        var storeClock = new ManualClock(At(2026, 11, 10, 9));
        var store = new InMemoryJobStore(storeClock);
        await (await StartWorkerAsync(store, _hourly)).DisposeAsync();
        await store.EditDirectlyAsync("weekly-report", j => j with { State = state });
        storeClock.Now = At(2026, 11, 10, 9, 30);

        await using var node = await StartWorkerAsync(store, _dailyAt8);

        var job = (await store.RecurringAsync("weekly-report"))!;
        (job.Schedule, job.State, job.NextRunAt).Should().Be(("0 8 * * *", state, (DateTimeOffset?)At(2026, 11, 11, 8)));
        job.DefinitionHash.Should().Be(_dailyAt8.HashOf("weekly-report"));
        store.FindDueRecurringJobs(At(2026, 11, 11, 8).AddTicks(-1)).Should().NotContain("weekly-report", "nothing is due for 10:00 or for 08:00 today");
    }

    [Fact]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-241")]
    public async Task WorkerNodeStart_WithCodeThatHashesToTheStoredHash_WritesNothing_AndARuntimeEditSurvives()
    {
        var release = new Release(("weekly-report", Cron.Hourly(), new PlainJob("ops", 1), new RecurringJobOptions { AllowRuntimeOverride = true }));
        var store = new InMemoryJobStore(new ManualClock(_storeNow));
        JobNode first = await StartWorkerAsync(store, release);
        var firstHashes = first.Host.Services.GetRequiredService<DeclaredRecurringJobs>().Hashes();
        await first.DisposeAsync();
        var edited = (await store.EditDirectlyAsync("weekly-report", j => j with { Schedule = "30 * * * *", NextRunAt = At(2026, 11, 10, 13, 30) }))!;

        await using var second = await StartWorkerAsync(store, release);

        (await store.RecurringAsync("weekly-report")).Should().Be(edited, "the code did not change, so the operator's edit stands");
        second.Logged("RecurringJobUpdated").Should().BeEmpty();
        second.Host.Services.GetRequiredService<DeclaredRecurringJobs>().Hashes()
            .Should().Equal(firstHashes, "two nodes with identical code compute the same hashes");
    }

    [Theory]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-202")]
    [InlineData(RecurringJobOrigin.Code, RecurringJobState.Orphaned)]
    [InlineData(RecurringJobOrigin.Runtime, RecurringJobState.Active)]
    [InlineData(RecurringJobOrigin.Runtime, RecurringJobState.Paused)]
    [InlineData(RecurringJobOrigin.Configuration, RecurringJobState.Active)]
    public async Task NodeStart_LeavesAStoredJobOfAnotherOriginOrOrphaned_AsItIs(RecurringJobOrigin origin, RecurringJobState state)
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));
        var stored = await store.AddDirectlyAsync(_hourly["weekly-report"].Create(_storeNow) with
        {
            Origin = origin,
            State = state,
            StateBeforeOrphan = state == RecurringJobState.Orphaned ? RecurringJobState.Active : null,
            DefinitionHash = origin == RecurringJobOrigin.Runtime ? null : "an-older-release",
        });

        await _dailyAt8.Reconciler().ReconcileAtStartAsync(store, Ct);

        (await store.RecurringAsync("weekly-report")).Should().Be(stored);
    }

    [Fact]
    [Trait("Req", "REQ-204")]
    public async Task NodesOnTwoReleases_StartingOneAfterTheOther_LeaveTheCodeOfTheLastToStart()
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));

        foreach (var release in new[] { _hourly, _hourlyWithAnotherPayload, _hourly, _dailyAt8 })
        {
            await (await StartWorkerAsync(store, release)).DisposeAsync();

            (await store.RecurringAsync("weekly-report"))!.DefinitionHash.Should().Be(release.HashOf("weekly-report"));
        }

        (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Count(j => j.Name == "weekly-report").Should().Be(1);
    }

    [Theory]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "INV-200")]
    [InlineData(RecurringJobOrigin.Code)]
    [InlineData(RecurringJobOrigin.Runtime)]
    public async Task NodeStart_WhoseCreateLosesToAnotherCreateOfTheName_StoresNothingTwice_AndCarriesOn(RecurringJobOrigin winner)
    {
        var memory = new InMemoryJobStore(new ManualClock(_storeNow));
        var store = new ObservedStore(memory);
        var other = _hourlyWithAnotherPayload["weekly-report"].Create(_storeNow) with
        {
            Origin = winner,
            DefinitionHash = winner == RecurringJobOrigin.Code ? _hourlyWithAnotherPayload.HashOf("weekly-report") : null,
        };
        store.BeforeRecurringWrite = async name =>
        {
            store.BeforeRecurringWrite = null;
            await memory.AddDirectlyAsync(other);
        };
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));

        await _hourly.Reconciler(factory).ReconcileAtStartAsync(store, Ct);

        var stored = (await ((IJobStore)memory).GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;
        if (winner == RecurringJobOrigin.Code)
        {
            stored.DefinitionHash.Should().Be(_hourly.HashOf("weekly-report"), "the node reads again and applies its own code to the job the other node created");
        }
        else
        {
            stored.Should().BeEquivalentTo(other, o => o.Excluding(j => j.Version), "a job of another origin is not this rule's to change");
        }

        var lost = logs.Entries.Should().ContainSingle(e => e.EventId.Name == "RecurringWriteLost").Subject;
        (lost.Level, lost.EventId.Id).Should().Be((LogLevel.Debug, 2106));
    }

    [Fact]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "INV-200")]
    public async Task NodeStart_WhoseUpdateLosesToAnotherWrite_ReadsAgain_AndAppliesItsCode()
    {
        var memory = new InMemoryJobStore(new ManualClock(_storeNow));
        var store = new ObservedStore(memory);
        await memory.AddDirectlyAsync(_hourly["weekly-report"].Create(_storeNow));
        store.BeforeRecurringWrite = async name =>
        {
            store.BeforeRecurringWrite = null;
            await memory.EditDirectlyAsync(name, j => j with { State = RecurringJobState.Paused });
        };

        await _dailyAt8.Reconciler().ReconcileAtStartAsync(store, Ct);

        var job = (await memory.RecurringAsync("weekly-report"))!;
        (job.DefinitionHash, job.State).Should().Be((_dailyAt8.HashOf("weekly-report"), RecurringJobState.Paused), "the update was decided anew on the job as it then was");
    }

    [Fact]
    [Trait("Req", "INV-200")]
    public async Task NodeStart_OnAStoreWhereEveryWriteLoses_FailsAfterTheAttemptLimit_NamingTheJobAndTheStore()
    {
        var memory = new InMemoryJobStore(new ManualClock(_storeNow));
        var store = new ObservedStore(memory);
        await memory.AddDirectlyAsync(_hourly["weekly-report"].Create(_storeNow));
        var writes = 0;
        store.BeforeRecurringWrite = async name =>
        {
            writes++;
            await memory.EditDirectlyAsync(name, j => j with { NextRunAt = j.NextRunAt!.Value.AddMinutes(1) });
        };

        var act = () => _dailyAt8.Reconciler().ReconcileAtStartAsync(store, Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("\"weekly-report\"").And.Contain(nameof(ObservedStore)).And.Contain($"{RecurringReconciler.MaxStartAttempts} writes");
        writes.Should().Be(RecurringReconciler.MaxStartAttempts);
    }

    [Fact]
    [Trait("Req", "REQ-203")]
    public async Task NodeStart_WithACancelledToken_WritesNothing()
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => _hourly.Reconciler().ReconcileAtStartAsync(store, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Should().BeEmpty();
    }

    public static TheoryData<string, string> RejectedAtRegistration() => new()
    {
        { "a cron expression of four fields", "4 fields" },
        { "Local with no zone", "zone" },
        { "Local with a zone that is not an IANA id", "Mars/Olympus_Mons" },
        { "a queue maximum below 1", "MaxQueuedOccurrences 0 is less than 1" },
        { "a queue maximum under Skip", "the OverlapPolicy is Skip" },
    };

    [Theory]
    [Trait("Req", "REQ-210")]
    [MemberData(nameof(RejectedAtRegistration))]
    public void Declaration_WithAnInvalidScheduleOrZone_FailsTheHostNamingTheJobAndTheProblem(string declaration, string problem)
    {
        Action<BellhopBuilder> declare = declaration switch
        {
            "a cron expression of four fields" => b => b.AddRecurring<PlainJob>("nightly-cleanup", "0 3 * *"),
            "Local with no zone" => b => b.AddRecurring<PlainJob>("nightly-cleanup", "0 3 * * *", options: new RecurringJobOptions { TimeMode = TimeMode.Local }),
            "a queue maximum below 1" => b => b.AddRecurring<PlainJob>(
                "nightly-cleanup", "0 3 * * *", options: new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 0 }),
            "a queue maximum under Skip" => b => b.AddRecurring<PlainJob>("nightly-cleanup", "0 3 * * *", options: new RecurringJobOptions { MaxQueuedOccurrences = 2 }),
            _ => b => b.AddRecurring<PlainJob>("nightly-cleanup", "0 3 * * *", options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Mars/Olympus_Mons" }),
        };

        var act = () => TestNode.Create(b => declare(b.AddWorker().AddJob<PlainJob, PlainJobHandler>()), storedVersion: 1);

        act.Should().Throw<ArgumentException>().Which.Message.Should().Contain("\"nightly-cleanup\"").And.Contain(problem);
    }

    [Fact]
    [Trait("Req", "REQ-210")]
    public void AttributeDeclaration_WithAZoneThatIsNotAnIanaId_FailsTheHostNamingTheJobAndTheZone()
    {
        var act = () => TestNode.Create(b => b.AddWorker().AddJob<BadZoneJob, NoopHandler<BadZoneJob>>(), storedVersion: 1);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("\"berlin-nightly\"").And.Contain("Not/A_Zone");
    }

    [Fact]
    [Trait("Req", "REQ-210")]
    [Trait("Req", "REQ-233")]
    public void AttributeDeclaration_WithAQueueMaximumBelowOne_FailsTheHostNamingTheJob()
    {
        var act = () => TestNode.Create(b => b.AddWorker().AddJob<EmptyQueueJob, NoopHandler<EmptyQueueJob>>(), storedVersion: 1);

        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("\"empty-queue\"").And.Contain("MaxQueuedOccurrences 0 is less than 1");
    }

    public static TheoryData<string, bool> CaughtAtStart()
    {
        var data = new TheoryData<string, bool>();
        foreach (var declaration in new[] { "a name too long for the store", "a schedule with no text", "a payload that cannot be stored" })
        {
            data.Add(declaration, true);
            data.Add(declaration, false);
        }

        return data;
    }

    [Theory]
    [Trait("Req", "REQ-210")]
    [Trait("Req", "REQ-12")]
    [Trait("Req", "REQ-18")]
    [MemberData(nameof(CaughtAtStart))]
    public async Task Declaration_ThatCannotBeStored_FailsTheStartBeforeTheStoreIsTouched(string declaration, bool worker)
    {
        var longName = new string('n', NewJob.MaxNameLength + 1);
        var (name, declare) = declaration switch
        {
            "a name too long for the store" => (longName, (Action<BellhopBuilder>)(b => b.AddRecurring<PlainJob>(longName, Cron.Daily(3)))),
            "a schedule with no text" => ("nightly-cleanup", b => b.AddRecurring<PlainJob>("nightly-cleanup", new TextlessSchedule())),
            _ => ("nightly-cleanup", b => b.AddJob<PaymentJob, NoopHandler<PaymentJob>>().AddRecurring<PaymentJob>("nightly-cleanup", Cron.Daily(3), new CashPayment(5))),
        };
        using var node = TestNode.Create(
            b =>
            {
                _ = worker ? b.AddWorker() : b.AddClient();
                declare(b.AddJob<PlainJob, PlainJobHandler>());
            },
            storedVersion: 1,
            services: (services, events) => services.AddStepInEveryStage(events));

        var failure = await node.StartFailsAsync();

        failure.Should().BeOfType<InvalidOperationException>();
        failure.Message.Should().StartWith("Bellhop's recurring jobs are not declared correctly: ").And.Contain($"\"{name}\"");
        node.Store.Should().BeNull("the check needs no store, so the node never connects");
        node.Order.Should().NotContain(e => e.StartsWith("store ", StringComparison.Ordinal) || e == "step ReadsStoredData" || e == "step Reconcile");
        node.Node.State.Should().Be(NodeState.StartupFailed);
        node.WorkerIsRunning.Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-210")]
    [Trait("Req", "REQ-12")]
    public async Task Declaration_ThatCannotBeStored_FailsTheStartFirst_EvenWhenTheStoreIsUnreachable()
    {
        using var node = TestNode.Create(
            b => b.AddWorker().AddJob<PlainJob, PlainJobHandler>().AddRecurring<PlainJob>("nightly-cleanup", new TextlessSchedule()),
            store: events => new RecordingJobStore(events) { Unreachable = new TimeoutException("The store did not answer.") });

        var failure = await node.StartFailsAsync();

        failure.Message.Should().Contain("\"nightly-cleanup\"").And.Contain("schedule");
        node.Store.Should().BeNull();
    }

    [Theory]
    [Trait("Req", "REQ-210")]
    [InlineData(TimeMode.Utc, null)]
    [InlineData(TimeMode.Local, "Europe/Berlin")]
    public async Task ValidDeclarations_PassTheCheck_AndTheNodeRuns(TimeMode mode, string? zone)
    {
        var store = new InMemoryJobStore(new ManualClock(_storeNow));

        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: b =>
            b.AddRecurring<PlainJob>("nightly-cleanup", "0 3 * * *", options: new RecurringJobOptions { TimeMode = mode, TimeZone = zone }));

        node.Host.Node().State.Should().Be(NodeState.Running);
        (await store.RecurringAsync("nightly-cleanup"))!.TimeZone.Should().Be(zone);
    }

    private static Task<JobNode> StartWorkerAsync(IJobStore store, Release release) =>
        JobNode.StartAsync(store, worker: true, claims: false, configure: release.Configure);

    private sealed class TextlessSchedule : ISchedule
    {
        public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone) => after.AddHours(1);

        public override string ToString() => " ";
    }
}
