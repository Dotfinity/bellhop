using System.Text;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Queues;
using Bellhop.Scheduling;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The paged reads checked the same way on every store: each store's tests call these with a store of its own, empty and
/// with its schema in place. Nodes, recurring jobs, dashboard API keys and queues are read a page at a time after a
/// cursor, ascending by name in one order for every page, ordinal or by code point; walking the pages by the last name
/// of each gives every record once, as the unpaged read gives it; the samples and last outcomes of a page's nodes and
/// recurring jobs are read for the names given alone.
/// </summary>
internal static class PagedReadStoreChecks
{
    /// <summary>The job name of every job and heartbeat of the checks.</summary>
    public const string Name = "PlainJob";

    /// <summary>The largest count a paged read takes.</summary>
    public const int MaxCount = 1000;

    private static readonly TimeSpan _lease = TimeSpan.FromHours(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Names where ordinal order and code point order agree, and two where they do not: U+FF21 is above every other
    /// character of the BMP here, and a surrogate pair is below it by code unit but above it by code point.
    /// </summary>
    public static IReadOnlyList<string> Names(string prefix) =>
        [prefix + "B", prefix + "a1", prefix + "a2", prefix + "b3", prefix + "c", prefix + "é", prefix + "z-9", prefix + "Ａ", prefix + "\U0001F600"];

    public static async Task SeenNodes_ArePagedByNode_ThoseWithAHeartbeatOrASampleInTheWindow_EachOnce_WithTheirRecordsAsync(IJobStore store)
    {
        var now = await store.GetUtcNowAsync(Ct);
        (await store.GetSeenNodePageAsync(now.AddDays(-1), ConformanceTime.Start.AddYears(-1), null, MaxCount, Ct)).Should().BeEmpty("no node was seen");

        // Worker nodes send heartbeats, and some of them also sample; nodes without the worker only sample. The window of
        // samples starts at a minute past the start: a sample before it does not make a node seen.
        var workers = Names("worker-");
        var clients = Names("client-");
        var since = ConformanceTime.Start.AddMinutes(1);
        foreach (var worker in workers)
        {
            await store.RecordHeartbeatAsync(new NodeHeartbeat(worker, [Name]), Ct);
        }

        await store.RecordNodeStoppedAsync(workers[1], Ct);
        foreach (var (node, i) in workers.Take(4).Concat(clients).Select((n, i) => (n, i)))
        {
            await store.WriteNodeSampleAsync(NodeSampleStoreChecks.Sample(node, ConformanceTime.Start.AddSeconds(i)), Ct);
            if (i % 2 == 0)
            {
                await store.WriteNodeSampleAsync(NodeSampleStoreChecks.Sample(node, since.AddSeconds(i)), Ct);
            }
        }

        var sampledSince = workers.Take(4).Concat(clients).Where((_, i) => i % 2 == 0).ToList();
        var records = (await store.GetNodesAsync(Ct)).ToDictionary(n => n.Node, StringComparer.Ordinal);
        Action<SeenNode, string> withRecord = (seen, what) =>
        {
            if (records.TryGetValue(seen.Node, out var record))
            {
                seen.Record.Should().BeEquivalentTo(record, "{0} is seen with its record, as GetNodesAsync reads it", what);
            }
            else
            {
                seen.Record.Should().BeNull("{0} never sent a heartbeat", what);
            }
        };

        var later = now.AddDays(1);
        await ShouldPageAsync(
            (after, count) => store.GetSeenNodePageAsync(now.AddDays(-1), null, after, count, Ct), n => n.Node, workers, "worker-b", withRecord);
        await ShouldPageAsync(
            (after, count) => store.GetSeenNodePageAsync(later, since, after, count, Ct), n => n.Node, sampledSince, "worker-b", withRecord);
        List<string> seen = [.. workers.Union(sampledSince, StringComparer.Ordinal)];
        await ShouldPageAsync(
            (after, count) => store.GetSeenNodePageAsync(now.AddDays(-1), since, after, count, Ct), n => n.Node, seen, "client-b", withRecord);
        await ShouldPageAsync(
            (after, count) => store.GetSeenNodePageAsync(
                now.AddDays(-1).ToOffset(TimeSpan.FromHours(2)), since.ToOffset(TimeSpan.FromHours(-5)), after, count, Ct),
            n => n.Node,
            seen,
            "client-b",
            withRecord);
        (await store.GetSeenNodePageAsync(later, null, null, MaxCount, Ct)).Should().BeEmpty("no heartbeat is that recent, and samples are not judged");
        (await store.GetSeenNodePageAsync(later, since.AddMinutes(5), null, MaxCount, Ct)).Should().BeEmpty("no heartbeat or sample is that recent");
    }

    public static async Task LatestHeartbeat_IsTheLatestOfTheRecordsTheNodesReadGives_StoppedOnesIncludedAsync(IJobStore store)
    {
        (await store.GetLatestHeartbeatAsync(Ct)).Should().BeNull("no node has sent a heartbeat");
        await store.RecordHeartbeatAsync(new NodeHeartbeat("node-early", [Name]), Ct);
        await store.WriteNodeSampleAsync(NodeSampleStoreChecks.Sample("client-only", ConformanceTime.Start.AddYears(10)), Ct);
        await store.RecordHeartbeatAsync(new NodeHeartbeat("node-late", [Name]), Ct);
        await store.RecordNodeStoppedAsync("node-late", Ct);

        var records = await store.GetNodesAsync(Ct);
        records.Should().HaveCount(2);
        (await store.GetLatestHeartbeatAsync(Ct)).Should().Be(
            records.Max(r => r.LastHeartbeatAt), "the latest heartbeat is the newest record's, a stopped node's included, and a sample is none");
    }

    public static async Task RecurringJobs_ArePagedByName_EachOnce_InOneOrder_AsTheUnpagedReadGivesThemAsync(IJobStore store)
    {
        (await store.GetRecurringJobsAsync(null, MaxCount, Ct)).Should().BeEmpty("no recurring job is stored");
        var names = Names("job-");
        var due = await WholeSecondNowAsync(store);
        foreach (var name in names)
        {
            (await store.AddRecurringJobAsync(RecurringTriggerChecks.Hourly(name, due.AddDays(1)), Ct)).Should().BeTrue("no recurring job has the name {0}", name);
        }

        // A removed job is not paged, and one written since its add pages in its current version.
        await store.AddRecurringJobAsync(RecurringTriggerChecks.Hourly("job-gone", due.AddDays(1)), Ct);
        await WriteAsync(store, "job-gone", _ => null);
        await WriteAsync(store, "job-c", read => read with { State = RecurringJobState.Paused, NextRunAt = null });

        var unpaged = (await store.GetRecurringJobsAsync(Ct)).ToDictionary(j => j.Name, StringComparer.Ordinal);
        unpaged.Should().NotContainKey("job-gone");
        var order = await ShouldPageAsync(
            (after, count) => store.GetRecurringJobsAsync(after, count, Ct),
            j => j.Name,
            names,
            "job-b",
            (read, what) => read.Should().BeEquivalentTo(unpaged[read.Name], "{0} reads as GetRecurringJobsAsync reads it, version included", what));
        (await store.GetRecurringJobsAsync(null, null, Ct)).Select(j => j.Name).Should().Equal(order, "a read with no limit uses the pages' order");
        (await store.GetRecurringJobsAsync(order[2], null, Ct)).Select(j => j.Name).Should().Equal(order.Skip(3), "and starts after the name given");
        foreach (var name in names)
        {
            (await store.GetRecurringJobAsync(name, Ct)).Should().BeEquivalentTo(
                unpaged[name], "{0} is read by its name as GetRecurringJobsAsync reads it, version included", name);
        }

        (await store.GetRecurringJobAsync("job-gone", Ct)).Should().BeNull("a removed job is not read by its name");
        (await store.GetRecurringJobAsync("job-never", Ct)).Should().BeNull("no job has the name");
    }

    public static async Task ApiKeys_ArePagedByName_EachOnce_Ordinally_AsTheReadByNameGivesThemAsync(IJobStore store)
    {
        (await store.GetApiKeyPageAsync(ApiKeyStoreChecks.Dashboard, null, MaxCount, Ct)).Should().BeEmpty("no key is stored");
        string[] names = ["0", "9-x", "a", "a.b", "a_b", "a-b", "ab", "b", "zz"];
        foreach (var name in names)
        {
            (await store.CreateApiKeyAsync(ApiKeyStoreChecks.Key(name, expiresAt: ConformanceTime.Start.AddDays(1)), Ct)).Should().BeTrue();
        }

        (await store.RevokeApiKeyAsync("a.b", Ct)).Should().Be(ApiKeyRevocationOutcome.Revoked);
        await store.ExpireApiKeysAsync(ConformanceTime.Start.AddDays(2), Ct);

        // Key names are ASCII, so ordinal order is the only order.
        var byName = await ByNameAsync(store, names);
        var read = await ShouldPageAsync(
            (after, count) => store.GetApiKeyPageAsync(ApiKeyStoreChecks.Dashboard, after, count, Ct),
            k => k.Name,
            names,
            "a-c",
            (key, what) => key.Should().BeEquivalentTo(byName[key.Name], "{0} reads as it does by its name, in every state", what));
        read.Should().Equal(names.Order(StringComparer.Ordinal), "key names are compared ordinally");
        (byName["a.b"].State, byName["a"].State).Should().Be((ApiKeyState.Revoked, ApiKeyState.Expired));
        (await store.FindApiKeyByNameAsync("never-created", Ct)).Should().BeNull("no key has the name");
    }

    public static async Task ApiKeys_ArePagedPerDashboard_AndNoPageOrCursorHoldsAnotherDashboardsKeyAsync(IJobStore store)
    {
        // Dashboards that a case-insensitive or space-padding comparison would take for this one, and another; their keys'
        // names fall between this dashboard's.
        const string mineDashboard = ApiKeyStoreChecks.Dashboard;
        string[] others = ["/JOBS", mineDashboard + " ", "/other", "/"];
        string[] mine = ["a", "c", "e", "g", "i"];
        string[] theirs = ["b", "d", "f", "h", "j", "0"];
        foreach (var name in mine)
        {
            (await store.CreateApiKeyAsync(ApiKeyStoreChecks.Key(name), Ct)).Should().BeTrue();
        }

        foreach (var (name, i) in theirs.Select((n, i) => (n, i)))
        {
            (await store.CreateApiKeyAsync(ApiKeyStoreChecks.Key(name, dashboard: others[i % others.Length]), Ct)).Should().BeTrue();
        }

        var byName = await ByNameAsync(store, mine);
        await ShouldPageAsync(
            (after, count) => store.GetApiKeyPageAsync(mineDashboard, after, count, Ct),
            k => k.Name,
            mine,
            "b",
            (key, what) => key.Should().BeEquivalentTo(byName[key.Name], "{0} is this dashboard's key, read as it is by its name", what));
        foreach (var other in others)
        {
            var read = new List<string>();
            string? after = null;
            IReadOnlyList<ApiKeyInfo> page;
            do
            {
                page = await store.GetApiKeyPageAsync(other, after, 1, Ct);
                read.AddRange(page.Select(k => k.Name));
                after = page.Count == 0 ? after : page[^1].Name;
            }
            while (page.Count == 1);

            read.Should().Equal(
                theirs.Where((_, i) => others[i % others.Length] == other).Order(StringComparer.Ordinal),
                "the dashboard {0} pages its own keys alone, compared exactly",
                other);
        }

        (await store.GetApiKeyPageAsync("/never", null, MaxCount, Ct)).Should().BeEmpty("no key was created on that dashboard");
        (await store.FindApiKeyByNameAsync("b", Ct))!.Dashboard.Should().Be(others[0], "a read by name finds a key of any dashboard, with its dashboard");
    }

    public static async Task Queues_ArePagedByName_WithTheirDepthsAndSettings_ThoseWithAnEnqueuedJobOrASettingAloneAsync(IJobStore store)
    {
        (await store.GetQueuesAsync(null, MaxCount, Ct)).Should().BeEmpty("no job is stored and no queue has a setting");

        // Every queue of the names holds enqueued jobs: one each, and two in the first.
        var queues = Names("q-");
        foreach (var queue in queues)
        {
            await CreateAsync(store, queue);
        }

        await CreateAsync(store, queues[0]);
        await store.SetQueuePausedAsync(queues[1], true, Ct);
        await store.SetQueueConcurrencyLimitAsync(queues[2], 3, Ct);

        // Listed for a setting alone: a paused queue that never held a job, and one with a limit whose job is processing.
        await store.SetQueuePausedAsync("q-paused-only", true, Ct);
        var held = await CreateAsync(store, "q-limited-only");
        await store.SetQueueConcurrencyLimitAsync("q-limited-only", 2, Ct);
        (await store.ClaimJobByIdAsync(held, "runner", _lease, Ct)).Claimed.Should().NotBeNull();

        // Not listed: queues whose jobs are scheduled, processing or finished, and one whose setting was removed.
        await store.CreateJobAsync(new NewJob(Name, "{}", "q-scheduled", delay: TimeSpan.FromDays(1)), "client", Ct);
        var claimed = await CreateAsync(store, "q-processing");
        (await store.ClaimJobByIdAsync(claimed, "runner", _lease, Ct)).Claimed.Should().NotBeNull();
        var cancelled = await CreateAsync(store, "q-cancelled");
        (await store.CancelJobAsync(cancelled, "operator", Ct))!.Changed.Should().BeTrue();
        await store.SetQueuePausedAsync("q-resumed", true, Ct);
        await store.SetQueuePausedAsync("q-resumed", false, Ct);

        var depths = await store.GetQueueDepthsAsync(Ct);
        var settings = (await store.GetProcessingControlsAsync(Ct)).Queues.ToDictionary(q => q.Name, StringComparer.Ordinal);
        await ShouldPageAsync(
            (after, count) => store.GetQueuesAsync(after, count, Ct),
            q => q.Name,
            [.. queues, "q-paused-only", "q-limited-only"],
            "q-b",
            (queue, what) => queue.Should().BeEquivalentTo(
                new QueueSummary
                {
                    Name = queue.Name,
                    Depth = depths.GetValueOrDefault(queue.Name),
                    IsPaused = settings.GetValueOrDefault(queue.Name)?.IsPaused ?? false,
                    ConcurrencyLimit = settings.GetValueOrDefault(queue.Name)?.ConcurrencyLimit,
                },
                "{0} has the depth GetQueueDepthsAsync counts and the settings GetProcessingControlsAsync reads",
                what));
        (await store.GetQueuesAsync(null, MaxCount, Ct)).Single(q => q.Name == queues[0]).Depth.Should().Be(2);
    }

    public static async Task SamplesOfNodes_AreThoseOfTheNodesNamed_OrderedByNodeThenTimeAsync(IJobStore store)
    {
        var at = ConformanceTime.Start;
        var nodes = Names("worker-");
        var written = new List<NodeSample>();
        foreach (var (node, i) in nodes.Select((n, i) => (n, i)))
        {
            for (var minute = 0; minute < 3; minute++)
            {
                var sample = NodeSampleStoreChecks.Sample(node, at.AddMinutes(minute).AddSeconds(i));
                await store.WriteNodeSampleAsync(sample, Ct);
                written.Add(sample);
            }
        }

        var since = at.AddMinutes(1);
        string[][] reads = [[.. nodes], [nodes[3]], [nodes[^1], nodes[0], nodes[^1], nodes[2]], [nodes[7], "worker-never"]];
        foreach (var named in reads)
        {
            var wanted = named.ToHashSet(StringComparer.Ordinal);
            var read = await store.GetNodeSamplesAsync(since, named, Ct);
            read.Should().BeEquivalentTo(
                written.Where(s => wanted.Contains(s.Node) && s.TakenAt >= since), "the samples since the time of the nodes named are read, each once");
            read.GroupBy(s => s.Node).Should().OnlyContain(g => g.Zip(g.Skip(1)).All(pair => pair.First.TakenAt < pair.Second.TakenAt), "a node's samples are in time order");
            read.Select(s => s.Node).Zip(read.Skip(1).Select(s => s.Node)).Count(pair => pair.First != pair.Second)
                .Should().Be(read.Select(s => s.Node).Distinct().Count() - 1, "each node's samples are read together");
        }

        (await store.GetNodeSamplesAsync(since, [], Ct)).Should().BeEmpty("no node is named");
        (await store.GetNodeSamplesAsync(at.AddMinutes(5), [.. nodes], Ct)).Should().BeEmpty("no sample is that recent");
        (await store.GetNodeSamplesAsync(since, [.. Enumerable.Range(0, MaxCount - 1).Select(i => $"absent-{i}"), nodes[0]], Ct))
            .Should().HaveCount(2, "a read of the most nodes it takes reads the samples of every one");
    }

    public static async Task LastOutcomes_AreTheOutcomesOfTheNamesGiven_ARemovedJobsIncludedAsync(IJobStore store)
    {
        var due = await WholeSecondNowAsync(store);
        string[] names = ["succeeded", "failed", "running", "never-run"];
        foreach (var name in names)
        {
            await store.AddRecurringJobAsync(RecurringTriggerChecks.Hourly(name, due.AddDays(1)), Ct);
        }

        var succeeded = await StartAsync(store, "succeeded");
        (await store.EndRunAsync(succeeded.Id, succeeded.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        var failed = await StartAsync(store, "failed");
        (await store.EndRunAsync(failed.Id, failed.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, null, JobTransitionReason.PermanentFailure), Ct))
            .Should().NotBeNull();
        await StartAsync(store, "running");

        // A name no longer stored keeps its outcome.
        await WriteAsync(store, "succeeded", _ => null);

        string[] asked = [.. names, "never-stored", "failed"];
        var read = await store.GetLastOutcomesAsync(asked, Ct);
        read.Keys.Should().BeEquivalentTo(["succeeded", "failed"], "only a name with an outcome recorded has an entry");
        read["succeeded"].Should().Be(await OutcomeAsync(succeeded, RecurringJobOutcomeKind.Succeeded));
        read["failed"].Should().Be(await OutcomeAsync(failed, RecurringJobOutcomeKind.DeadLettered));
        foreach (var name in asked.Distinct())
        {
            (await store.LastOutcomeAsync(name, Ct)).Should().Be(read.GetValueOrDefault(name), "{0} reads the same alone as among others", name);
        }

        (await store.GetLastOutcomesAsync([], Ct)).Should().BeEmpty("no name is given");

        async Task<RecurringJobOutcome> OutcomeAsync((JobId Id, string LeaseToken, RecurringOccurrence Occurrence) run, RecurringJobOutcomeKind kind) => new()
        {
            Kind = kind,
            OccurrenceId = run.Occurrence.Id,
            ScheduledFor = run.Occurrence.ScheduledFor,
            JobId = run.Id,
            At = (await store.GetJobHistoryAsync(run.Id, Ct))![^1].At,
        };
    }

    public static async Task EachNamespace_PagesItsOwnRecords_AndTheSettingsEveryNamespaceSharesAsync(IJobStore a, IJobStore b)
    {
        var due = await WholeSecondNowAsync(a);
        foreach (var (store, side) in new[] { (a, "a"), (b, "b") })
        {
            await store.RecordHeartbeatAsync(new NodeHeartbeat("node-" + side, [Name]), Ct);
            await store.AddRecurringJobAsync(RecurringTriggerChecks.Hourly("job-" + side, due.AddDays(1)), Ct);
            await store.CreateApiKeyAsync(ApiKeyStoreChecks.Key("key-" + side), Ct);
            await store.WriteNodeSampleAsync(NodeSampleStoreChecks.Sample("node-shared", ConformanceTime.Start.AddSeconds(side == "a" ? 1 : 2)), Ct);
            await CreateAsync(store, "queue-" + side);
            await CreateAsync(store, "queue-both");
        }

        await CreateAsync(b, "queue-both");
        await a.SetQueuePausedAsync("queue-set-by-a", true, Ct);
        (await a.CreateApiKeyAsync(ApiKeyStoreChecks.Key("key-b"), Ct)).Should().BeTrue("a key name is held per namespace");

        foreach (var (store, side, other) in new[] { (a, "a", "b"), (b, "b", "a") })
        {
            (await store.GetLatestHeartbeatAsync(Ct)).Should().Be(
                (await store.GetNodesAsync(Ct)).Single(n => n.Node == "node-" + side).LastHeartbeatAt, "{0} reads its own latest heartbeat", side);
            (await store.GetSeenNodePageAsync(ConformanceTime.Start.AddYears(-1), ConformanceTime.Start, null, MaxCount, Ct))
                .Select(n => (n.Node, n.Record?.Node)).Should().Equal(
                    [("node-" + side, "node-" + side), ("node-shared", null)], "{0} sees its own nodes by their heartbeats and its own samples", side);
            (await store.GetRecurringJobsAsync(null, MaxCount, Ct)).Select(j => j.Name).Should().Equal(["job-" + side], "{0} pages its own recurring jobs", side);
            (await store.GetRecurringJobAsync("job-" + other, Ct)).Should().BeNull("{0} does not read {1}'s recurring job by its name", side, other);
            (await store.GetRecurringJobAsync("job-" + side, Ct))!.Name.Should().Be("job-" + side);
            (await store.GetApiKeyPageAsync(ApiKeyStoreChecks.Dashboard, "key-a", MaxCount, Ct)).Select(k => k.Name).Should().Equal(
                ["key-b"], "{0}'s page after a name it holds or not starts past it", side);
            (await store.GetApiKeyPageAsync(ApiKeyStoreChecks.Dashboard, null, MaxCount, Ct)).Select(k => k.Name).Should().Equal(
                side == "a" ? ["key-a", "key-b"] : ["key-b"], "{0} pages its own keys", side);
            (await store.FindApiKeyByNameAsync("key-a", Ct) is not null).Should().Be(side == "a", "{0} reads its own key by name alone", side);
            (await store.GetNodeSamplesAsync(ConformanceTime.Start, ["node-shared"], Ct)).Select(s => s.TakenAt.ToUniversalTime()).Should().Equal(
                [ConformanceTime.Start.AddSeconds(side == "a" ? 1 : 2)], "{0} reads its own samples of a node id both namespaces use", side);
            var listed = await store.GetQueuesAsync(null, MaxCount, Ct);
            listed.Select(q => q.Name).Should().Equal(["queue-" + side, "queue-both", "queue-set-by-a"], "{0} lists its own queues and every queue with a setting; not {1}'s", side, other);
            listed.Single(q => q.Name == "queue-both").Depth.Should().Be(side == "a" ? 1 : 2, "a depth counts the namespace's own jobs");
            listed.Single(q => q.Name == "queue-set-by-a").Should().BeEquivalentTo(new QueueSummary { Name = "queue-set-by-a", Depth = 0, IsPaused = true });
        }
    }

    public static async Task InvalidArguments_AndCancelledCalls_AreRefusedWithTheDocumentedException_AndChangeNothingAsync(IJobStore store)
    {
        await store.RecordHeartbeatAsync(new NodeHeartbeat("node", [Name]), Ct);
        await CreateAsync(store, "queue");
        var before = await SnapshotAsync(store);

        foreach (var maxCount in new[] { 0, -1, int.MinValue, MaxCount + 1, int.MaxValue })
        {
            foreach (var (what, read) in Pages(store, null, maxCount, Ct))
            {
                (await FluentActions.Awaiting(read).Should().ThrowExactlyAsync<ArgumentOutOfRangeException>("{0} refuses a count of {1}", what, maxCount))
                    .Which.ParamName.Should().Be("maxCount");
            }
        }

        // No store keeps an id or a name with white space at an end or a control character; API key names are lowercase.
        var tooLong = new string('k', Math.Max(Math.Max(NewJob.MaxNameLength, NewJob.MaxQueueLength), JobTransition.MaxNodeLength) + 1);
        foreach (var after in new[] { "", " ", " k", "k ", "a\0b", "a\nb", tooLong })
        {
            foreach (var (what, read) in Pages(store, after, 10, Ct))
            {
                (await FluentActions.Awaiting(read).Should().ThrowExactlyAsync<ArgumentException>("{0} refuses a cursor no store can keep", what))
                    .Which.ParamName.Should().Be("after");
            }
        }

        (await FluentActions.Awaiting(() => store.GetApiKeyPageAsync(ApiKeyStoreChecks.Dashboard, "Upper", 10, Ct)).Should().ThrowExactlyAsync<ArgumentException>())
            .Which.ParamName.Should().Be("after");
        foreach (var dashboard in new[] { "", " ", "a\0b", new string('d', NewApiKey.MaxDashboardLength + 1) })
        {
            (await FluentActions.Awaiting(() => store.GetApiKeyPageAsync(dashboard, null, 10, Ct)).Should().ThrowExactlyAsync<ArgumentException>())
                .Which.ParamName.Should().Be("dashboard");
        }

        (await FluentActions.Awaiting(() => store.GetApiKeyPageAsync(null!, null, 10, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>())
            .Which.ParamName.Should().Be("dashboard");
        foreach (var name in new[] { "", "Upper", "a b" })
        {
            (await FluentActions.Awaiting(() => store.FindApiKeyByNameAsync(name, Ct)).Should().ThrowExactlyAsync<ArgumentException>())
                .Which.ParamName.Should().Be("name");
        }

        (await FluentActions.Awaiting(() => store.FindApiKeyByNameAsync(null!, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>())
            .Which.ParamName.Should().Be("name");
        foreach (var name in new[] { "", " lead", "a\0b", new string('j', NewJob.MaxNameLength + 1) })
        {
            (await FluentActions.Awaiting(() => store.GetRecurringJobAsync(name, Ct)).Should().ThrowExactlyAsync<ArgumentException>())
                .Which.ParamName.Should().Be("name");
        }

        (await FluentActions.Awaiting(() => store.GetRecurringJobAsync(null!, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>())
            .Which.ParamName.Should().Be("name");

        string[][] badNames = [[null!], ["ok", " x"], ["a\0b"], [.. Enumerable.Range(0, MaxCount + 1).Select(i => $"n-{i}")]];
        foreach (var names in badNames)
        {
            (await FluentActions.Awaiting(() => store.GetNodeSamplesAsync(ConformanceTime.Start, names, Ct)).Should().ThrowExactlyAsync<ArgumentException>())
                .Which.ParamName.Should().Be("nodes");
            (await FluentActions.Awaiting(() => store.GetLastOutcomesAsync(names, Ct)).Should().ThrowExactlyAsync<ArgumentException>())
                .Which.ParamName.Should().Be("recurringJobNames");
        }

        (await FluentActions.Awaiting(() => store.GetNodeSamplesAsync(ConformanceTime.Start, null!, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>())
            .Which.ParamName.Should().Be("nodes");
        (await FluentActions.Awaiting(() => store.GetLastOutcomesAsync(null!, Ct)).Should().ThrowExactlyAsync<ArgumentNullException>())
            .Which.ParamName.Should().Be("recurringJobNames");

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        foreach (var (what, read) in Pages(store, null, 10, cancelled.Token))
        {
            await FluentActions.Awaiting(read).Should().ThrowAsync<OperationCanceledException>("{0} is cancelled", what);
        }

        await FluentActions.Awaiting(() => store.GetNodeSamplesAsync(ConformanceTime.Start, ["node"], cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetLastOutcomesAsync(["job"], cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.FindApiKeyByNameAsync("key", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetLatestHeartbeatAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetRecurringJobAsync("job", cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await SnapshotAsync(store)).Should().BeEquivalentTo(before, "a refused read changes nothing");
    }

    /// <summary>
    /// Walks a paged read with every page size from 1 to past the whole, by the last name of each page, and checks each
    /// walk gives every expected record once in one order for every size, ordinal or by code point, each record as
    /// <paramref name="check"/> expects; then that a page after a name that is no record's, <paramref name="between"/>,
    /// starts past it in the same order. Returns the names in the order read.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ShouldPageAsync<T>(
        Func<string?, int, Task<IReadOnlyList<T>>> read, Func<T, string> nameOf, IReadOnlyCollection<string> expected, string between, Action<T, string> check)
    {
        IReadOnlyList<string>? order = null;
        foreach (var maxCount in new[] { 1, 2, 3, expected.Count - 1, expected.Count, expected.Count + 1, MaxCount })
        {
            var walked = new List<T>();
            string? after = null;
            while (true)
            {
                var page = await read(after, maxCount);
                page.Count.Should().BeLessThanOrEqualTo(maxCount, "a read holds at most its count");
                walked.AddRange(page);
                if (page.Count < maxCount)
                {
                    break;
                }

                after = nameOf(page[^1]);
                walked.Count.Should().BeLessThanOrEqualTo(expected.Count, "paging by {0} ends", maxCount);
            }

            var names = walked.Select(nameOf).ToList();
            names.Should().BeEquivalentTo(expected, "pages of {0} give every record once", maxCount);
            if (order is null)
            {
                (IsAscending(names, string.CompareOrdinal) || IsAscending(names, ByCodePoint)).Should().BeTrue(
                    "the names are ascending ordinally or by code point: {0}", string.Join(", ", names));
                order = names;
            }
            else
            {
                names.Should().Equal(order, "every page size reads in one order");
            }

            foreach (var record in walked)
            {
                check(record, nameOf(record));
            }
        }

        var walkedOrder = order ?? throw new InvalidOperationException("No page size was walked.");
        var position = walkedOrder.TakeWhile(name => Compare(walkedOrder, name, between) <= 0).Count();
        (await read(between, MaxCount)).Select(nameOf).Should().Equal(walkedOrder.Skip(position), "a cursor need not be a record's name");
        (await read(walkedOrder[^1], MaxCount)).Should().BeEmpty("no record follows the last");
        return walkedOrder;
    }

    /// <summary>Compares two names in the order <paramref name="order"/> was read in: ordinal, or by code point where the two differ.</summary>
    private static int Compare(IReadOnlyList<string> order, string x, string y) =>
        IsAscending(order, string.CompareOrdinal) ? string.CompareOrdinal(x, y) : ByCodePoint(x, y);

    /// <summary>Each key as the store reads it by its name.</summary>
    private static async Task<Dictionary<string, ApiKeyInfo>> ByNameAsync(IJobStore store, IEnumerable<string> names)
    {
        var keys = new Dictionary<string, ApiKeyInfo>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var key = await store.FindApiKeyByNameAsync(name, Ct);
            key.Should().NotBeNull("the key {0} is stored", name);
            keys.Add(name, key!);
        }

        return keys;
    }

    private static bool IsAscending(IReadOnlyList<string> names, Comparison<string> compare) =>
        names.Zip(names.Skip(1)).All(pair => compare(pair.First, pair.Second) < 0);

    private static int ByCodePoint(string x, string y) => Encoding.UTF8.GetBytes(x).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(y));

    /// <summary>Every paged read with the cursor and count given, by its member's name.</summary>
    private static IEnumerable<(string What, Func<Task> Read)> Pages(IJobStore store, string? after, int maxCount, CancellationToken ct) =>
    [
        (nameof(IJobStore.GetSeenNodePageAsync), () => store.GetSeenNodePageAsync(ConformanceTime.Start, ConformanceTime.Start, after, maxCount, ct)),
        (nameof(IJobStore.GetRecurringJobsAsync), () => store.GetRecurringJobsAsync(after, maxCount, ct)),
        (nameof(IJobStore.GetApiKeyPageAsync), () => store.GetApiKeyPageAsync(ApiKeyStoreChecks.Dashboard, after, maxCount, ct)),
        (nameof(IJobStore.GetQueuesAsync), () => store.GetQueuesAsync(after, maxCount, ct)),
    ];

    private static async Task<object> SnapshotAsync(IJobStore store) => new
    {
        Nodes = await store.GetNodesAsync(Ct),
        Queues = await store.GetQueueDepthsAsync(Ct),
        Controls = await store.GetProcessingControlsAsync(Ct),
        Keys = await store.AllApiKeysAsync(Ct),
        RecurringJobs = await store.GetRecurringJobsAsync(Ct),
    };

    private static async Task<JobId> CreateAsync(IJobStore store, string queue) =>
        (await store.CreateJobAsync(new NewJob(Name, "{}", queue), "client", Ct)).JobId;

    /// <summary>Starts an occurrence of the recurring job and claims its job.</summary>
    private static async Task<(JobId Id, string LeaseToken, RecurringOccurrence Occurrence)> StartAsync(IJobStore store, string name)
    {
        OccurrenceDecision started;
        try
        {
            started = await store.CreateOccurrenceAsync(new NewOccurrence(name, new NewJob(Name, "{}", "recurring"), OverlapPolicy.Allow), "trigger", Ct);
        }
        catch (NotSupportedException)
        {
            Assert.Skip($"{store.GetType().Name} keeps no occurrences, so it records no last outcome for the check to read.");
            throw;
        }

        var id = started.Job!.Id;
        var claim = (await store.ClaimJobByIdAsync(id, "runner", _lease, Ct)).Claimed;
        claim.Should().NotBeNull("the occurrence's job {0} is enqueued", id);
        return (id, claim!.LeaseToken, started.Occurrence);
    }

    private static async Task WriteAsync(IJobStore store, string name, Func<RecurringJobRecord, RecurringJobRecord?> change)
    {
        var read = (await store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == name);
        (await store.WriteRecurringJobAsync(new RecurringJobWrite(read, change(read)), RecurringWrites.Node, Ct)).Should().NotBeNull("nothing else writes {0}", name);
    }

    /// <summary>The store's time, to the whole second, so every store keeps it exactly.</summary>
    private static async Task<DateTimeOffset> WholeSecondNowAsync(IJobStore store)
    {
        var now = await store.GetUtcNowAsync(Ct);
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
    }
}
