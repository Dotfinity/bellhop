using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A recurring job's latest occurrences with what their jobs did, checked the same way on every store: each store's tests
/// call these with a store of its own, empty and with its schema in place. The read gives the newest occurrences of one
/// name, newest first by id, at most the count asked for, each exactly as <see cref="IJobStore.GetOccurrencesAsync"/>
/// gives it, with its job's state while the job is stored and the start and end of the job's latest attempt as the job's
/// own history records them; it reads no other name's or namespace's occurrences and changes nothing.
/// </summary>
/// <remarks>
/// Occurrences and the moves of their jobs are made with the store's own calls, time passing between them so that each
/// attempt's start and end, and a retried job's attempts, lie apart. Times are compared with the job's history read after
/// the last pass of time, at the store's resolution.
/// </remarks>
internal static class RecurringHistoryStoreChecks
{
    /// <summary>The recurring job whose occurrences a check reads.</summary>
    public const string Name = "nightly-report";

    /// <summary>Another recurring job, whose occurrences the reads of <see cref="Name"/> never hold.</summary>
    public const string Other = "hourly-sync";

    private const string _node = "trigger";

    private const string _runner = "runner";

    private static readonly TimeSpan _lease = TimeSpan.FromHours(1);

    private static readonly TimeSpan _step = TimeSpan.FromMinutes(1);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task TheRead_GivesTheNewestOccurrencesNewestFirst_AtMostMaxCountAsync(IJobStore store)
    {
        // Every ninth occurrence is the other job's, so the ids of the two interleave. The first of each starts a job that
        // stays enqueued and the rest are skipped as overlaps, so they enqueue nothing. Their instants are out of id order,
        // so a read by instant rather than by id fails.
        for (var i = 0; i < 60; i++)
        {
            await CreateAsync(store, Name, OverlapPolicy.Skip, at: ConformanceTime.Start.AddHours((i * 37) % 60));
            if (i % 9 == 0)
            {
                await CreateAsync(store, Other, OverlapPolicy.Skip, at: ConformanceTime.Start.AddHours(-i));
            }
        }

        var all = await store.GetOccurrencesAsync(Name, Ct);
        all.Should().HaveCount(60);
        var others = await store.GetOccurrencesAsync(Other, Ct);
        others.Should().HaveCount(7);

        ShouldBeTheNewest(await store.GetLatestOccurrencesAsync(Name, 50, Ct), all, 50, "the newest 50 of 60, the 10 oldest left out");
        ShouldBeTheNewest(await store.GetLatestOccurrencesAsync(Name, 1, Ct), all, 1, "the newest one");
        ShouldBeTheNewest(await store.GetLatestOccurrencesAsync(Name, 59, Ct), all, 59, "all but the oldest");
        foreach (var maxCount in new[] { 60, 61, int.MaxValue })
        {
            ShouldBeTheNewest(await store.GetLatestOccurrencesAsync(Name, maxCount, Ct), all, 60, $"all 60, read with a maxCount of {maxCount}");
        }

        ShouldBeTheNewest(await store.GetLatestOccurrencesAsync(Other, 50, Ct), others, 7, "all 7 of the other job");
        ShouldBeTheNewest(await store.GetLatestOccurrencesAsync(Other, 7, Ct), others, 7, "all 7 of the other job, read with a maxCount of 7");
        ShouldBeTheNewest(await store.GetLatestOccurrencesAsync(Other, 6, Ct), others, 6, "the newest 6 of the other job's 7");
    }

