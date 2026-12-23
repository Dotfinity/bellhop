using Bellhop.Jobs;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// An operator triggers a recurring job now through <see cref="IRecurringJobManager"/>: the occurrence is created at once
/// and decided by the job's overlap policy, its job carries the stored or the overridden payload, and the definition,
/// its state and nextRunAt are left as they were.
/// </summary>
public sealed class RecurringTriggerTests
{
    private const string _name = "tenant-7-export";

    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RecurringJobOptions Policy(OverlapPolicy policy, int max = 1) => new() { OverlapPolicy = policy, MaxQueuedOccurrences = max };

    [Fact]
    [Trait("Req", "REQ-226")]
    [Trait("Req", "REQ-221")]
    public async Task TriggeringAnActiveJobNow_StartsAnOccurrenceWithTheStoredPayload_AndLeavesTheDefinitionAsItWas()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync(_name, "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        var before = (await op.Memory.RecurringAsync(_name))!;
        op.StoreClock.Now = At(2026, 11, 10, 12, 45);

        var occurrence = await op.Manager.TriggerAsync(_name, ct: Ct);

        (occurrence.RecurringJobName, occurrence.State, occurrence.ScheduledFor, occurrence.SkipReason).Should().Be(
            (_name, RecurringOccurrenceState.Started, op.StoreClock.Now, (RecurringOccurrenceSkipReason?)null), "the occurrence is for now, by the store's clock");
        var job = op.Memory.Job(occurrence.JobId!);
        (job.Name, job.Payload, job.Queue, job.State).Should().Be((PlainJobName, PayloadOf(new PlainJob("tenant-7", 7))!, "default", JobState.Enqueued));
        op.Memory.History(job.Id).Should().ContainSingle().Which.Node.Should().Be(op.Node.Id);
        (await op.Memory.RecurringAsync(_name)).Should().Be(before, "a trigger now writes neither the state nor nextRunAt");
        (await op.Store.AllOccurrencesAsync(_name, Ct)).Should().Equal(occurrence);
        var started = op.Node.Logged("RecurringOccurrenceStarted").Should().ContainSingle().Subject;
        (started.Level, started.EventId.Id, started.Value("RecurringJobName"), started.Value("JobId"), started.Value("OccurrenceId"))
            .Should().Be((LogLevel.Information, 2117, (object?)_name, (object?)job.Id, (object?)occurrence.Id));
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    public async Task TriggeringWithAnOverriddenPayload_GivesTheJobThatPayload_AndKeepsTheStoredOne()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync(_name, "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        var before = (await op.Memory.RecurringAsync(_name))!;

        var occurrence = await op.Manager.TriggerAsync(_name, new PlainJob("backfill", 30), Ct);

        op.Memory.Job(occurrence.JobId!).Payload.Should().Be(PayloadOf(new PlainJob("backfill", 30)));
        (await op.Memory.RecurringAsync(_name)).Should().Be(before);
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    public async Task TriggeringAJobWithNoPayload_GivesItsJobAnEmptyObject()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>(_name, "0 * * * *", ct: Ct);

        var occurrence = await op.Manager.TriggerAsync(_name, ct: Ct);

        op.Memory.Job(occurrence.JobId!).Payload.Should().Be("{}");
    }

    [Theory]
    [Trait("Req", "REQ-226")]
    [InlineData(RecurringJobState.Paused)]
    [InlineData(RecurringJobState.Orphaned)]
    public async Task TriggeringAPausedOrOrphanedJob_StillCreatesTheOccurrence_AndTheJobStaysAsItWas(RecurringJobState state)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var stored = await op.Memory.AddDirectlyAsync(Declared(_name, _storeNow) with
        {
            State = state,
            StateBeforeOrphan = state == RecurringJobState.Orphaned ? RecurringJobState.Active : null,
        });

        var occurrence = await op.Manager.TriggerAsync(_name, ct: Ct);

        occurrence.State.Should().Be(RecurringOccurrenceState.Started, "a trigger now is an explicit operator action");
        (await op.Memory.RecurringAsync(_name)).Should().Be(stored);
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    [Trait("Req", "REQ-211")]
    public async Task TriggeringACodeDefinedJobWithoutAllowRuntimeOverride_IsAllowed()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var stored = await op.Memory.AddDirectlyAsync(Declared(_name, _storeNow, job: new PlainJob("code", 1)));
        (stored.Origin, stored.AllowRuntimeOverride).Should().Be((RecurringJobOrigin.Code, false));

        var occurrence = await op.Manager.TriggerAsync(_name, new PlainJob("now", 2), Ct);

        op.Memory.Job(occurrence.JobId!).Payload.Should().Be(PayloadOf(new PlainJob("now", 2)));
        (await op.Memory.RecurringAsync(_name)).Should().Be(stored);
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    [Trait("Req", "INV-114")]
    public async Task TriggeringUnderTheMaintenancePause_CreatesTheOccurrence_WhoseJobIsClaimedOnlyOnceMaintenanceEnds()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>(_name, "0 * * * *", ct: Ct);
        var queues = op.Node.Host.Services.GetRequiredService<IQueueManager>();
        await queues.StartMaintenanceAsync(Ct);
        var claim = new JobClaim("node-a", ["default"], [PlainJobName], TimeSpan.FromMinutes(1));

        var occurrence = await op.Manager.TriggerAsync(_name, ct: Ct);

        occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        (await op.Store.ClaimJobAsync(claim, Ct)).Should().BeNull("no job is claimed while maintenance is on");
        await queues.EndMaintenanceAsync(Ct);
        (await op.Store.ClaimJobAsync(claim, Ct))!.Job.Id.Should().Be(occurrence.JobId!);
    }

