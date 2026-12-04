using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.M2;

/// <summary>
/// The M2 run's deliberate failures of a worker node, per store: killed mid-job, paused past its lease while its handler
/// runs, and stopped gracefully under load. Each job is a Hold, which runs until the test releases it on the node that
/// runs it and ignores its token, so every run lasts as long as the step needs.
/// </summary>
public sealed class NodeFailureTests(DemoApps apps)
{
    // Bellhop's ShutdownTimeout is cut to keep a graceful stop short.
    private const string Settings = """{ "Bellhop": { "ShutdownTimeout": "00:00:02" } }""";

    // A recovery waits for the lease to end, on a machine that may be loaded.
    private static readonly TimeSpan RecoveryTimeout = TimeSpan.FromSeconds(90);

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(M2Stores.Selected), MemberType = typeof(M2Stores))]
    [Trait("Req", "SCN-102")]
    [Trait("Req", "REQ-132")]
    [Trait("Req", "SCN-117")]
    [Trait("Req", "INV-128")]
    [Trait("Req", "SCN-115")]
    [Trait("Req", "REQ-139")]
    [Trait("Req", "REQ-140")]
    public async Task AWorkerKilledPausedOrStopped_HandsItsJobsToAnotherNode_AndAStaleRunWritesNothing(M2Store store)
    {
        await using var cluster = await M2Cluster.StartAsync(apps, store, "m2-node-failures", Settings);
        var record = cluster.Record;

        const string KillStep = "Kill a worker mid-job";
        const string KillExpected = "SCN-102, REQ-132: once the lease ends by the store's clock, another node returns the job to Enqueued as Interrupted with the attempt counted, claims it as attempt 2 and completes it";
        const string PauseStep = "Pause a worker past its lease";
        const string PauseExpected = "SCN-117, INV-128: the job recovered and claimed elsewhere cannot be renewed or completed by the paused run once it goes on; only the new run's result counts";
        const string StopStep = "Stop a worker gracefully under load";
        const string StopExpected = "SCN-115, REQ-139, REQ-140: after ShutdownTimeout the stopping node hands its unfinished jobs back (Shutdown, attempt not counted), and another node runs them as attempt 1";

        if (store == M2Store.InMemory)
        {
            const string Why = "the in-memory store lives in the node's process: the jobs die with it, and no other process shares it";
            record.NotRun(KillStep, KillExpected, Why);
            record.NotRun(PauseStep, PauseExpected, Why);
            record.NotRun(StopStep, StopExpected, Why);
            record.ShouldHavePassedEveryStep();
            return;
        }

        // On SQLite the one node is also the client, so the node that replaces it takes its place.
        var survivor = cluster.Client;
        await record.StepAsync(KillStep, KillExpected, async observed =>
        {
            var id = await cluster.Client.CreateJobAsync("hold default killed-1");
            var first = await RunOfAsync(cluster, id, attempt: 1);
            var killed = Node(cluster, first);
            await killed.KillAsync();
            observed.Add($"job {id} ran on {killed.Name} (pid {killed.Id}), which was killed");

            if (!cluster.IsClustered)
            {
                // One node at a time on SQLite: the same app is started again on the file.
                survivor = await cluster.StartNodeAsync("node-restarted", M2Roles.Worker);
            }
            else
            {
                survivor = cluster.Workers.Single(w => w != killed);
            }

            var second = await RunOfAsync(cluster, id, attempt: 2, RecoveryTimeout);
            second.Should().Be(survivor.Name);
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
            interrupted.At.Should().BeOnOrAfter(history[1].At + M2Cluster.LeaseDuration, "the lease, which only grows from the claim, ended first by the store's clock");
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
                await cluster.StartNodeAsync("worker-3", M2Roles.Worker);
                var id = await cluster.Client.CreateJobAsync("hold default paused-1");
                var paused = Node(cluster, await RunOfAsync(cluster, id, attempt: 1));
                await paused.SuspendAsync();
                var recovering = Node(cluster, await RunOfAsync(cluster, id, attempt: 2, RecoveryTimeout));
                var claimed = (await cluster.Client.GetJobAsync(id))!;
                observed.Add($"job {id} ran on {paused.Name}, which was paused; {recovering.Name} runs attempt {claimed.Attempt}, {claimed.State}");

                await paused.ResumeAsync();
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

            var runs = new List<string>();
            foreach (var id in ids)
            {
                runs.Add(await RunOfAsync(cluster, id, attempt: 1));
            }

            var stopping = Node(cluster, runs.GroupBy(r => r).MaxBy(g => g.Count())!.Key);
            var held = ids.Where((_, i) => runs[i] == stopping.Name).ToList();
            var exitCode = await stopping.StopAsync();
            observed.Add($"{stopping.Name} held {held.Count} of {ids.Count} jobs and was stopped: exit code {exitCode}");
            exitCode.Should().Be(0);

            var taking = cluster.IsClustered
                ? cluster.Workers.Concat(cluster.Nodes.Where(n => n.Name == "worker-3")).Single(w => !w.HasExited)
                : await cluster.StartNodeAsync("node-after-stop", M2Roles.Worker);
            foreach (var tag in tags)
            {
                await taking.ReleaseAsync(tag);
            }

            foreach (var id in held)
            {
                var job = await taking.UntilFinishedAsync(id, RecoveryTimeout);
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
    }

    // The node that logged the job's run with that attempt, once one has.
    private static async Task<string> RunOfAsync(M2Cluster cluster, string job, int attempt, TimeSpan? timeout = null) =>
        (await Poll.UntilAsync(
            () => Task.FromResult(cluster.Runs().FirstOrDefault(r => r.Job == job && r.Attempt == attempt)),
            r => r.Node is not null,
            $"a node runs attempt {attempt} of job {job}",
            timeout)).Node;

    private static NodeProcess Node(M2Cluster cluster, string name) => cluster.Nodes.Single(n => n.Name == name);
}