    public static async Task EachOccurrence_ReadsAsGetOccurrencesGivesIt_WithItsJobsStateAndLatestAttemptAsync(
        ConformanceStore conformance, TimeSpan resolution)
    {
        var store = conformance.Store;
        var expected = await OccurrencesInEveryStateAsync(conformance);
        var occurrences = await store.GetOccurrencesAsync(Name, Ct);
        occurrences.Should().HaveCount(expected.Count);

        var read = await store.GetLatestOccurrencesAsync(Name, 50, Ct);

        read.Select(r => r.Occurrence).Should().Equal(occurrences.Reverse(), "each occurrence reads exactly as GetOccurrencesAsync gives it, newest first");
        foreach (var run in read)
        {
            var (what, state, reason, jobState, attempts) = expected[run.Occurrence.Id];
            (run.Occurrence.State, run.Occurrence.SkipReason).Should().Be((state, reason), "the {0} occurrence was made so", what);
            run.JobState.Should().Be(jobState, "the {0} occurrence's job state", what);
            if (attempts == 0)
            {
                (run.AttemptStartedAt, run.AttemptEndedAt).Should().Be(((DateTimeOffset?)null, (DateTimeOffset?)null), "the {0} occurrence's job ran no attempt that is stored", what);
                continue;
            }

            var history = await store.GetJobHistoryAsync(run.Occurrence.JobId!, Ct);
            history.Should().NotBeNull("the {0} occurrence's job is stored", what);
            var made = Attempts(history!);
            made.Should().HaveCount(attempts, "the {0} occurrence's job ran so many attempts", what);
            var (start, end) = made[^1];
            ShouldBeAt(run.AttemptStartedAt, start, resolution, $"the start of the {what} occurrence's latest attempt");
            if (end is { } ended)
            {
                ShouldBeAt(run.AttemptEndedAt, ended, resolution, $"the end of the {what} occurrence's latest attempt");
                ended.Should().BeAfter(start + resolution, "time passed while the {0} occurrence's attempt ran, so its start and end differ", what);
            }
            else
            {
                run.AttemptEndedAt.Should().BeNull("the {0} occurrence's attempt still runs", what);
            }

            if (made.Count > 1)
            {
                start.Should().BeAfter(made[0].End!.Value + resolution, "the earlier attempt of the {0} occurrence's job lies before its latest, so reading it fails", what);
            }
        }
    }

    public static async Task TheRead_ChangesNothingAsync(ConformanceStore conformance)
    {
        var store = conformance.Store;
        await OccurrencesInEveryStateAsync(conformance);
        var before = await SnapshotAsync(conformance);

        foreach (var name in new[] { Name, Other, "never-stored" })
        {
            foreach (var maxCount in new[] { 1, 5, 50, int.MaxValue })
            {
                await store.GetLatestOccurrencesAsync(name, maxCount, Ct);
            }
        }

        (await SnapshotAsync(conformance)).Should().BeEquivalentTo(before, o => o.WithStrictOrdering(), "the read changes no occurrence, job, history, recurring job or last outcome");
    }

