using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The scenario run's happy path, per store: tags and correlation ids, captured logs and progress, and, where the store runs
/// several nodes, a second application in a namespace of its own on the same store.
/// </summary>
public sealed class JobDataTests(DemoApps apps)
{
    // A queue only the billing node serves.
    private const string _billingQueue = "only-billing";

    // Long enough for several of a node's claim passes, to see that a job is left waiting.
    private static readonly TimeSpan _settle = TimeSpan.FromSeconds(5);

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "REQ-167")]
    [Trait("Req", "REQ-168")]
    [Trait("Req", "INV-127")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "INV-125")]
    public async Task TagsCorrelationLogsProgressAndNamespaces_AreKeptWithTheJobs(ScenarioStore store)
    {
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-job-data");
        var record = cluster.Record;

        await record.StepAsync("Tags and correlation ids", "REQ-167, REQ-168, INV-127: tags of the type, the call and the handler kept and indexed; the caller's trace id is the correlation id of the job, its child and its continuation", async observed =>
        {
            var created = (await cluster.Client.AskForAsync("enqueue-tagged t1", "created ")).Split(' ');
            var (id, traceId) = (created[0], created[1]);
            var continuation = await cluster.Client.CreateJobAsync($"continue {id} OnSuccess t1-continuation");
            var job = await cluster.Client.UntilFinishedAsync(id);
            var child = (await cluster.WaitForLogAsync(
                l => l.EventId == ScenarioNode.ChildEnqueuedEvent && l.Category == "AcceptanceScenarios.TaggedHandler" && l.State.GetValueOrDefault("JobId") == id,
                $"the handler of {id} logged its child")).Line.State["ChildId"];
            var childJob = await cluster.Client.UntilFinishedAsync(child);
            var continued = await cluster.Client.UntilFinishedAsync(continuation);
            observed.Add($"job {id} {job.State}, tags [{string.Join(", ", job.Tags)}], correlation {job.CorrelationId} (caller's trace {traceId})");
            observed.Add($"child {child} correlation {childJob.CorrelationId}; continuation {continuation} correlation {continued.CorrelationId}");
            job.State.Should().Be(JobState.Succeeded);
            job.Tags.Should().BeEquivalentTo(["scenario", "order:t1", "handled:yes"]);
            foreach (var tag in job.Tags)
            {
                var found = await cluster.Reader.QueryTaggedAsync(tag);
                observed.Add($"{tag}: {found.Count} found on {cluster.Reader.Name}");
                found.Should().Contain(id, "the index finds the job by its tag {0}", tag);
            }

            job.CorrelationId.Should().Be(traceId, "with no accessor or header configured, the correlation id comes from the current Activity");
            childJob.CorrelationId.Should().Be(traceId, "a job enqueued from a handler carries its parent's correlation id");
            continued.CorrelationId.Should().Be(traceId, "a continuation carries its parent's correlation id");
        });

        await record.StepAsync("Captured logs and progress", "REQ-165, REQ-166: the handler's lines at Information and above stored with level, category and attempt; its latest progress stored", async observed =>
        {
            var id = await cluster.Client.CreateJobAsync("enqueue-reporter p1");
            var job = await cluster.Client.UntilFinishedAsync(id);
            var log = (await cluster.Reader.GetLogAsync(id))!;
            observed.Add($"job {id} {job.State}, progress {job.ProgressFraction} \"{job.ProgressMessage}\"; log truncated {log.Truncated}: {string.Join(" / ", log.Lines.Select(l => $"{l.Level} {l.Category} a{l.Attempt}: {l.Message}"))}");
            job.State.Should().Be(JobState.Succeeded);
            log.Truncated.Should().BeFalse();
            log.Lines.Should().ContainEquivalentOf(new ScenarioCapturedLine("Information", "AcceptanceScenarios.ReporterHandler", "Reporting progress for p1.", 1), "ctx.Logger's category is the handler type's full name");
            log.Lines.Should().ContainEquivalentOf(new ScenarioCapturedLine("Warning", "AcceptanceScenarios.ReporterHandler", "Halfway through p1.", 1), "an injected logger's lines are captured too");
            log.Lines.Should().Contain(l => l.Message.StartsWith($"Running job {id}", StringComparison.Ordinal));
            log.Lines.Should().NotContain(l => l.Message.Contains("below the capture level", StringComparison.Ordinal), "a Debug line is below the capture level");
            job.ProgressFraction.Should().Be(1.0);
            job.ProgressMessage.Should().Be("done");
        });

        const string NamespacesStep = "Namespaces";
        const string NamespacesExpected = "INV-125: a worker of another namespace on the same store neither sees nor claims this namespace's jobs, even one in a queue only it serves, which it claims its own jobs from; a unique key is held once per namespace";
        if (!cluster.IsClustered)
        {
            record.NotRun(NamespacesStep, NamespacesExpected, $"{store} runs one node, so no second application shares the store");
        }
        else
        {
            await record.StepAsync(NamespacesStep, NamespacesExpected, async observed =>
            {
                var billing = await cluster.StartNodeAsync(
                    "billing", ScenarioRoles.Worker, "--Bellhop:Namespace=billing", "--Scenario:Recurring=false", "--Bellhop:Worker:Queues:0=default", $"--Bellhop:Worker:Queues:1={_billingQueue}");
                var ours = await cluster.Client.CreateJobAsync("enqueue namespace-default");
                var theirs = await billing.CreateJobAsync("enqueue namespace-billing");
                (await cluster.Client.UntilFinishedAsync(ours)).State.Should().Be(JobState.Succeeded);
                (await billing.UntilFinishedAsync(theirs)).State.Should().Be(JobState.Succeeded);
                var crossOurs = await billing.GetJobAsync(ours);
                var crossTheirs = await cluster.Client.GetJobAsync(theirs);
                observed.Add($"default job {ours} run by {cluster.RunsOf(ours)}; billing job {theirs} run by {cluster.RunsOf(theirs)}; billing reads {ours}: {crossOurs?.ToString() ?? "null"}; default reads {theirs}: {crossTheirs?.ToString() ?? "null"}");
                cluster.Runs().Where(r => r.Job == ours).Should().OnlyContain(r => r.Node != billing.Name);
                cluster.Runs().Where(r => r.Job == theirs).Should().OnlyContain(r => r.Node == billing.Name);
                crossOurs.Should().BeNull("another namespace answers this namespace's job id as one never created");
                crossTheirs.Should().BeNull();

                // Only billing serves the queue, so no worker of this namespace races it to the job waiting there.
                var waiting = await cluster.Client.CreateJobAsync($"hold {_billingQueue} namespace-waiting");
                var billingOwn = await billing.CreateJobAsync($"schedule-to {_billingQueue} 1 namespace-billing-queue");
                (await billing.UntilFinishedAsync(billingOwn)).State.Should().Be(JobState.Succeeded, "billing claims its own jobs from the queue");
                await Task.Delay(_settle, AcceptanceRun.Ct);
                var stillWaiting = (await cluster.Client.GetJobAsync(waiting))!;
                observed.Add($"default job {waiting} in {_billingQueue} reads {stillWaiting.State}, attempt {stillWaiting.Attempt}, {_settle.TotalSeconds:0} s after billing ran its own {billingOwn} there ({cluster.RunsOf(billingOwn)}); runs of it: {cluster.RunsOf(waiting)}");
                stillWaiting.State.Should().Be(JobState.Enqueued, "a worker of another namespace never claims this namespace's job");
                stillWaiting.Attempt.Should().Be(0);
                cluster.Runs().Should().NotContain(r => r.Job == waiting);

                var ourKey = (await cluster.Client.AskForAsync("enqueue-unique shared-key 60 ns-default", "created ")).Split(' ');
                var theirKey = (await billing.AskForAsync("enqueue-unique shared-key 60 ns-billing", "created ")).Split(' ');
                observed.Add($"unique key shared-key: default {string.Join(" ", ourKey)}, billing {string.Join(" ", theirKey)}");
                ourKey[1].Should().Be("new");
                theirKey[1].Should().Be("new", "a key is held once per namespace");
            });
        }

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }
}
