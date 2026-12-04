using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Bellhop.Storage.Conformance.Checks;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// The retention cleanups and dashboard reads on a store whose schema is the oldest it accepts, shared by the SQL stores'
/// tests. In a rolling deploy nodes of this release run on a schema that a node of the release before left, so none of
/// their statements may need what a later migration adds, such as an index named in a hint: every test on the latest
/// schema would pass, and the first read on the old one would fail. Each call runs on a few records and its results are
/// checked, not its plan.
/// </summary>
internal static class FloorSchemaChecks
{
    private const string Name = "FloorJob";
    private const string ChildName = "FloorChild";
    private const string Queue = "floor";
    private const string OtherQueue = "other";
    private const string Tag = "floor";
    private const string Flow = "flow-1";
    private const string Recurring = "floor-recurring";
    private const string OtherRecurring = "floor-weekly";
    private const string Cleaner = "cleaner";
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);
    private static readonly TimeSpan Month = TimeSpan.FromDays(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task EveryCleanupAndDashboardRead_GivesItsResults_OnTheOldestSchemaTheStoreAcceptsAsync(ConformanceStore conformance)
    {
        var store = conformance.Store;
        var s = new ConformanceContinuationStore(conformance);
        var schema = await store.GetSchemaAsync(Ct);
        schema.StoredVersion.Should().Be(schema.MinimumVersion, "the database is migrated to the store's floor alone")
            .And.BeLessThan(schema.ExpectedVersion, "a later migration exists, so its indexes are missing");

        // Records that expire: a month and a day pass after they are written, past every retention.
        var start = await store.GetUtcNowAsync(Ct);
        var expired = new List<JobId>
        {
            await SucceededAsync(s, new NewJob(Name, "{}", Queue, tags: [Tag], correlationId: Flow, parameters: Parameters()), log: true),
            await s.CreateAsync(JobState.Cancelled),
            await s.CreateAsync(JobState.DeadLettered),
        };
        var (expiredBatch, expiredMember) = await SucceededBatchAsync(s, "floor-old");
        (await store.AddRecurringJobAsync(RecurringTriggerChecks.Hourly(Recurring, start.AddDays(1)), Ct)).Should().BeTrue();
        (await store.AddRecurringJobAsync(RecurringTriggerChecks.Hourly(OtherRecurring, start.AddDays(2)), Ct)).Should().BeTrue();
        await MissAsync(store);
        await store.RecordHeartbeatAsync(new NodeHeartbeat("worker-old", [Name]), Ct);
        await store.WriteNodeSampleAsync(NodeSampleStoreChecks.Sample("worker-old", start.AddDays(-8)), Ct);
        await store.WriteNodeSampleAsync(NodeSampleStoreChecks.ClientSample("client-old", start.AddDays(-8)), Ct);
        await conformance.PassTimeAsync(Month + TimeSpan.FromDays(1), Ct);

        // Records kept: those written before the minute passes, then those after.
        var kept = await SucceededAsync(s, new NewJob(Name, "{}", Queue, tags: [Tag], correlationId: Flow, parameters: Parameters()), log: true);
        var dead = await s.CreateAsync(JobState.DeadLettered);
        var failed = await s.CreateAsync(JobState.Failed);
        var (keptBatch, _) = await SucceededBatchAsync(s, "floor-new");
        await MissAsync(store);
        var occurrenceJob = await TriggerAndSucceedAsync(s);
        await conformance.PassTimeAsync(TimeSpan.FromMinutes(1), Ct);
        var mark = await store.GetUtcNowAsync(Ct);
        var parent = (await store.CreateJobAsync(new NewJob(Name, "{}", Queue, correlationId: Flow), "client", Ct)).JobId;
        var child = (await store.CreateJobAsync(new NewJob(ChildName, "{}", Queue, parentId: parent, tags: [Tag]), "client", Ct)).JobId;
        var other = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", OtherQueue), "client", Ct)).JobId;
        await store.RecordHeartbeatAsync(new NodeHeartbeat("worker-1", [Name]), Ct);
        await store.WriteNodeSampleAsync(NodeSampleStoreChecks.Sample("worker-1", mark.AddSeconds(-1)), Ct);
        await store.WriteNodeSampleAsync(NodeSampleStoreChecks.ClientSample("client-1", mark.AddSeconds(-2)), Ct);

        // Retention: the batch first, so its removal takes its member with it, then the jobs a few at a time.
        var batches = await store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct);
        batches.Should().ContainSingle("only the old batch expired").Which.Batch.Id.Should().Be(expiredBatch);
        batches[0].Members.Select(m => m.Id).Should().Equal(expiredMember);
        var first = await store.RemoveExpiredJobsAsync(Week, Week, Month, 2, Cleaner, Ct);
        var rest = await store.RemoveExpiredJobsAsync(Week, Week, Month, 100, Cleaner, Ct);
        first.Jobs.Should().HaveCount(2, "a call removes at most the count asked");
        first.Jobs.Concat(rest.Jobs).Select(j => j.Id).Should().BeEquivalentTo(expired, "every old finished job expired, and no kept one");
        (await store.RemoveExpiredJobsAsync(Week, Week, Month, 100, Cleaner, Ct)).Jobs.Should().BeEmpty("nothing else expired");
        (await store.GetJobLogAsync(expired[0], Ct)).Should().BeNull("a removed job's log goes with it");
        (await store.GetJobLogAsync(kept, Ct)).Should().NotBeNull("a kept job keeps its log");
        (await store.RemoveExpiredBatchesAsync(Week, Week, Month, 100, Cleaner, Ct)).Should().BeEmpty("the new batch is kept");
        (await store.GetBatchAsync(keptBatch, Ct)).Should().NotBeNull();
        (await store.RemoveExpiredRecurringMissesAsync(Month, 100, Ct)).Should().Be(1, "the old miss expired and the new one is kept");
        (await store.RemoveExpiredRecurringMissesAsync(Month, 100, Ct)).Should().Be(0);
        (await store.RemoveNodeSamplesAsync(mark - Week, 100, Ct)).Should().Be(2, "the old nodes' samples expired");
        (await store.RemoveNodeSamplesAsync(mark - Week, 100, Ct)).Should().Be(0);

        // The jobs list by each filter that can drive it, alone and with another, walked two at a time: newest first.
        var all = (await conformance.ReadAllJobsAsync(Ct)).Select(j => j.Id).Reverse().ToList();
        all.Should().Contain([kept, dead, failed, occurrenceJob, parent, child, other]).And.NotContain(expired);
        var succeeded = (await conformance.ReadAllJobsAsync(Ct)).Where(j => j.State == JobState.Succeeded).Select(j => j.Id).Reverse().ToList();
        succeeded.Should().HaveCount(3, "the kept job, the new batch's member and the occurrence's job succeeded");
        await ShouldListAsync(store, new JobQuery(), all, "no filter");
        await ShouldListAsync(store, new JobQuery(state: JobState.Succeeded), succeeded, "a state");
        await ShouldListAsync(store, new JobQuery(state: JobState.Enqueued), [other, child, parent], "the enqueued state");
        await ShouldListAsync(store, new JobQuery(names: [Name]), [parent, kept], "a name");
        await ShouldListAsync(store, new JobQuery(names: [Name, ChildName]), [child, parent, kept], "two names");
        await ShouldListAsync(store, new JobQuery(queue: Queue), [child, parent, kept], "a queue");
        await ShouldListAsync(store, new JobQuery(tag: Tag), [child, kept], "a tag");
        await ShouldListAsync(store, new JobQuery(correlationId: Flow), [parent, kept], "a correlation id");
        await ShouldListAsync(store, new JobQuery(parentId: parent), [child], "a parent");
        await ShouldListAsync(store, new JobQuery(createdFrom: mark.AddSeconds(-30)), [other, child, parent], "a creation time from");
        await ShouldListAsync(store, new JobQuery(createdBefore: mark.AddSeconds(-30)), all.Except([other, child, parent]).ToList(), "a creation time before");
        await ShouldListAsync(
            store, new JobQuery(createdFrom: mark.AddSeconds(-30), createdBefore: mark.AddDays(1)), [other, child, parent], "a creation time range");
        await ShouldListAsync(store, new JobQuery(state: JobState.Enqueued, queue: Queue, tag: Tag), [child], "a state, a queue and a tag");
        await ShouldListAsync(store, new JobQuery(names: [Name], correlationId: Flow, createdFrom: mark.AddSeconds(-30)), [parent], "a name, a flow and a time");

        (await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(10), Ct)).Should().Equal([dead], "the old dead letter expired");
        (await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(queue: ContinuationStore.ParentQueue), new JobIndexPage(10), Ct)).Should().Equal(dead);
        (await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(names: [ContinuationStore.Name]), new JobIndexPage(10), Ct)).Should().Equal(dead);
        (await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(tag: Tag), new JobIndexPage(10), Ct)).Should().BeEmpty("no dead letter is tagged");
        (await store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(deadLetteredFrom: mark.AddDays(-1)), new JobIndexPage(10), Ct)).Should().Equal(dead);

        // The overview.
        var states = (await conformance.ReadAllJobsAsync(Ct)).GroupBy(j => j.State).ToDictionary(g => g.Key, g => (long)g.Count());
        var counts = await store.GetJobCountsAsync(TimeSpan.FromHours(1), Ct);
        counts.ByState.Should().BeEquivalentTo(Enum.GetValues<JobState>().ToDictionary(state => state, state => states.GetValueOrDefault(state)));
        (counts.Succeeded, counts.FailedAttempts).Should().Be((3L, 2L), "three jobs succeeded within the hour, one failed and one was dead-lettered");
        var nodes = await store.GetNodesAsync(Ct);
        (await store.GetLatestHeartbeatAsync(Ct)).Should().Be(nodes.Single(n => n.Node == "worker-1").LastHeartbeatAt, "worker-1 sent the latest");

        // The nodes, queues, recurring jobs and keys pages, each read a page and then after its cursor.
        var since = mark.AddDays(-1);
        (await store.GetSeenNodePageAsync(since, since, null, 1, Ct)).Select(n => n.Node).Should().Equal("client-1");
        (await store.GetSeenNodePageAsync(since, since, "client-1", 10, Ct)).Select(n => n.Node).Should().Equal("worker-1");
        (await store.GetSeenNodePageAsync(since, null, null, 10, Ct)).Select(n => n.Node).Should().Equal("worker-1");
        (await store.GetSamplesOfNodesAsync(since, ["client-1", "worker-1", "client-old", "worker-old"], Ct)).Select(n => n.Node)
            .Should().BeEquivalentTo(["client-1", "worker-1"], "the old samples are removed and the new ones read");

        (await store.GetQueuesAsync(null, 1, Ct)).Select(q => (q.Name, q.Depth)).Should().Equal((Queue, 2L));
        (await store.GetQueuesAsync(Queue, 10, Ct)).Select(q => (q.Name, q.Depth)).Should().Equal((OtherQueue, 1L));

        var recurring = await store.GetRecurringJobPageAsync(null, 1, Ct);
        recurring.Select(j => j.Name).Should().Equal(Recurring);
        (await store.GetRecurringJobPageAsync(Recurring, 10, Ct)).Select(j => j.Name).Should().Equal(OtherRecurring);
        (await store.GetRecurringJobAsync(Recurring, Ct)).Should().BeEquivalentTo(recurring[0]);
        (await store.GetRecurringJobAsync("floor-never", Ct)).Should().BeNull();
        var outcomes = await store.GetLastOutcomesAsync([Recurring, OtherRecurring], Ct);
        outcomes.Keys.Should().Equal(Recurring);
        (outcomes[Recurring].Kind, outcomes[Recurring].JobId).Should().Be((RecurringJobOutcomeKind.Succeeded, occurrenceJob));

        (await store.CreateApiKeyAsync(ApiKeyStoreChecks.Key("floor-a", expiresAt: mark.AddHours(1)), Ct)).Should().BeTrue();
        (await store.CreateApiKeyAsync(ApiKeyStoreChecks.Key("floor-b", expiresAt: mark.AddDays(1)), Ct)).Should().BeTrue();
        (await store.CreateApiKeyAsync(ApiKeyStoreChecks.Key("floor-c"), Ct)).Should().BeTrue();
        (await store.ExpireApiKeysAsync(mark.AddHours(2), Ct)).Should().Be(1, "floor-a alone is due by then");
        (await store.GetApiKeyPageAsync(ApiKeyStoreChecks.Dashboard, null, 2, Ct)).Select(k => (k.Name, k.State))
            .Should().Equal(("floor-a", ApiKeyState.Expired), ("floor-b", ApiKeyState.Active));
        (await store.GetApiKeyPageAsync(ApiKeyStoreChecks.Dashboard, "floor-b", 10, Ct)).Select(k => k.Name).Should().Equal("floor-c");
        (await store.FindApiKeyByNameAsync("floor-b", Ct))!.State.Should().Be(ApiKeyState.Active);
        (await store.FindApiKeyByNameAsync("floor-never", Ct)).Should().BeNull();
    }

    private static Dictionary<string, string> Parameters() => new(StringComparer.Ordinal) { ["tenant"] = "acme" };

    // Created through the store, claimed by its id, given a log line when asked, and succeeded.
    private static async Task<JobId> SucceededAsync(ContinuationStore s, NewJob job, bool log)
    {
        var id = (await s.Store.CreateJobAsync(job, ContinuationStore.Client, Ct)).JobId;
        var claim = await s.ClaimAsync(id);
        if (log)
        {
            await CapturedLog.AppendAsync(s.Store, id, claim.LeaseToken, "exported");
        }

        (await s.Store.MarkJobSucceededAsync(id, claim.LeaseToken, "runner", null, Ct)).Should().NotBeNull();
        return id;
    }

    // A batch of one member, which succeeds, so the batch is succeeded.
    private static async Task<(string Batch, JobId Member)> SucceededBatchAsync(ContinuationStore s, string name)
    {
        var creation = await s.Store.CreateBatchAsync(new NewBatch(name, [new NewJob("FloorMember", "{}", "members")], []), ContinuationStore.Client, Ct);
        var member = creation.Members.Should().ContainSingle().Subject.JobId;
        var claim = await s.ClaimAsync(member);
        (await s.Store.MarkJobSucceededAsync(member, claim.LeaseToken, "runner", null, Ct)).Should().NotBeNull();
        (await s.Store.GetBatchAsync(creation.BatchId!, Ct))!.State.Should().Be(BatchState.Succeeded);
        return (creation.BatchId!, member);
    }

    // A miss record of the recurring job, written as an operator's change of its schedule.
    private static async Task MissAsync(IJobStore store)
    {
        var read = (await store.GetRecurringJobAsync(Recurring, Ct))!;
        var at = read.NextRunAt!.Value;
        var result = await store.WriteRecurringJobAsync(
            new RecurringJobWrite(read, read with { NextRunAt = at.AddHours(1) }, missed: new MissedInstants(at, at, 1, 1, RecurringMissDropReason.ScheduleChange)),
            "operator",
            Ct);
        result!.Miss.Should().NotBeNull("the SQL stores keep miss records");
    }

    // The recurring job, due since time passed, triggered: its occurrence's job runs and succeeds, its last outcome.
    private static async Task<JobId> TriggerAndSucceedAsync(ContinuationStore s)
    {
        var read = (await s.Store.GetRecurringJobAsync(Recurring, Ct))!;
        var result = await s.Store.WriteRecurringJobAsync(RecurringTriggerChecks.TriggerOf(read), "runner", Ct);
        var job = result!.Occurrences.Should().ContainSingle().Subject.Job!.Id;
        var claim = await s.ClaimAsync(job);
        (await s.Store.MarkJobSucceededAsync(job, claim.LeaseToken, "runner", null, Ct)).Should().NotBeNull();
        return job;
    }

    // Every page of the list, two jobs at a time, after the last id of the page before.
    private static async Task ShouldListAsync(IJobStore store, JobQuery query, IReadOnlyList<JobId> expected, string filter)
    {
        var read = new List<JobId>();
        JobId? after = null;
        for (var pages = 0; pages < 20; pages++)
        {
            var page = await store.QueryJobsAsync(query, new JobIndexPage(2, after), Ct);
            read.AddRange(page.Select(j => j.Id));
            if (page.Count < 2)
            {
                break;
            }

            after = page[^1].Id;
        }

        read.Should().Equal(expected, "the jobs list by {0} gives its jobs newest first, each once", filter);
    }
}