    public static async Task EachNamesRead_HoldsOnlyItsOwnOccurrences_AndANameNotStoredReadsAsItsOccurrencesAsync(IJobStore store)
    {
        await AddAsync(store, Name);
        await AddAsync(store, Other);
        var jobsOfName = new List<JobId>();
        var jobsOfOther = new List<JobId>();
        for (var i = 0; i < 4; i++)
        {
            jobsOfName.Add((await CreateAsync(store, Name, OverlapPolicy.Allow)).Job!.Id);
            jobsOfOther.Add((await CreateAsync(store, Other, OverlapPolicy.Allow)).Job!.Id);
        }

        await CreateAsync(store, Name, OverlapPolicy.Skip);
        await WriteAsync(store, Other, _ => null);
        (await store.GetRecurringJobsAsync(Ct)).Select(j => j.Name).Should().Equal([Name], "the other job is removed");

        var ofName = await store.GetLatestOccurrencesAsync(Name, 50, Ct);
        var ofOther = await store.GetLatestOccurrencesAsync(Other, 50, Ct);

        ofName.Select(r => r.Occurrence).Should().Equal((await store.GetOccurrencesAsync(Name, Ct)).Reverse());
        ofName.Should().HaveCount(5).And.OnlyContain(r => r.Occurrence.RecurringJobName == Name, "{0}'s read holds none of {1}'s occurrences", Name, Other);
        ofName.Select(r => r.Occurrence.JobId).OfType<JobId>().Should().BeEquivalentTo(jobsOfName);
        ofOther.Select(r => r.Occurrence).Should().Equal(
            (await store.GetOccurrencesAsync(Other, Ct)).Reverse(), "a removed job's occurrences read as GetOccurrencesAsync gives them");
        ofOther.Should().HaveCount(4).And.OnlyContain(r => r.Occurrence.RecurringJobName == Other, "{0}'s read holds none of {1}'s occurrences", Other, Name);
        ofOther.Select(r => r.Occurrence.JobId).OfType<JobId>().Should().BeEquivalentTo(jobsOfOther);
        ofOther.Should().OnlyContain(r => r.JobState == JobState.Enqueued, "removing a recurring job leaves its occurrences' jobs");

        // Names close to the stored ones, which a read by prefix, pattern or case may take for them.
        foreach (var name in new[] { "never-stored", "nightly", "nightly-report-2", "nightly_report", "Nightly-Report", "%" })
        {
            (await store.GetLatestOccurrencesAsync(name, 50, Ct)).Select(r => r.Occurrence).Should().Equal(
                (await store.GetOccurrencesAsync(name, Ct)).Reverse(), "\"{0}\" reads as GetOccurrencesAsync gives its occurrences", name);
        }

        (await store.GetLatestOccurrencesAsync("never-stored", 50, Ct)).Should().BeEmpty("a name never stored has no occurrence");
    }

    public static async Task InvalidArguments_AndACancelledCall_AreRefusedWithTheDocumentedException_AndChangeNothingAsync(ConformanceStore conformance)
    {
        var store = conformance.Store;
        await AddAsync(store, Name);
        await CreateAsync(store, Name, OverlapPolicy.Allow);
        await CreateAsync(store, Name, OverlapPolicy.Skip);
        var before = await SnapshotAsync(conformance);

        var refused = (await FluentActions.Awaiting(() => store.GetLatestOccurrencesAsync(null!, 50, Ct))
            .Should().ThrowAsync<ArgumentNullException>("a null name is refused")).Which;
        refused.ParamName.Should().Be("recurringJobName");

        foreach (var name in new[] { Name, "never-stored" })
        {
            foreach (var maxCount in new[] { 0, -1, int.MinValue })
            {
                var exception = (await FluentActions.Awaiting(() => store.GetLatestOccurrencesAsync(name, maxCount, Ct))
                    .Should().ThrowAsync<ArgumentOutOfRangeException>("reading {0} occurrences of \"{1}\" is refused", maxCount, name)).Which;
                exception.ParamName.Should().Be("maxCount");
            }

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            await FluentActions.Awaiting(() => store.GetLatestOccurrencesAsync(name, 50, cancelled.Token))
                .Should().ThrowAsync<OperationCanceledException>("a cancelled read of \"{0}\" is refused", name);
        }

        (await SnapshotAsync(conformance)).Should().BeEquivalentTo(before, o => o.WithStrictOrdering(), "no refused or cancelled read changed anything");
        (await store.GetLatestOccurrencesAsync(Name, 50, Ct)).Should().HaveCount(2, "the read still works after the refused ones");
    }

