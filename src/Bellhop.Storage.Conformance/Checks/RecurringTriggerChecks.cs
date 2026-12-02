using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Recurring triggers and the sweeps beside them under concurrency, checked the same way on every store: a due job is
/// triggered from several nodes' reads at once and lands once per due instant through the compare-and-set, a stale read
/// or the maintenance pause makes a trigger lose, waiting occurrences started from several nodes at once start once each,
/// and expired miss records removed from several nodes at once are removed once each.
/// </summary>
/// <remarks>
/// A job is made due by adding it with its next run a minute ahead of the store's time and letting the minute pass, so the
/// store judges it due by its own clock. Times read before a pass of time are compared only with times read before it.
/// </remarks>
internal static class RecurringTriggerChecks
{
    public const string Triggered = "nightly-cleanup";

    public const string Queued = "tenant-7-export";

    public const string Missing = "weekly-report";

    public const string Client = "client";

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An active runtime job, hourly, whose occurrences enqueue PlainJob.</summary>
    public static RecurringJobRecord Hourly(string name, DateTimeOffset nextRunAt, OverlapPolicy overlap = OverlapPolicy.Allow, int maxQueued = 1) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Runtime,
        State = RecurringJobState.Active,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = overlap,
        MaxQueuedOccurrences = maxQueued,
        Payload = "{}",
        NextRunAt = nextRunAt,
    };

    public static NewOccurrence Occurrence(RecurringJobRecord job, DateTimeOffset? at = null) =>
        new(job.Name, new NewJob("PlainJob", "{}", "recurring"), job.OverlapPolicy, job.MaxQueuedOccurrences, at);

    /// <summary>The trigger a node writes for the instant it read due: the next run an hour on, and its one occurrence.</summary>
    public static RecurringJobWrite TriggerOf(RecurringJobRecord read) =>
        RecurringJobWrite.Trigger(read, read.NextRunAt!.Value.AddHours(1), landsBefore: null, [Occurrence(read, read.NextRunAt)], missed: null);

    /// <summary>
    /// Each round, <paramref name="callers"/> callers spread over <paramref name="nodes"/> read the due job, each as its own
    /// poll would, and write their triggers at once: exactly one lands, the instant gets one occurrence with one job, and the
    /// next run moves an hour on; then the hour passes.
    /// </summary>
    public static async Task TriggersFromManyNodesForOneDueInstant_LandOnce_WithOneOccurrenceAndOneJobAsync(
        ConformanceStore conformance, IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = conformance.Store;
        await DueAsync(conformance, Triggered);
        var jobs = new HashSet<JobId>();
        for (var round = 0; round < rounds; round++)
        {
            var reads = new List<RecurringJobRecord>();
            for (var c = 0; c < callers; c++)
            {
                reads.Add((await nodes[c % nodes.Count].GetDueRecurringJobsAsync(10, Ct)).Should()
                    .ContainSingle("round {0}: the job is due by the store's clock", round).Subject);
            }

            reads.Select(r => r.Version).Distinct().Should().ContainSingle("round {0}: every node read the job as it is stored", round);
            var due = reads[0].NextRunAt!.Value;

            using var go = new ManualResetEventSlim();
            var writes = reads
                .Select((read, c) => Task.Run(
                    async () =>
                    {
                        go.Wait(Ct);
                        return await nodes[c % nodes.Count].WriteRecurringJobAsync(TriggerOf(read), $"node-{c}", Ct);
                    },
                    Ct))
                .ToList();
            go.Set();
            var results = await Task.WhenAll(writes);

            var landed = results.OfType<RecurringJobWriteResult>().Should()
                .ContainSingle("round {0}: of the triggers prepared from one version, exactly one lands", round).Subject;
            landed.Written!.NextRunAt.Should().Be(due.AddHours(1), "round {0}: the trigger moves the next run on", round);
            var decision = landed.Occurrences.Should().ContainSingle("round {0}", round).Subject;
            (decision.Occurrence.ScheduledFor, decision.Occurrence.State).Should().Be((due, RecurringOccurrenceState.Started), "round {0}", round);
            jobs.Add(decision.Job!.Id).Should().BeTrue("round {0}: each occurrence enqueues a job of its own", round);

            var occurrences = await store.GetOccurrencesAsync(Triggered, Ct);
            occurrences.Should().HaveCount(round + 1, "round {0}: each due instant gets one occurrence, however many nodes trigger it", round);
            occurrences[^1].ScheduledFor.Should().Be(due, "round {0}", round);
            (await conformance.ReadAllJobsAsync(Ct)).Select(j => j.Id).Should().BeEquivalentTo(jobs, "round {0}: one job per due instant", round);

            await conformance.PassTimeAsync(TimeSpan.FromHours(1), Ct);
        }
    }

    /// <summary>
    /// A trigger, a pause and a removal prepared from a read that another trigger has since replaced all lose, and change
    /// nothing, even once the next instant is due; a trigger from a fresh read then lands.
    /// </summary>
    public static async Task WritesFromAStaleRead_LoseTheCompareAndSet_AndChangeNothingAsync(ConformanceStore conformance)
    {
        var store = conformance.Store;
        var stale = await DueAsync(conformance, Triggered);
        var landed = await store.WriteRecurringJobAsync(TriggerOf(stale), "node-a", Ct);
        landed.Should().NotBeNull("nothing else wrote the job since node-a read it");
        var current = landed!.Written!;
        current.Version.Should().NotBe(stale.Version, "a write that lands gives the job a new version");

        await StaleWritesLoseAsync(store, stale, current, occurrences: 1, "node-a's trigger replaced the version node-b read");
        await conformance.PassTimeAsync(TimeSpan.FromHours(1), Ct);
        current = (await store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == Triggered);
        await StaleWritesLoseAsync(store, stale, current, occurrences: 1, "the next instant is due, but the version node-b read is still gone");

        var fresh = (await store.GetDueRecurringJobsAsync(10, Ct)).Should().ContainSingle("the next instant is due").Subject;
        (await store.WriteRecurringJobAsync(TriggerOf(fresh), "node-b", Ct)).Should().NotBeNull("node-b read the job again");
        (await store.GetOccurrencesAsync(Triggered, Ct)).Should().HaveCount(2);
    }

    /// <summary>
    /// A trigger of a due job lands nothing while the maintenance pause is on, though the job still reads as due; once the
    /// pause is off the same trigger lands, and a write that is no trigger lands while the pause is on.
    /// </summary>
    public static async Task ATrigger_WhileTheMaintenancePauseIsOn_ChangesNothing_AndLandsOnceItIsOffAsync(ConformanceStore conformance)
    {
        var store = conformance.Store;
        var read = await DueAsync(conformance, Triggered);
        (await store.SetMaintenanceAsync(true, Ct)).Should().BeTrue();

        (await store.WriteRecurringJobAsync(TriggerOf(read), "node-a", Ct)).Should().BeNull("no trigger lands while the maintenance pause is on");
        (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Should().Be(read, "the job keeps its version and next run");
        (await store.GetOccurrencesAsync(Triggered, Ct)).Should().BeEmpty();
        (await conformance.ReadAllJobsAsync(Ct)).Should().BeEmpty();
        (await store.GetDueRecurringJobsAsync(10, Ct)).Should().ContainSingle("the read of due jobs does not read the maintenance pause");

        (await store.SetMaintenanceAsync(false, Ct)).Should().BeTrue();
        var landed = await store.WriteRecurringJobAsync(TriggerOf(read), "node-a", Ct);
        landed.Should().NotBeNull("the pause is off and the job is as node-a read it");
        (await store.GetOccurrencesAsync(Triggered, Ct)).Should().ContainSingle();

        (await store.SetMaintenanceAsync(true, Ct)).Should().BeTrue();
        var written = landed!.Written!;
        var paused = await store.WriteRecurringJobAsync(new RecurringJobWrite(written, written with { State = RecurringJobState.Paused }), "operator", Ct);
        paused.Should().NotBeNull("only a trigger needs the maintenance pause off");
        paused!.Written!.State.Should().Be(RecurringJobState.Paused);
    }

    /// <summary>
    /// Each round, the started occurrence's job succeeds while two occurrences wait behind it, and
    /// <paramref name="callers"/> callers spread over <paramref name="nodes"/> start waiting occurrences at once: exactly one
    /// starts, the earlier of the two, with one new job, and the later keeps waiting behind it.
    /// </summary>
    public static async Task ManyNodesStartingWaitingOccurrencesAtOnce_StartEachOnce_InTheOrderTheyWereCreatedAsync(
        ConformanceStore conformance, IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = conformance.Store;
        var job = await AddAsync(store, Hourly(Queued, (await WholeSecondAsync(store)).AddDays(1), OverlapPolicy.Queue, maxQueued: 2));
        var first = await store.CreateOccurrenceAsync(Occurrence(job), Client, Ct);
        first.Occurrence.State.Should().Be(RecurringOccurrenceState.Started, "nothing is in the way of the first occurrence");
        var running = first.Job!.Id;
        var starts = new List<JobId> { running };
        (await store.CreateOccurrenceAsync(Occurrence(job), Client, Ct)).Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);

        for (var round = 0; round < rounds; round++)
        {
            (await store.CreateOccurrenceAsync(Occurrence(job), Client, Ct)).Occurrence.State
                .Should().Be(RecurringOccurrenceState.Waiting, "round {0}: the started job is unfinished, and one of two places is free", round);
            var waiting = (await store.GetOccurrencesAsync(Queued, Ct)).Where(o => o.State == RecurringOccurrenceState.Waiting).Select(o => o.Id).ToList();
            waiting.Should().HaveCount(2, "round {0}", round);
            (await store.StartWaitingOccurrencesAsync(10, "node-x", Ct)).Should().BeEmpty("round {0}: the started job is unfinished", round);
            await SucceedAsync(store, running);

            using var go = new ManualResetEventSlim();
            var calls = Enumerable.Range(0, callers)
                .Select(c => Task.Run(
                    async () =>
                    {
                        go.Wait(Ct);
                        return await nodes[c % nodes.Count].StartWaitingOccurrencesAsync(10, $"node-{c}", Ct);
                    },
                    Ct))
                .ToList();
            go.Set();
            var decisions = (await Task.WhenAll(calls)).SelectMany(d => d).ToList();

            var decision = decisions.Should()
                .ContainSingle("round {0}: the earlier occurrence starts once, and the later one waits for its job", round).Subject;
            (decision.Occurrence.Id, decision.Occurrence.State).Should().Be((waiting[0], RecurringOccurrenceState.Started), "round {0}", round);
            running = decision.Job!.Id;
            starts.Add(running);
            var now = await store.GetOccurrencesAsync(Queued, Ct);
            now.Single(o => o.Id == waiting[0]).JobId.Should().Be(running, "round {0}", round);
            now.Single(o => o.Id == waiting[1]).State.Should().Be(RecurringOccurrenceState.Waiting, "round {0}", round);
        }

        starts.Should().OnlyHaveUniqueItems();
        (await conformance.ReadAllJobsAsync(Ct)).Select(j => j.Id).Should().BeEquivalentTo(starts, "each start created one job");
    }

    /// <summary>
    /// Each round, miss records are written, time passes beyond their retention and one more is written, and
    /// <paramref name="callers"/> callers spread over <paramref name="nodes"/> remove expired records at once, a few at a
    /// time, until none is left: together they remove each expired record once, and the one not yet expired stays.
    /// </summary>
    public static async Task ManyNodesRemovingExpiredMissesAtOnce_RemoveEachOnce_AndKeepTheOnesNotExpiredAsync(
        ConformanceStore conformance, IReadOnlyList<IJobStore> nodes, int callers, int missesPerRound, int rounds)
    {
        var store = conformance.Store;
        var retention = TimeSpan.FromHours(1);
        await AddAsync(store, Hourly(Missing, (await WholeSecondAsync(store)).AddDays(1)));
        long? kept = null;
        for (var round = 0; round < rounds; round++)
        {
            var recorded = kept is { } before ? new List<long> { before } : [];
            for (var i = 0; i < missesPerRound; i++)
            {
                recorded.Add(await MissAsync(store));
            }

            (await store.RemoveExpiredRecurringMissesAsync(retention, 100, Ct)).Should().Be(0, "round {0}: no record is an hour old yet", round);
            await conformance.PassTimeAsync(retention * 2, Ct);
            kept = await MissAsync(store);

            using var go = new ManualResetEventSlim();
            var calls = Enumerable.Range(0, callers)
                .Select(c => Task.Run(
                    async () =>
                    {
                        go.Wait(Ct);
                        var removed = 0;
                        while (await nodes[c % nodes.Count].RemoveExpiredRecurringMissesAsync(retention, 3, Ct) is > 0 and var count)
                        {
                            removed += count;
                        }

                        return removed;
                    },
                    Ct))
                .ToList();
            go.Set();

            (await Task.WhenAll(calls)).Sum().Should().Be(recorded.Count, "round {0}: each expired record is removed once", round);
            (await store.GetRecurringMissesAsync(0, 1000, Ct)).Select(m => m.Id).Should().Equal([kept.Value], "round {0}: the record not yet expired stays", round);
        }
    }

    private static async Task StaleWritesLoseAsync(IJobStore store, RecurringJobRecord stale, RecurringJobRecord current, int occurrences, string because)
    {
        (await store.WriteRecurringJobAsync(TriggerOf(stale), "node-b", Ct)).Should().BeNull("a trigger from the stale read loses: {0}", because);
        (await store.WriteRecurringJobAsync(new RecurringJobWrite(stale, stale with { State = RecurringJobState.Paused }), "node-b", Ct))
            .Should().BeNull("a pause from the stale read loses: {0}", because);
        (await store.WriteRecurringJobAsync(new RecurringJobWrite(stale, null), "node-b", Ct)).Should().BeNull("a removal from the stale read loses: {0}", because);
        (await store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Should().Be(current, "no losing write changed the job");
        (await store.GetOccurrencesAsync(Triggered, Ct)).Should().HaveCount(occurrences, "no losing write created an occurrence");
    }

    /// <summary>Adds <paramref name="name"/> due a minute ahead, lets the minute pass, and returns it as the store reads it due.</summary>
    private static async Task<RecurringJobRecord> DueAsync(ConformanceStore conformance, string name)
    {
        var store = conformance.Store;
        await AddAsync(store, Hourly(name, (await WholeSecondAsync(store)).AddMinutes(1)));
        (await store.GetDueRecurringJobsAsync(10, Ct)).Should().BeEmpty("its next run is a minute ahead");
        await conformance.PassTimeAsync(TimeSpan.FromMinutes(1), Ct);
        return (await store.GetDueRecurringJobsAsync(10, Ct)).Should().ContainSingle("a minute has passed").Subject;
    }

    private static async Task<RecurringJobRecord> AddAsync(IJobStore store, RecurringJobRecord job)
    {
        (await store.AddRecurringJobAsync(job, Ct)).Should().BeTrue("no recurring job has the name {0}", job.Name);
        return (await store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == job.Name);
    }

    /// <summary>Writes a schedule change of <see cref="Missing"/> that passes over its next run, and returns the record's id.</summary>
    private static async Task<long> MissAsync(IJobStore store)
    {
        var read = (await store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == Missing);
        var at = read.NextRunAt!.Value;
        var result = await store.WriteRecurringJobAsync(
            new RecurringJobWrite(read, read with { NextRunAt = at.AddHours(1) }, missed: new MissedInstants(at, at, 1, 1, RecurringMissDropReason.ScheduleChange)),
            "operator",
            Ct);
        result.Should().NotBeNull("nothing else writes {0}", Missing);
        if (result!.Miss is null)
        {
            Assert.Skip($"{store.GetType().Name} keeps no miss records, so the checks of their removal do not apply.");
        }

        return result.Miss!.Id;
    }

    private static async Task SucceedAsync(IJobStore store, JobId id)
    {
        var claim = (await store.ClaimJobByIdAsync(id, "runner", Lease, Ct)).Claimed;
        claim.Should().NotBeNull("job {0} is enqueued", id);
        (await store.MarkJobSucceededAsync(id, claim!.LeaseToken, "runner", null, Ct)).Should().NotBeNull();
    }

    // A store may keep coarser times than a tick; a next run of whole seconds reads back as written.
    private static async Task<DateTimeOffset> WholeSecondAsync(IJobStore store)
    {
        var now = await store.GetUtcNowAsync(Ct);
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }
}