    [Theory]
    [Trait("Req", "REQ-226")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-235")]
    [Trait("Req", "INV-205")]
    [InlineData(OverlapPolicy.Skip, RecurringOccurrenceState.Skipped, "RecurringOccurrenceSkipped", 2119)]
    [InlineData(OverlapPolicy.Queue, RecurringOccurrenceState.Waiting, "RecurringOccurrenceWaiting", 2118)]
    public async Task ATriggerWhileTheEarlierJobIsUnfinished_ReturnsTheDecision_RatherThanThrowing_AndLogsIt(
        OverlapPolicy policy, RecurringOccurrenceState expected, string eventName, int eventId)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>(_name, "0 * * * *", options: Policy(policy), ct: Ct);
        var first = await op.Manager.TriggerAsync(_name, ct: Ct);

        var second = await op.Manager.TriggerAsync(_name, ct: Ct);
        var third = await op.Manager.TriggerAsync(_name, ct: Ct);

        (second.State, second.JobId).Should().Be((expected, (JobId?)null));
        (third.State, third.SkipReason).Should().Be(
            (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)(policy == OverlapPolicy.Queue ? RecurringOccurrenceSkipReason.QueueFull : RecurringOccurrenceSkipReason.Overlap)));
        op.Memory.Job(first.JobId!).State.Should().Be(JobState.Enqueued, "no decision fails or changes the earlier job");
        (await KeyHolders.AllJobsAsync(op.Memory)).Should().ContainSingle();
        var logged = op.Node.Logged(eventName).Should().ContainSingle(e => (long)e.Value("OccurrenceId")! == second.Id).Subject;
        (logged.Level, logged.EventId.Id, logged.Value("RecurringJobName")).Should().Be((LogLevel.Information, eventId, (object?)_name));
        op.Node.Logged("RecurringManagementFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    public async Task TriggeringANameNotStored_IsRejectedAsNotFound_AndCreatesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        var rejection = (await FluentActions.Awaiting(() => op.Manager.TriggerAsync("never-stored", ct: Ct))
            .Should().ThrowAsync<RecurringJobRejectedException>()).Which;