    public static async Task OccurrencesOfA_AreNotReadInB_AndBReadsItsOwnAsync(IJobStore a, IJobStore b)
    {
        var jobsOfA = new List<JobId>();
        for (var i = 0; i < 3; i++)
        {
            jobsOfA.Add((await CreateAsync(a, Name, OverlapPolicy.Allow)).Job!.Id);
        }

        await CreateAsync(a, Other, OverlapPolicy.Allow);

        (await b.GetLatestOccurrencesAsync(Name, 50, Ct)).Should().BeEmpty("B reads none of A's occurrences of {0}", Name);
        (await b.GetLatestOccurrencesAsync(Other, 50, Ct)).Should().BeEmpty("B reads none of A's occurrences of {0}", Other);

        var jobsOfB = new List<JobId>();
        for (var i = 0; i < 2; i++)
        {
            jobsOfB.Add((await CreateAsync(b, Name, OverlapPolicy.Allow)).Job!.Id);
        }

        var ofA = await a.GetLatestOccurrencesAsync(Name, 50, Ct);
        var ofB = await b.GetLatestOccurrencesAsync(Name, 50, Ct);

        ofA.Select(r => r.Occurrence).Should().Equal((await a.GetOccurrencesAsync(Name, Ct)).Reverse(), "A reads its own occurrences, those B made after left out");
        ofA.Select(r => r.Occurrence.JobId!).Should().Equal(jobsOfA.AsEnumerable().Reverse());
        ofA.Should().OnlyContain(r => r.JobState == JobState.Enqueued, "A's occurrences' jobs are A's");
        ofB.Select(r => r.Occurrence).Should().Equal((await b.GetOccurrencesAsync(Name, Ct)).Reverse(), "B reads its own occurrences only");
        ofB.Select(r => r.Occurrence.JobId!).Should().Equal(jobsOfB.AsEnumerable().Reverse());
        ofB.Should().OnlyContain(r => r.JobState == JobState.Enqueued, "B's occurrences' jobs are B's");
        (await b.GetLatestOccurrencesAsync(Other, 50, Ct)).Should().BeEmpty("B still reads none of A's occurrences of {0}", Other);
    }

