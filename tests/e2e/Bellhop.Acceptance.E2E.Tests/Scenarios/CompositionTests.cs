using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The scenario run's happy path, per store: continuations and chains, batches, and bulk enqueue with results read and waited
/// for on another node than the one that created the jobs.
/// </summary>
public sealed class CompositionTests(DemoApps apps)
{
    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "REQ-170")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "SCN-114")]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-155")]
    public async Task ContinuationsChainsBatchesAndBulkResults_RunToTheirOutcomes(ScenarioStore store)
    {
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-composition");
        var record = cluster.Record;

        await record.StepAsync("Continuations", "REQ-170, REQ-171, REQ-174: stored Awaiting; on the parent's success OnSuccess runs, OnFailure is cancelled (ConditionNotMet)", async observed =>
        {
            // A parent scheduled a few seconds ahead, so its continuations are read while they still await it.
            var parent = await cluster.Client.CreateJobAsync("schedule-in 3 parent");
            var onSuccess = await cluster.Client.CreateJobAsync($"continue {parent} OnSuccess on-success");
            var onFailure = await cluster.Client.CreateJobAsync($"continue {parent} OnFailure on-failure");
            var awaiting = (await cluster.Client.GetJobAsync(onSuccess))!;
            observed.Add($"parent {parent}; OnSuccess {onSuccess} read {awaiting.State} (parent {awaiting.ParentId}, {awaiting.ContinuationCondition}); OnFailure {onFailure}");
            awaiting.State.Should().Be(JobState.Awaiting);
            awaiting.ParentId.Should().Be(parent);
            awaiting.ContinuationCondition.Should().Be(nameof(ContinuationCondition.OnSuccess));

            (await cluster.Client.UntilFinishedAsync(parent)).State.Should().Be(JobState.Succeeded);
            var ran = await cluster.Client.UntilFinishedAsync(onSuccess);
            var cancelled = await cluster.Client.UntilFinishedAsync(onFailure);
            var ranHistory = (await cluster.Client.ReadHistoryAsync(onSuccess))!;
            var cancelledHistory = (await cluster.Client.ReadHistoryAsync(onFailure))!;
            observed.Add($"OnSuccess: {ranHistory.Describe()}; events {cluster.EventsOf(onSuccess)}");
            observed.Add($"OnFailure: {cancelledHistory.Describe()}; events {cluster.EventsOf(onFailure)}");
            ran.State.Should().Be(JobState.Succeeded);
            ranHistory.Select(t => t.To).Should().StartWith([JobState.Awaiting, JobState.Enqueued]);
            cancelled.State.Should().Be(JobState.Cancelled);
            cancelledHistory.Should().HaveCount(2);
            cancelledHistory[^1].Reason.Should().Be(JobTransitionReason.ConditionNotMet);
            cluster.Runs().Should().NotContain(r => r.Job == onFailure);
        });

        await record.StepAsync("Chain", "REQ-176: the first step Enqueued, each later one an OnSuccess continuation of the one before, run in order", async observed =>
        {
            var steps = await cluster.Client.CreateJobsAsync("chain chain-1 chain-2 chain-3");
            steps.Should().HaveCount(3);
            var histories = new List<IReadOnlyList<TransitionRow>>();
            foreach (var step in steps)
            {
                (await cluster.Client.UntilFinishedAsync(step)).State.Should().Be(JobState.Succeeded, "chain step {0} runs", step);
                histories.Add((await cluster.Client.ReadHistoryAsync(step))!);
                observed.Add($"{step}: {histories[^1].Describe()}");
            }

            histories[0][0].To.Should().Be(JobState.Enqueued);
            for (var i = 1; i < steps.Count; i++)
            {
                (await cluster.Client.GetJobAsync(steps[i]))!.ParentId.Should().Be(steps[i - 1]);
                histories[i][0].To.Should().Be(JobState.Awaiting);
                histories[i].First(t => t.To == JobState.Processing).At.Should().BeOnOrAfter(
                    histories[i - 1].Single(t => t.To == JobState.Succeeded).At, "step {0} runs once the step before it has succeeded", i + 1);
            }
        });

        await record.StepAsync("Batch", "REQ-177, REQ-179, SCN-114: batch and members stored together; Succeeded once all succeed; OnBatchSucceeded enqueued once", async observed =>
        {
            var answer = (await cluster.Client.AskForAsync("batch scenario-batch 3", "batch ")).Split(' ');
            var (batch, continuation, members) = (answer[0], answer[1], answer[2..]);
            members.Should().HaveCount(3);
            foreach (var member in members)
            {
                var job = await cluster.Client.UntilFinishedAsync(member);
                job.State.Should().Be(JobState.Succeeded);
                job.BatchId.Should().Be(batch);
            }

            var state = await Poll.UntilAsync(() => cluster.Client.AskForAsync($"batch-get {batch}", "batch "), s => s != nameof(BatchState.Open), $"batch {batch} has left Open");
            var done = await cluster.Client.UntilFinishedAsync(continuation);
            var history = (await cluster.Client.ReadHistoryAsync(continuation))!;
            observed.Add($"batch {batch} {state}, members {string.Join(" ", members)}; continuation {continuation}: {history.Describe()}");
            observed.Add($"events: batch 2230/2231 by {Logged(cluster, batch, 2230, 2231)}; continuation {cluster.EventsOf(continuation)}");
            state.Should().Be(nameof(BatchState.Succeeded));
            done.State.Should().Be(JobState.Succeeded);
            history[0].To.Should().Be(JobState.Awaiting);
            history.Count(t => t.To == JobState.Enqueued).Should().Be(1, "the continuation is enqueued exactly once");
            cluster.Runs().Count(r => r.Job == continuation).Should().Be(1);
        });

        await record.StepAsync("Bulk enqueue and results", "INV-102, REQ-128, REQ-155: all of a bulk call stored or none; waited for and its results read on another node", async observed =>
        {
            var squares = await cluster.Client.CreateJobsAsync("bulk-square squares 2 3 4");
            observed.Add($"bulk of 3 on {cluster.Client.Name}: {string.Join(" ", squares)}; tagged bulk:squares {await cluster.Client.CountTaggedAsync("bulk:squares")}");
            squares.Should().HaveCount(3);
            (await cluster.Client.CountTaggedAsync("bulk:squares")).Should().Be(3);

            var results = new List<string>();
            foreach (var (id, value) in squares.Zip([2, 3, 4]))
            {
                var waited = await cluster.Reader.WaitForCompletionAsync(id, TimeSpan.FromSeconds(60));
                var result = await cluster.Reader.AskForAsync($"result-square {id}", "result ");
                results.Add($"{id} {waited?.State} = {result}");
                waited!.State.Should().Be(JobState.Succeeded, "the wait returns once the job has succeeded");
                result.Should().Be((value * value).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            observed.Add($"waited and read on {cluster.Reader.Name}: {string.Join(", ", results)}");

            var refused = await cluster.Client.AskAsync("bulk-oversized none 3 2097152");
            var stored = await cluster.Client.CountTaggedAsync("bulk:none");
            observed.Add($"bulk of 3 whose last payload is 2 MB: {refused}; tagged bulk:none {stored}");
            refused.Should().Be("error Bellhop.Serialization.JobPayloadTooLargeException");
            stored.Should().Be(0, "a bulk call one of whose jobs is refused stores none of them");
        });

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }

    // The nodes that logged one of the events about the batch.
    private static string Logged(ScenarioCluster cluster, string batch, params int[] eventIds) => string.Join(
        ", ",
        cluster.Logged(eventIds)
            .Where(l => l.Line.State.GetValueOrDefault("BatchId") == batch)
            .Select(l => $"{l.Node} {l.Line.EventId} {l.Line.State.GetValueOrDefault("State")}"));
}
