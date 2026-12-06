using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The scenario run's deliberate failures of a worker node, per store: killed mid-job, paused past its lease while its handler
/// runs, and stopped gracefully under load; then killed while it runs several jobs, a job holding a concurrency key, a
/// job at its last attempt and a parent with a continuation. Each job is a Hold or one of its kind, which runs until the
/// test releases it on the node that runs it and ignores its token, so every run lasts as long as the step needs.
/// </summary>
public sealed class NodeFailureTests(DemoApps apps)
{
    // Bellhop's ShutdownTimeout is cut to keep a graceful stop short.
    private const string _settings = """{ "Bellhop": { "ShutdownTimeout": "00:00:02" } }""";

    // Held jobs created at most until both workers run one: a worker left idle claims long before.
    private const int _maxHolds = 20;

    // A recovery waits for the lease to end, on a machine that may be loaded.
    private static readonly TimeSpan _recoveryTimeout = TimeSpan.FromSeconds(90);

    // Long enough for several of a node's claim passes, to see that a job is left waiting.
    private static readonly TimeSpan _settle = TimeSpan.FromSeconds(3);

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "SCN-102")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "SCN-117")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "SCN-115")]
    [Trait("Req", "REQ-139")]
    [Trait("Req", "REQ-140")]
    public async Task AWorkerKilledPausedOrStopped_HandsItsJobsToAnotherNode_AndAStaleRunWritesNothing(ScenarioStore store)
    {
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-node-failures", _settings);
        var record = cluster.Record;

        const string KillStep = "Kill a worker mid-job";
        const string KillExpected = "SCN-102, REQ-132: once the lease ends by the store's clock, another node returns the job to Enqueued as Interrupted with the attempt counted, claims it as attempt 2 and completes it";
        const string PauseStep = "Pause a worker past its lease";
        const string PauseExpected = "SCN-117, INV-128: the job recovered and claimed elsewhere cannot be renewed or completed by the paused run once it goes on; only the new run's result counts";
        const string StopStep = "Stop a worker gracefully under load";
        const string StopExpected = "SCN-115, REQ-139, REQ-140: after ShutdownTimeout the stopping node hands its unfinished jobs back (Shutdown, attempt not counted), and another node runs them as attempt 1";

        if (store == ScenarioStore.InMemory)
        {
            const string Why = "the in-memory store lives in the node's process: the jobs die with it, and no other process shares it";
            record.NotRun(KillStep, KillExpected, Why);
            record.NotRun(PauseStep, PauseExpected, Why);
            record.NotRun(StopStep, StopExpected, Why);
            record.ShouldHaveRunAStep();
            return;
        }

        // On SQLite the one node is also the client, so the node that replaces it takes its place.
        var survivor = cluster.Client;
        await record.StepAsync(KillStep, KillExpected, async observed =>
        {
            var id = await cluster.Client.CreateJobAsync("hold default killed-1");
            var killed = await cluster.RunOfAsync(id);
            var aliveAt = await StoreNowAsync(cluster);
            await killed.KillAsync();
            observed.Add($"job {id} ran on {killed.Name} (pid {killed.Id}), which was killed");

            if (!cluster.IsClustered)
            {
                // One node at a time on SQLite: the same app is started again on the file.
                survivor = await cluster.StartNodeAsync("node-restarted", ScenarioRoles.Worker);
            }
            else
            {
                survivor = cluster.Workers.Single(w => w != killed);
            }

            (await cluster.RunOfAsync(id, attempt: 2, _recoveryTimeout)).Should().BeSameAs(survivor);
            await survivor.ReleaseAsync("killed-1");
            var job = await survivor.UntilFinishedAsync(id);
            var history = (await survivor.ReadHistoryAsync(id))!;
            observed.Add($"{history.Describe()}; runs {cluster.RunsOf(id)}; events {cluster.EventsOf(id)}");
            job.State.Should().Be(JobState.Succeeded);
            job.Attempt.Should().Be(2, "the interrupted attempt stays counted");
            history.Select(t => t.Reason).Should().Equal(
                JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Interrupted, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
            history[1].Node.Should().Contain($":{killed.Id}:");
            var interrupted = history[2];
            interrupted.From.Should().Be(JobState.Processing);
            interrupted.To.Should().Be(JobState.Enqueued);
            interrupted.Node.Should().Contain($":{survivor.Id}:", "a running node recovers it");
            interrupted.At.Should().BeOnOrAfter(history[1].At + ScenarioCluster.LeaseDuration, "the lease, which only grows from the claim, ended first by the store's clock");
            interrupted.At.Should().BeOnOrAfter(aliveAt, "its holder renewed the lease until it was killed");
            history[3].Node.Should().Contain($":{survivor.Id}:");
            history[4].Node.Should().Contain($":{survivor.Id}:");
            survivor.Logs.Should().Contain(l => l.IsBellhop && l.EventId == 2080 && l.Message.Contains(id, StringComparison.Ordinal), "the recovering node logs the interruption");
        });

        if (!cluster.IsClustered)
        {
            record.NotRun(PauseStep, PauseExpected, $"{store} runs one node, as two nodes on one file are unsupported, so no other node can recover the job while the first is paused");
        }
        else
        {
            await record.StepAsync(PauseStep, PauseExpected, async observed =>
            {
                await cluster.StartNodeAsync("worker-3", ScenarioRoles.Worker);
                var id = await cluster.Client.CreateJobAsync("hold default paused-1");
                var paused = await cluster.RunOfAsync(id);
                NodeProcess recovering;
                ScenarioJob claimed;
                await paused.SuspendAsync();
                try
                {
                    recovering = await cluster.RunOfAsync(id, attempt: 2, _recoveryTimeout);
                    claimed = (await cluster.Client.GetJobAsync(id))!;
                }
                finally
                {
                    await paused.ResumeAsync();
                }

                observed.Add($"job {id} ran on {paused.Name}, which was paused; {recovering.Name} runs attempt {claimed.Attempt}, {claimed.State}; then it was resumed");
                var renewal = await paused.WaitForLogAsync(l => l.IsBellhop && l.EventId == 2028 && l.Message.Contains(id, StringComparison.Ordinal), "logs that its renewal was refused");
                await paused.ReleaseAsync("paused-1");
                var completion = await paused.WaitForLogAsync(l => l.IsBellhop && l.EventId == 2034 && l.Message.Contains(id, StringComparison.Ordinal), "logs that its result was refused");
                var afterStale = (await cluster.Client.GetJobAsync(id))!;
                observed.Add($"{paused.Name} resumed: {renewal.EventId} {renewal.Level}, released: {completion.EventId} {completion.Level}; the job reads {afterStale}");
                afterStale.State.Should().Be(JobState.Processing, "the stale run's result is refused");
                afterStale.Attempt.Should().Be(2);

                await recovering.ReleaseAsync("paused-1");
                var job = await cluster.Client.UntilFinishedAsync(id);
                var history = (await cluster.Client.ReadHistoryAsync(id))!;
                observed.Add($"{history.Describe()}; events {cluster.EventsOf(id)}");
                job.State.Should().Be(JobState.Succeeded);
                job.Attempt.Should().Be(2);
                history.Select(t => t.Reason).Should().Equal(
                    JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Interrupted, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
                history[1].Node.Should().Contain($":{paused.Id}:");
                history.Skip(2).Should().OnlyContain(t => t.Node.Contains($":{recovering.Id}:"), "the paused run changed nothing once it went on");
            });
        }

        await record.StepAsync(StopStep, StopExpected, async observed =>
        {
            string[] tags = ["load-1", "load-2", "load-3", "load-4", "load-5", "load-6"];
            var client = cluster.IsClustered ? cluster.Client : survivor;
            var ids = new List<string>();
            foreach (var tag in tags)
            {
                ids.Add(await client.CreateJobAsync($"hold default {tag}"));
            }

            var runs = new List<NodeProcess>();
            foreach (var id in ids)
            {
                runs.Add(await cluster.RunOfAsync(id));
            }

            var stopping = runs.GroupBy(r => r).MaxBy(g => g.Count())!.Key;
            var held = ids.Where((_, i) => runs[i] == stopping).ToList();
            var exitCode = await stopping.StopAsync();
            observed.Add($"{stopping.Name} held {held.Count} of {ids.Count} jobs and was stopped: exit code {exitCode}");
            exitCode.Should().Be(0);

            var taking = cluster.IsClustered
                ? cluster.Workers.Concat(cluster.Nodes.Where(n => n.Name == "worker-3")).Single(w => !w.HasExited)
                : await cluster.StartNodeAsync("node-after-stop", ScenarioRoles.Worker);
            foreach (var tag in tags)
            {
                await taking.ReleaseAsync(tag);
            }

            foreach (var id in held)
            {
                var job = await taking.UntilFinishedAsync(id, _recoveryTimeout);
                var history = (await taking.ReadHistoryAsync(id))!;
                observed.Add($"{id}: {history.Describe()}; runs {cluster.RunsOf(id)}");
                job.State.Should().Be(JobState.Succeeded);
                job.Attempt.Should().Be(1, "a run interrupted by the shutdown is not counted");
                history.Select(t => t.Reason).Should().Equal(
                    JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Shutdown, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
                history[2].From.Should().Be(JobState.Processing);
                history[2].To.Should().Be(JobState.Enqueued);
                history[2].Node.Should().Contain($":{stopping.Id}:", "the stopping node hands the job back itself");
                history[3].Node.Should().Contain($":{taking.Id}:");
                cluster.Runs().Where(r => r.Job == id && r.Node == taking.Name).Should().ContainSingle().Which.Attempt.Should().Be(1);
            }

            observed.Add($"{stopping.Name} logged {string.Join(" ", stopping.Logs.Where(l => l.IsBellhop && l.EventId is 1026 or 2037 or 2088).Select(l => l.EventId))}");
            stopping.Logs.Should().Contain(l => l.IsBellhop && l.EventId == 1026, "the node logs that it drains");
        });

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "SCN-102")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "LIV-101")]
    [Trait("Req", "INV-104")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "SCN-106")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "INV-111")]
    [Trait("Req", "REQ-133")]
    [Trait("Req", "REQ-170")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "INV-203")]
    [Trait("Req", "INV-207")]
    public async Task AWorkerKilledWithSeveralJobsAKeyALastAttemptOrAParent_LosesNoJob_RunsNoneTwiceAtOnce_AndRecoversEachAsItsItemSays(ScenarioStore store)
    {
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-node-kills");
        var record = cluster.Record;

        const string ManyStep = "Kill a worker running several jobs";
        const string ManyExpected = "SCN-102, REQ-132, LIV-101: every job the killed node ran is recovered as Interrupted once its lease ends and completes as attempt 2 on another node, none is lost, and no run of a job starts before the killed one ended";
        const string KeptExpected = "; INV-104: the jobs another node runs through the kill are never recovered";
        const string KeyStep = "Kill a worker holding a concurrency key";
        const string KeyExpected = "INV-108, SCN-106, REQ-156: the killed run holds its key (Max 1) until its lease is recovered, so a second job with the key waits Enqueued with no attempt counted; after the recovery one job at a time holds the key, and no two Processing spans of the two jobs overlap; INV-111: the waiting job, enqueued before the recovery enqueued the killed one again, takes the key first";
        const string LastStep = "Kill a worker at a job's last attempt";
        const string LastExpected = "REQ-133 (not REQ-132, whose guard is attempt < maxAttempts): a job killed at attempt 2 of 2 is dead-lettered with reason Interrupted by the node that recovers it once its lease ends, and never claimed again";
        const string ParentStep = "Kill a worker running a parent with a continuation";
        const string ParentExpected = "REQ-170, REQ-171: an OnSuccess continuation stays Awaiting through its parent's interrupted attempt, which is no outcome, is enqueued only by the recovered run's success, and runs once, after it";
        const string TriggerStep = "Kill the workers that trigger a recurring job";
        const string TriggerExpected = "INV-203, INV-207: no node holds a lease on the recurring trigger, as every worker triggers (docs/concepts.md, Misfire and Overlap); across this test's kills every 2 s instant of scenario-tick gets exactly one occurrence, none lost and none doubled";
        const string AlertsStep = "Kill the notification lease holder";
        const string AlertsExpected = "SCN-406: another alerts node takes the notification lease, and no alert is lost or repeated";

        // On SQLite one node runs every job, so none runs through the kill on another node.
        var manyExpectedReason = cluster.IsClustered ? ManyExpected + KeptExpected : ManyExpected;

        if (store == ScenarioStore.InMemory)
        {
            const string Why = "the in-memory store lives in the node's process: the jobs die with it, and no other process shares it";
            record.NotRun(ManyStep, manyExpectedReason, Why);
            record.NotRun(KeyStep, KeyExpected, Why);
            record.NotRun(LastStep, LastExpected, Why);
            record.NotRun(ParentStep, ParentExpected, Why);
            record.NotRun(TriggerStep, TriggerExpected, Why);
            record.NotRun(AlertsStep, AlertsExpected, Why);
            record.ShouldHaveRunAStep();
            return;
        }

        var workers = cluster.Workers.ToList();
        var client = cluster.Client;
        var kills = new List<DateTimeOffset>();

        // Kills the node and starts another worker in its place, on SQLite the same app again on the file, and returns
        // the store's time read just before the kill, while its runs still renewed their leases, and once they had
        // surely ended.
        async Task<(DateTimeOffset AliveAt, DateTimeOffset KilledBy)> KillAsync(NodeProcess victim, List<string> observed)
        {
            var aliveAt = await StoreNowAsync(cluster);
            await victim.KillAsync();
            var killedBy = await StoreNowAsync(cluster);
            kills.Add(killedBy);
            workers.Remove(victim);
            var replacement = await cluster.StartNodeAsync(cluster.IsClustered ? $"worker-{kills.Count + 2}" : $"node-{kills.Count + 1}", ScenarioRoles.Worker);
            workers.Add(replacement);
            if (!cluster.IsClustered)
            {
                client = replacement;
            }

            observed.Add($"{victim.Name} (pid {victim.Id}) was killed after {aliveAt:HH:mm:ss.fff} and by {killedBy:HH:mm:ss.fff} by the store's clock; {replacement.Name} (pid {replacement.Id}) started");
            return (aliveAt, killedBy);
        }

        async Task ReleaseAsync(string tag)
        {
            foreach (var worker in workers)
            {
                await worker.ReleaseAsync(tag);
            }
        }

        await record.StepAsync(ManyStep, manyExpectedReason, async observed =>
        {
            // The trigger step reads scenario-tick's instants around the kills, so the first kill comes after one.
            await Poll.UntilAsync(() => client.GetOccurrencesAsync("scenario-tick"), o => o.Count > 0, "scenario-tick has an occurrence");
            var tags = new List<string>();
            var ids = new List<string>();
            async Task HoldAsync()
            {
                var tag = $"many-{tags.Count + 1}";
                tags.Add(tag);
                ids.Add(await client.CreateJobAsync($"hold default {tag}"));
            }

            for (var i = 0; i < 6; i++)
            {
                await HoldAsync();
            }

            var runs = new List<NodeProcess>();
            foreach (var id in ids)
            {
                runs.Add(await cluster.RunOfAsync(id));
            }

            // One worker may claim all six: more are held until each worker runs one, so the worker that is not killed
            // runs some through the kill.
            while (cluster.IsClustered && runs.Distinct().Count() < workers.Count)
            {
                ids.Count.Should().BeLessThan(_maxHolds, "a worker that runs none of {0} held jobs claims the next", ids.Count);
                await HoldAsync();
                runs.Add(await cluster.RunOfAsync(ids[^1]));
            }

            var victim = runs.GroupBy(r => r).MaxBy(g => g.Count())!.Key;
            var killed = ids.Where((_, i) => runs[i] == victim).ToList();
            var kept = ids.Except(killed).ToList();
            observed.Add($"{ids.Count} held jobs ran on {string.Join(", ", runs.GroupBy(r => r).Select(g => $"{g.Key.Name} {g.Count()}"))}");
            if (!cluster.IsClustered)
            {
                observed.Add("INV-104 not run: one node runs every job, so none runs through the kill on another node");
            }

            killed.Should().HaveCountGreaterThanOrEqualTo(3, "six or more jobs held at once on at most two workers put three or more on one");
            if (cluster.IsClustered)
            {
                kept.Should().NotBeEmpty("each worker runs a held job, so the one not killed runs some through the kill");
            }

            var (aliveAt, killedBy) = await KillAsync(victim, observed);

            foreach (var id in killed)
            {
                (await cluster.RunOfAsync(id, attempt: 2, _recoveryTimeout)).Should().NotBeSameAs(victim);
            }

            foreach (var tag in tags)
            {
                await ReleaseAsync(tag);
            }

            foreach (var id in ids)
            {
                var job = await client.UntilFinishedAsync(id, _recoveryTimeout);
                var history = (await client.ReadHistoryAsync(id))!;
                observed.Add($"{id}: {history.Describe()}; runs {cluster.RunsOf(id)}; events {cluster.EventsOf(id)}");
                job.State.Should().Be(JobState.Succeeded);
                var appRuns = cluster.Runs().Where(r => r.Job == id).OrderBy(r => r.Attempt).ToList();
                if (kept.Contains(id))
                {
                    job.Attempt.Should().Be(1, "a job whose node kept renewing its lease is never recovered");
                    history.Select(t => t.Reason).Should().Equal(JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
                    appRuns.Should().ContainSingle();
                    continue;
                }

                job.Attempt.Should().Be(2, "the interrupted attempt stays counted");
                history.Select(t => t.Reason).Should().Equal(
                    JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Interrupted, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
                history[1].Node.Should().Contain($":{victim.Id}:");
                history[2].At.Should().BeOnOrAfter(history[1].At + ScenarioCluster.LeaseDuration, "the lease ended first by the store's clock");
                history[2].At.Should().BeOnOrAfter(aliveAt, "its holder renewed the lease until it was killed");
                history[2].Node.Should().NotContain($":{victim.Id}:", "a running node recovers it");
                history[3].At.Should().BeAfter(killedBy, "the second run starts only after the killed one ended");
                appRuns.Select(r => r.Attempt).Should().Equal([1, 2], "each attempt ran once");
                appRuns[0].Node.Should().Be(victim.Name);
                appRuns[1].Node.Should().NotBe(victim.Name);
            }

            var interrupted = cluster.Nodes.SelectMany(n => n.Logs).Where(l => l.IsBellhop && l.EventId == 2080).Select(l => l.State["JobId"]).Where(ids.Contains).ToList();
            interrupted.Should().BeEquivalentTo(killed, "each killed job's interruption is logged once, and no kept job's");
        });

        await record.StepAsync(KeyStep, KeyExpected, async observed =>
        {
            var first = await client.CreateJobAsync("hold-keyed kill key-1");
            var victim = await cluster.RunOfAsync(first);
            var second = await client.CreateJobAsync("hold-keyed kill key-2");
            await Task.Delay(_settle, AcceptanceRun.Ct);
            var waiting = (await client.GetJobAsync(second))!;
            observed.Add($"{first} holds held:kill on {victim.Name}; {second} created after it reads {waiting.State}, attempt {waiting.Attempt}, {_settle.TotalSeconds:0} s later");
            waiting.State.Should().Be(JobState.Enqueued, "the key is held by the first job's run");
            waiting.Attempt.Should().Be(0, "waiting for a key counts no attempt");
            var (_, killedBy) = await KillAsync(victim, observed);

            var next = await Poll.UntilAsync(
                () => Task.FromResult(cluster.Runs().FirstOrDefault(r => (r.Job == first && r.Attempt == 2) || (r.Job == second && r.Attempt == 1))),
                r => r.Job is not null,
                $"the recovered {first} or the waiting {second} runs",
                _recoveryTimeout);
            var (later, laterTag, laterAttempt) = next.Job == first ? (second, "key-2", 0) : (first, "key-1", 1);
            await Task.Delay(_settle, AcceptanceRun.Ct);
            var blocked = (await client.GetJobAsync(later))!;
            observed.Add($"{next.Job} took the key first, as attempt {next.Attempt} on {next.Node}; {later} reads {blocked.State}, attempt {blocked.Attempt}, {_settle.TotalSeconds:0} s later");
            next.Job.Should().Be(second, "the recovery enqueues the killed job again after the waiting one was enqueued");
            blocked.State.Should().Be(JobState.Enqueued, "one job at a time holds the key");
            blocked.Attempt.Should().Be(laterAttempt);
            cluster.Runs().Should().NotContain(r => r.Job == later && r.Attempt > laterAttempt);

            await ReleaseAsync(next.Tag);
            await cluster.RunOfAsync(later, laterAttempt + 1, _recoveryTimeout);
            await ReleaseAsync(laterTag);
            var firstJob = await client.UntilFinishedAsync(first);
            var secondJob = await client.UntilFinishedAsync(second);
            var firstHistory = (await client.ReadHistoryAsync(first))!;
            var secondHistory = (await client.ReadHistoryAsync(second))!;
            observed.Add($"{first}: {firstHistory.Describe()}; runs {cluster.RunsOf(first)}");
            observed.Add($"{second}: {secondHistory.Describe()}; runs {cluster.RunsOf(second)}");
            firstJob.State.Should().Be(JobState.Succeeded);
            firstJob.Attempt.Should().Be(2);
            secondJob.State.Should().Be(JobState.Succeeded);
            secondJob.Attempt.Should().Be(1);
            firstHistory.Select(t => t.Reason).Should().Equal(
                JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Interrupted, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
            secondHistory.Select(t => t.Reason).Should().Equal(JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
            secondHistory[1].At.Should().BeOnOrAfter(firstHistory[2].At, "the killed run held the key until its lease was recovered");
            firstHistory[3].At.Should().BeAfter(killedBy);
            foreach (var a in ProcessingSpans(firstHistory))
            {
                foreach (var b in ProcessingSpans(secondHistory))
                {
                    (a.To <= b.From || b.To <= a.From).Should().BeTrue("no two jobs hold the key at once: {0} processed {1:O} to {2:O}, {3} {4:O} to {5:O}", first, a.From, a.To, second, b.From, b.To);
                }
            }
        });

        await record.StepAsync(LastStep, LastExpected, async observed =>
        {
            var id = await client.CreateJobAsync("hold-last-attempt last-1");
            var victim = await cluster.RunOfAsync(id, attempt: 2);
            var (_, killedBy) = await KillAsync(victim, observed);

            var job = await client.UntilFinishedAsync(id, _recoveryTimeout);
            await Task.Delay(_settle, AcceptanceRun.Ct);
            var history = (await client.ReadHistoryAsync(id))!;
            var deadLettered = cluster.Nodes.SelectMany(n => n.Logs.Where(l => l.IsBellhop && l.EventId == 2071 && l.State.GetValueOrDefault("JobId") == id).Select(l => (n.Name, Line: l))).ToList();
            observed.Add($"{history.Describe()}; runs {cluster.RunsOf(id)}; events {cluster.EventsOf(id)}; 2071 by {string.Join(", ", deadLettered.Select(d => $"{d.Name}: {d.Line.Message}"))}");
            job.State.Should().Be(JobState.DeadLettered);
            job.Attempt.Should().Be(2);
            var last = history[^1];
            last.From.Should().Be(JobState.Processing);
            last.To.Should().Be(JobState.DeadLettered);
            last.Reason.Should().Be(JobTransitionReason.Interrupted);
            last.Node.Should().NotContain($":{victim.Id}:", "a running node recovers it");
            last.At.Should().BeAfter(killedBy);
            var lastClaim = history.Last(t => t.Reason == JobTransitionReason.Claimed);
            lastClaim.Node.Should().Contain($":{victim.Id}:");
            last.At.Should().BeOnOrAfter(lastClaim.At + ScenarioCluster.LeaseDuration, "the lease ended first by the store's clock");
            history.Count(t => t.Reason == JobTransitionReason.Claimed).Should().Be(2, "a dead-lettered job is never claimed again");
            cluster.Runs().Where(r => r.Job == id).Select(r => r.Attempt).Order().Should().Equal(1, 2);
            deadLettered.Should().ContainSingle("the recovering node alone logs the dead-lettering").Which.Name.Should().NotBe(victim.Name);
        });

        await record.StepAsync(ParentStep, ParentExpected, async observed =>
        {
            var parent = await client.CreateJobAsync("hold default parent-1");
            var continuation = await client.CreateJobAsync($"continue {parent} OnSuccess child-1");
            var victim = await cluster.RunOfAsync(parent);
            await KillAsync(victim, observed);

            await cluster.RunOfAsync(parent, attempt: 2, _recoveryTimeout);
            var awaiting = (await client.GetJobAsync(continuation))!;
            observed.Add($"while the recovered {parent} runs, {continuation} reads {awaiting.State}");
            awaiting.State.Should().Be(JobState.Awaiting, "an interrupted attempt is no outcome of the parent");
            await ReleaseAsync("parent-1");

            var child = await client.UntilFinishedAsync(continuation, _recoveryTimeout);
            var parentJob = await client.UntilFinishedAsync(parent);
            await Task.Delay(_settle, AcceptanceRun.Ct);
            var parentHistory = (await client.ReadHistoryAsync(parent))!;
            var childHistory = (await client.ReadHistoryAsync(continuation))!;
            observed.Add($"{parent}: {parentHistory.Describe()}; runs {cluster.RunsOf(parent)}");
            observed.Add($"{continuation}: {childHistory.Describe()}; runs {cluster.RunsOf(continuation)}");
            parentJob.State.Should().Be(JobState.Succeeded);
            parentJob.Attempt.Should().Be(2);
            parentHistory.Select(t => t.Reason).Should().Equal(
                JobTransitionReason.Created, JobTransitionReason.Claimed, JobTransitionReason.Interrupted, JobTransitionReason.Claimed, JobTransitionReason.Succeeded);
            child.State.Should().Be(JobState.Succeeded);
            child.Attempt.Should().Be(1);
            childHistory.Select(t => t.To).Should().Equal(JobState.Awaiting, JobState.Enqueued, JobState.Processing, JobState.Succeeded);
            childHistory[1].At.Should().BeOnOrAfter(parentHistory[^1].At, "the recovered run's success enqueues it");
            cluster.Runs().Where(r => r.Job == continuation).Should().ContainSingle("the continuation runs once");
        });

        await record.StepAsync(TriggerStep, TriggerExpected, async observed =>
        {
            // The runs are read first: a tick runs only once its occurrence is stored, so each one read has its occurrence.
            var ticks = cluster.Runs().Where(r => r.Tag == "tick").ToList();
            var occurrences = await client.GetOccurrencesAsync("scenario-tick");
            var instants = occurrences.Select(o => o.ScheduledFor).ToList();
            var gaps = instants.Zip(instants.Skip(1), (a, b) => b - a).ToList();
            var jobs = occurrences.Where(o => o.JobId is not null).Select(o => o.JobId!).ToList();
            observed.Add($"{occurrences.Count} occurrences from {instants[0]:HH:mm:ss.fff} to {instants[^1]:HH:mm:ss.fff}, {occurrences.Count(o => o.JobId is null)} without a job (skipped as an overlap); kills by {string.Join(", ", kills.Select(k => k.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)))}; gaps {string.Join(" ", gaps.Distinct().Select(g => $"{g.TotalSeconds:0.###} s"))}");
            observed.Add($"{ticks.Count} tick runs of {ticks.Select(t => t.Job).Distinct().Count()} jobs, {ticks.Count(t => t.Attempt > 1)} of them a later attempt");
            instants.Should().OnlyHaveUniqueItems("each due instant gets one occurrence");
            jobs.Should().OnlyHaveUniqueItems("each occurrence gets its own job");
            ticks.Should().OnlyContain(t => jobs.Contains(t.Job), "every tick that runs is an occurrence's job");
            ticks.GroupBy(t => (t.Job, t.Attempt)).Should().OnlyContain(g => g.Count() == 1, "no attempt of an occurrence's job runs twice");
            gaps.Should().OnlyContain(g => g == TimeSpan.FromSeconds(2), "no instant is lost");
            instants[0].Should().BeBefore(kills[0]);
            instants[^1].Should().BeAfter(kills[^1]);
        });

        record.NotRun(AlertsStep, AlertsExpected, "the scenario alerts test moves the notification lease (AlertsTests, Move the notification lease mid-run): on SQLite by killing its holder, on the clustered stores by pausing it past the lease, and checks no alert is lost or repeated; a kill here needs that test's rules, channels and receiver, so it is left there");

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }

    // The spans a job was Processing in, by the store's clock: from each claim to the transition that ended it.
    private static IEnumerable<(DateTimeOffset From, DateTimeOffset To)> ProcessingSpans(IReadOnlyList<TransitionRow> history) =>
        history.Select((t, i) => (t, i))
            .Where(x => x.t.To == JobState.Processing)
            .Select(x => (x.t.At, x.i + 1 < history.Count ? history[x.i + 1].At : DateTimeOffset.MaxValue));

    // SQLite's clock is its node's, which is this machine's, and its node may be the one killed; the other stores' clock
    // is read through the client node.
    private static async Task<DateTimeOffset> StoreNowAsync(ScenarioCluster cluster) =>
        cluster.IsClustered ? (await cluster.Client.ReadClocksAsync()).Store : DateTimeOffset.UtcNow;
}