    /// <summary>
    /// Makes occurrences of <see cref="Name"/> in every state its read tells apart, oldest first: started with a job that
    /// succeeded, was dead-lettered after a retry, was cancelled before any attempt and while it ran, was deleted, still
    /// runs, or is enqueued; skipped as an overlap, for a full queue, and while waiting when the job was paused, orphaned
    /// and removed; and waiting. Returns what each was made as, by id: its state and skip reason, its job's state, and how
    /// many attempts its stored job's history holds.
    /// </summary>
    private static async Task<IReadOnlyDictionary<long, (string What, RecurringOccurrenceState State, RecurringOccurrenceSkipReason? Reason, JobState? JobState, int Attempts)>>
        OccurrencesInEveryStateAsync(ConformanceStore conformance)
    {
        var store = conformance.Store;
        var made = new Dictionary<long, (string, RecurringOccurrenceState, RecurringOccurrenceSkipReason?, JobState?, int)>();
        await AddAsync(store, Name);

        var succeeded = await CreateAsync(store, Name, OverlapPolicy.Allow);
        var token = await ClaimAsync(store, succeeded.Job!.Id);
        await conformance.PassTimeAsync(_step, Ct);
        (await store.MarkJobSucceededAsync(succeeded.Job.Id, token, _runner, null, Ct)).Should().NotBeNull();
        made.Add(succeeded.Occurrence.Id, ("succeeded", RecurringOccurrenceState.Started, null, JobState.Succeeded, 1));

        var deadLettered = await CreateAsync(store, Name, OverlapPolicy.Allow);
        var deadId = deadLettered.Job!.Id;
        token = await ClaimAsync(store, deadId);
        await conformance.PassTimeAsync(_step, Ct);
        (await store.MarkJobFailedAsync(deadId, token, _runner, _failure, TimeSpan.FromSeconds(1), JobTransitionReason.Failed, null, Ct)).Should().NotBeNull();
        await conformance.PassTimeAsync(_step, Ct);
        (await store.PromoteDueJobsAsync(10, TimeSpan.FromSeconds(1), _node, Ct)).Promoted.Should().Contain(deadId, "its retry is due");
        token = await ClaimAsync(store, deadId);
        await conformance.PassTimeAsync(_step, Ct);
        (await store.MarkJobFailedAsync(deadId, token, _runner, _failure, null, JobTransitionReason.AttemptsExhausted, null, Ct)).Should().NotBeNull();
        made.Add(deadLettered.Occurrence.Id, ("dead-lettered after a retry", RecurringOccurrenceState.Started, null, JobState.DeadLettered, 2));

        var cancelledBefore = await CreateAsync(store, Name, OverlapPolicy.Allow);
        (await store.CancelJobAsync(cancelledBefore.Job!.Id, _node, Ct))!.Job.State.Should().Be(JobState.Cancelled);
        made.Add(cancelledBefore.Occurrence.Id, ("cancelled before any attempt", RecurringOccurrenceState.Started, null, JobState.Cancelled, 0));

        var cancelledWhile = await CreateAsync(store, Name, OverlapPolicy.Allow);
        token = await ClaimAsync(store, cancelledWhile.Job!.Id);
        await conformance.PassTimeAsync(_step, Ct);
        (await store.CancelJobAsync(cancelledWhile.Job.Id, _node, Ct))!.Job.State.Should().Be(JobState.Processing, "a running job's cancellation is requested");
        (await store.MarkJobCancelledAsync(cancelledWhile.Job.Id, token, _runner, null, null, Ct)).Should().NotBeNull();
        made.Add(cancelledWhile.Occurrence.Id, ("cancelled while it ran", RecurringOccurrenceState.Started, null, JobState.Cancelled, 1));

        var deleted = await CreateAsync(store, Name, OverlapPolicy.Allow);
        token = await ClaimAsync(store, deleted.Job!.Id);
        await conformance.PassTimeAsync(_step, Ct);
        (await store.MarkJobSucceededAsync(deleted.Job.Id, token, _runner, null, Ct)).Should().NotBeNull();
        (await store.DeleteJobAsync(deleted.Job.Id, _node, Ct)).Should().NotBeNull();
        made.Add(deleted.Occurrence.Id, ("deleted", RecurringOccurrenceState.Started, null, null, 0));

        var running = await CreateAsync(store, Name, OverlapPolicy.Allow);
        await ClaimAsync(store, running.Job!.Id);
        made.Add(running.Occurrence.Id, ("running", RecurringOccurrenceState.Started, null, JobState.Processing, 1));

        // The running job is in the way of every occurrence from here on.
        var overlap = await CreateAsync(store, Name, OverlapPolicy.Skip);
        made.Add(overlap.Occurrence.Id, ("overlap", RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Overlap, null, 0));

        var paused = await CreateAsync(store, Name, OverlapPolicy.Queue);
        var queueFull = await CreateAsync(store, Name, OverlapPolicy.Queue);
        made.Add(queueFull.Occurrence.Id, ("queue full", RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull, null, 0));
        await WriteAsync(store, Name, r => r with { State = RecurringJobState.Paused });
        await WriteAsync(store, Name, r => r with { State = RecurringJobState.Active });
        made.Add(paused.Occurrence.Id, ("waiting when paused", RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Paused, null, 0));

        var orphaned = await CreateAsync(store, Name, OverlapPolicy.Queue);
        await WriteAsync(store, Name, r => r with { State = RecurringJobState.Orphaned, StateBeforeOrphan = RecurringJobState.Active });
        await WriteAsync(store, Name, r => r with { State = RecurringJobState.Active, StateBeforeOrphan = null });
        made.Add(orphaned.Occurrence.Id, ("waiting when orphaned", RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Orphaned, null, 0));

        var removed = await CreateAsync(store, Name, OverlapPolicy.Queue);
        await WriteAsync(store, Name, _ => null);
        await AddAsync(store, Name);
        made.Add(removed.Occurrence.Id, ("waiting when removed", RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Removed, null, 0));

        var waiting = await CreateAsync(store, Name, OverlapPolicy.Queue);
        made.Add(waiting.Occurrence.Id, ("waiting", RecurringOccurrenceState.Waiting, null, null, 0));

        var enqueued = await CreateAsync(store, Name, OverlapPolicy.Allow);
        made.Add(enqueued.Occurrence.Id, ("enqueued", RecurringOccurrenceState.Started, null, JobState.Enqueued, 0));

        return made;
    }