        (rejection.Reason, rejection.RecurringJobName).Should().Be((RecurringJobRejection.NotFound, "never-stored"));
        (await op.Store.AllOccurrencesAsync("never-stored", Ct)).Should().BeEmpty();
        (await KeyHolders.AllJobsAsync(op.Memory)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    public async Task TriggeringWithAPayloadOfAnotherType_IsRejected_AndCreatesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>(_name, "0 * * * *", ct: Ct);

        var rejection = (await FluentActions.Awaiting(() => op.Manager.TriggerAsync(_name, new BareJob(), Ct))
            .Should().ThrowAsync<ArgumentException>()).Which;

        rejection.ParamName.Should().Be("job");
        rejection.Message.Should().Contain($"\"{_name}\"").And.Contain(nameof(BareJob));
        (await op.Store.AllOccurrencesAsync(_name, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    public async Task TriggeringWithAnOverriddenPayloadLargerThanTheHardLimit_IsRejected_AndCreatesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync(_name, "0 * * * *", new BlobJob("small"), ct: Ct);
        var tooLarge = new BlobJob(new string('x', (int)new BellhopOptions().PayloadHardLimit));

        await FluentActions.Awaiting(() => op.Manager.TriggerAsync(_name, tooLarge, Ct)).Should().ThrowAsync<JobPayloadTooLargeException>();

        (await op.Store.AllOccurrencesAsync(_name, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    public async Task TriggeringAJobWhoseTypeThisNodeDoesNotRegister_FailsNamingIt_AndCreatesNothing()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Memory.AddDirectlyAsync(Declared(_name, _storeNow) with { JobName = "registered-elsewhere" });

        (await FluentActions.Awaiting(() => op.Manager.TriggerAsync(_name, ct: Ct)).Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain($"\"{_name}\"").And.Contain("\"registered-elsewhere\"");

        (await op.Store.AllOccurrencesAsync(_name, Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    public async Task AStoreThatCannotKeepOccurrences_RefusesTheTrigger_WithoutLoggingAFailure_AndAStoreFailureIsLogged()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>(_name, "0 * * * *", ct: Ct);
        op.Store.OccurrenceFailure = new NotSupportedException("This store keeps no occurrences.");

        await FluentActions.Awaiting(() => op.Manager.TriggerAsync(_name, ct: Ct)).Should().ThrowAsync<NotSupportedException>();
        op.Node.Logged("RecurringManagementFailed").Should().BeEmpty("the store refused before it changed anything");

        var failure = new TimeoutException("The store did not answer.");
        op.Store.OccurrenceFailure = failure;
        (await FluentActions.Awaiting(() => op.Manager.TriggerAsync(_name, ct: Ct)).Should().ThrowAsync<TimeoutException>()).Which.Should().BeSameAs(failure);

        var logged = op.Node.Logged("RecurringManagementFailed").Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Id, logged.Exception).Should().Be((LogLevel.Error, 2116, (Exception?)failure));
        logged.Message.Should().StartWith($"Bellhop could not trigger the recurring job \"{_name}\".");
    }

    [Fact]
    [Trait("Req", "REQ-221")]
    public async Task TwoRecurringJobsOfOneJobType_WithTheirOwnPayloads_AreDecidedApart()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync("tenant-1-export", "0 * * * *", new PlainJob("tenant-1", 1), ct: Ct);
        await op.Manager.AddAsync("tenant-2-export", "0 * * * *", new PlainJob("tenant-2", 2), ct: Ct);

        var one = await op.Manager.TriggerAsync("tenant-1-export", ct: Ct);
        var two = await op.Manager.TriggerAsync("tenant-2-export", ct: Ct);
        var oneAgain = await op.Manager.TriggerAsync("tenant-1-export", ct: Ct);

        (one.State, two.State, oneAgain.State).Should().Be(
            (RecurringOccurrenceState.Started, RecurringOccurrenceState.Started, RecurringOccurrenceState.Skipped));
        (op.Memory.Job(one.JobId!).Payload, op.Memory.Job(two.JobId!).Payload)
            .Should().Be((PayloadOf(new PlainJob("tenant-1", 1))!, PayloadOf(new PlainJob("tenant-2", 2))!));
    }

    [Fact]
    [Trait("Req", "REQ-221")]
    public async Task AJobRemovedAndAddedAgainUnderItsName_IsDecidedAgainstTheOldJobsOccurrences()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Manager.AddAsync<PlainJob>(_name, "0 * * * *", ct: Ct);
        var old = await op.Manager.TriggerAsync(_name, ct: Ct);
        (await op.Manager.RemoveAsync(_name, Ct)).Should().BeTrue();
        await op.Manager.AddAsync<PlainJob>(_name, "30 * * * *", ct: Ct);

        var blocked = await op.Manager.TriggerAsync(_name, ct: Ct);
        await op.Store.CancelJobAsync(old.JobId!, "operator", Ct);
        var free = await op.Manager.TriggerAsync(_name, ct: Ct);

        blocked.State.Should().Be(RecurringOccurrenceState.Skipped, "the old job's occurrence is still unfinished");
        free.State.Should().Be(RecurringOccurrenceState.Started);
    }

    [Fact]
    [Trait("Req", "REQ-225")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-169")]
    public async Task UnderCancelPrevious_ATriggerCancelsTheEnqueuedEarlierJob_RaisingOnCancelledOnceAfterTheWrite()
    {
        var events = new EventLog();
        await using var op = await RecurringOperator.StartAsync(_storeNow, b => b.AddObserver<RecordingObserver>(events));
        await op.Manager.AddAsync<PlainJob>(_name, "0 * * * *", options: Policy(OverlapPolicy.CancelPrevious), ct: Ct);
        var first = await op.Manager.TriggerAsync(_name, ct: Ct);

        var second = await op.Manager.TriggerAsync(_name, ct: Ct);

        second.State.Should().Be(RecurringOccurrenceState.Started);
        var cancelled = op.Memory.History(first.JobId!)[^1];
        (cancelled.To, cancelled.Reason, cancelled.Node).Should().Be((JobState.Cancelled, JobTransitionReason.Cancelled, op.Node.Id));
        events.Of(first.JobId!).Select(e => e.Event).Should().Equal("OnEnqueued", "OnCancelled");
        events.Of(second.JobId!).Select(e => e.Event).Should().Equal("OnEnqueued");
        var logged = op.Node.Logged("RecurringPreviousCancelled").Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Id, logged.Value("JobId"), logged.Value("FromState"), logged.Value("OccurrenceId"))
            .Should().Be((LogLevel.Information, 2121, (object?)first.JobId, (object?)JobState.Enqueued, (object?)second.Id));
    }

    [Fact]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-169")]
    public async Task AnEarlierTriggerNowsUnroutableJob_WithAnOverriddenPayload_IsSupersededByTheNextStart_LoggedAsAWarning()
    {
        var events = new EventLog();
        await using var op = await RecurringOperator.StartAsync(_storeNow, b => b.AddObserver<RecordingObserver>(events));
        await op.Manager.AddAsync<PlainJob>(_name, "0 * * * *", ct: Ct);
        var first = await op.Manager.TriggerAsync(_name, new PlainJob("override", 1), Ct);
        op.StoreClock.Now += TimeSpan.FromMinutes(6);
        (await op.Store.MarkUnroutableJobsAsync(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), 10, "sweeper", Ct)).Should().ContainSingle();

        var second = await op.Manager.TriggerAsync(_name, ct: Ct);

        second.State.Should().Be(RecurringOccurrenceState.Started);
        var superseded = op.Memory.History(first.JobId!)[^1];
        (superseded.From, superseded.To, superseded.Reason, superseded.Node)
            .Should().Be((JobState.Unroutable, JobState.Cancelled, JobTransitionReason.Superseded, op.Node.Id));
        events.Of(first.JobId!).Select(e => e.Event).Should().Equal("OnEnqueued", "OnCancelled");
        var logged = op.Node.Logged("RecurringJobSuperseded").Should().ContainSingle().Subject;
        (logged.Level, logged.EventId.Id, logged.Value("JobId"), logged.Value("RecurringJobName"), logged.Value("OccurrenceId"))
            .Should().Be((LogLevel.Warning, 2120, (object?)first.JobId, (object?)_name, (object?)second.Id));
        op.Node.Logged("RecurringPreviousCancelled").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    public async Task ATriggerAndAPauseOfTheSameJobAtOnce_BothLand_InEitherOrder()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        for (var round = 0; round < 40; round++)
        {
            var name = $"race-{round}";
            await op.Manager.AddAsync<PlainJob>(name, "0 * * * *", ct: Ct);
            var before = (await op.Memory.RecurringAsync(name))!;
            using var barrier = new Barrier(2);
            var jitter = new Random(round).Next(2000);

            var trigger = Task.Run(() => { barrier.SignalAndWait(Ct); Thread.SpinWait(jitter); return op.Manager.TriggerAsync(name, ct: Ct); }, Ct);
            var pause = Task.Run(() => { barrier.SignalAndWait(Ct); return op.Manager.PauseAsync(name, Ct); }, Ct);
            var (occurrence, paused) = (await trigger, await pause);

            (occurrence.State, paused).Should().Be((RecurringOccurrenceState.Started, true), $"round {round}");
            (await op.Memory.RecurringAsync(name)).Should().BeEquivalentTo(
                before with { State = RecurringJobState.Paused }, o => o.Excluding(j => j.Version), $"round {round}: only the pause wrote the definition");
        }
    }

    public static TheoryData<OverlapPolicy, int> ConcurrentPolicies => new()
    {
        { OverlapPolicy.Skip, 1 },
        { OverlapPolicy.Queue, 1 },
        { OverlapPolicy.Queue, 3 },
        { OverlapPolicy.Allow, 1 },
        { OverlapPolicy.CancelPrevious, 1 },
    };

    [Theory]
    [Trait("Req", "INV-205")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-235")]
    [Trait("Req", "REQ-225")]
    [MemberData(nameof(ConcurrentPolicies))]
    public async Task ManyTriggersOfOneJobAtOnce_FromSeveralNodes_EachComplete_AndAreDecidedOneAfterAnother(OverlapPolicy policy, int max)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await using var second = await JobNode.StartAsync(op.Memory);
        await using var third = await JobNode.StartAsync(op.Memory);
        await op.Manager.AddAsync<PlainJob>(_name, "0 * * * *", options: Policy(policy, max), ct: Ct);
        var managers = new[] { op.Node, second, third }.Select(n => n.Host.Services.GetRequiredService<IRecurringJobManager>()).ToList();
        const int calls = 30;
        using var barrier = new Barrier(calls);

        var triggers = Enumerable.Range(0, calls)
            .Select(i => Task.Run(() => { barrier.SignalAndWait(Ct); return managers[i % managers.Count].TriggerAsync(_name, ct: Ct); }, Ct))
            .ToList();
        var occurrences = await Task.WhenAll(triggers);

        var states = occurrences.GroupBy(o => (o.State, o.SkipReason)).ToDictionary(g => g.Key, g => g.Count());
        var expected = policy switch
        {
            OverlapPolicy.Skip => new Dictionary<(RecurringOccurrenceState, RecurringOccurrenceSkipReason?), int>
            {
                [(RecurringOccurrenceState.Started, null)] = 1,
                [(RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Overlap)] = calls - 1,
            },
            OverlapPolicy.Queue => new()
            {
                [(RecurringOccurrenceState.Started, null)] = 1,
                [(RecurringOccurrenceState.Waiting, null)] = max,
                [(RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull)] = calls - 1 - max,
            },
            _ => new() { [(RecurringOccurrenceState.Started, null)] = calls },
        };
        states.Should().BeEquivalentTo(expected, "the store decides concurrent triggers one after another");
        (await op.Store.AllOccurrencesAsync(_name, Ct)).Select(o => o.Id).Should().BeEquivalentTo(occurrences.Select(o => o.Id));
        var jobs = await KeyHolders.AllJobsAsync(op.Memory);
        jobs.Should().HaveCount(occurrences.Count(o => o.State == RecurringOccurrenceState.Started)).And.NotContain(j => j.State == JobState.Failed);
        if (policy == OverlapPolicy.CancelPrevious)
        {
            jobs.Count(j => j.State == JobState.Enqueued).Should().Be(1, "each start cancelled every earlier job, so only the last is left");
        }
    }
}