    /// <summary>Each attempt a job's history records: a move into Processing, and the first move out of it after, if any.</summary>
    private static List<(DateTimeOffset Start, DateTimeOffset? End)> Attempts(IReadOnlyList<JobTransition> history)
    {
        var attempts = new List<(DateTimeOffset, DateTimeOffset?)>();
        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].To == JobState.Processing)
            {
                var end = history.Skip(i + 1).FirstOrDefault(t => t.From == JobState.Processing);
                attempts.Add((history[i].At, end?.At));
            }
        }

        return attempts;
    }

    /// <summary>What the read must leave as it is: the occurrences, every job with its history, the recurring jobs and the last outcome.</summary>
    private static async Task<object> SnapshotAsync(ConformanceStore conformance)
    {
        var store = conformance.Store;
        var jobs = await conformance.ReadAllJobsAsync(Ct);
        var histories = new List<IReadOnlyList<JobTransition>?>();
        foreach (var job in jobs)
        {
            histories.Add(await store.GetJobHistoryAsync(job.Id, Ct));
        }

        return new
        {
            OfName = await store.GetOccurrencesAsync(Name, Ct),
            OfOther = await store.GetOccurrencesAsync(Other, Ct),
            Jobs = jobs,
            Histories = histories,
            Recurring = await store.GetRecurringJobsAsync(Ct),
            LastOutcome = await store.GetLastOutcomeAsync(Name, Ct),
        };
    }

    private static void ShouldBeTheNewest(IReadOnlyList<RecurringOccurrenceRun> read, IReadOnlyList<RecurringOccurrence> all, int count, string what) =>
        read.Select(r => r.Occurrence).Should().Equal(all.Reverse().Take(count), "the read gives {0}, newest first by id", what);

    private static void ShouldBeAt(DateTimeOffset? read, DateTimeOffset expected, TimeSpan resolution, string what) =>
        read.Should().NotBeNull(what).And.BeCloseTo(expected, resolution, "{0} is the time the job's history records", what);

    private static async Task<OccurrenceDecision> CreateAsync(IJobStore store, string name, OverlapPolicy policy, DateTimeOffset? at = null)
    {
        try
        {
            return await store.CreateOccurrenceAsync(new NewOccurrence(name, new NewJob("PlainJob", "{}", "recurring"), policy, 1, at), _node, Ct);
        }
        catch (NotSupportedException)
        {
            Assert.Skip($"{store.GetType().Name} keeps no occurrences, so the checks of their read do not apply.");
            throw;
        }
    }

    private static async Task<string> ClaimAsync(IJobStore store, JobId id)
    {
        var claim = (await store.ClaimJobByIdAsync(id, _runner, _lease, Ct)).Claimed;
        claim.Should().NotBeNull("job {0} is enqueued", id);
        return claim!.LeaseToken;
    }

    private static async Task AddAsync(IJobStore store, string name)
    {
        var now = await store.GetUtcNowAsync(Ct);
        var wholeSecond = new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        (await store.AddRecurringJobAsync(RecurringTriggerChecks.Hourly(name, wholeSecond.AddDays(1)), Ct)).Should().BeTrue("no recurring job has the name {0}", name);
    }

    private static async Task WriteAsync(IJobStore store, string name, Func<RecurringJobRecord, RecurringJobRecord?> change)
    {
        var read = (await store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == name);
        (await store.WriteRecurringJobAsync(new RecurringJobWrite(read, change(read)), RecurringWrites.Node, Ct)).Should().NotBeNull("nothing else writes {0}", name);
    }
}
