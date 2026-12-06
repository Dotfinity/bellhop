using System.Text.Json;
using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The scenario run's happy path at the edges of the system, per store: HTTP jobs to a loopback server on the allowlist and to
/// a host off it, a job enqueued in the application's own transaction, and payloads over the store's hard limit.
/// </summary>
public sealed class BoundaryTests(DemoApps apps)
{
    private const string _tooLarge = "error Bellhop.Serialization.JobPayloadTooLargeException";

    // Over every store's hard limit, 1 MB, and over Redis's alone, 256 KB, but under the others'.
    private const int _twoMegabytes = 2 * 1024 * 1024;
    private const int _threeHundredKilobytes = 300 * 1024;

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "REQ-420")]
    [Trait("Req", "REQ-421")]
    [Trait("Req", "INV-401")]
    [Trait("Req", "REQ-434")]
    [Trait("Req", "SCN-401")]
    [Trait("Req", "SCN-113")]
    [Trait("Req", "INV-101")]
    [Trait("Req", "REQ-153")]
    [Trait("Req", "SCN-116")]
    [Trait("Req", "REQ-513")]
    public async Task HttpJobsTransactionsAndOversizedPayloads_AreSentRefusedAndRejectedAsTheStoreAllows(ScenarioStore store)
    {
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-boundaries");
        await using var server = LoopbackHttpServer.Start();
        var record = cluster.Record;

        await record.StepAsync("HTTP job", "REQ-420, REQ-421: the request sent once, through the Bellhop client, to an allowed host; the job Succeeded with the response as its result", async observed =>
        {
            var url = new Uri(server.Address, "hooks/order");
            var id = await cluster.Client.CreateJobAsync($"enqueue-http {url} http-1");
            var job = await cluster.Client.UntilFinishedAsync(id);
            var result = await cluster.Reader.AskForAsync($"result-http {id}", "result ");
            observed.Add($"job {id} to {url}: {job.State}, attempt {job.Attempt}; result {result}; the server received {string.Join(", ", server.Received)}; events {cluster.EventsOf(id)}");
            job.State.Should().Be(JobState.Succeeded);
            using var response = JsonDocument.Parse(result);
            response.RootElement.GetProperty("StatusCode").GetInt32().Should().Be(200);
            response.RootElement.GetProperty("Body").GetString().Should().Be(LoopbackHttpServer.Body);
            server.Received.Should().ContainSingle().Which.Should().Be(new ReceivedRequest("POST", "/hooks/order", """{"tag":"http-1"}"""));
        });

        await record.StepAsync("HTTP job off the allowlist", "SCN-401, INV-401, REQ-434: a job to 169.254.169.254 is dead-lettered at once, unsent, naming the DestinationAllowlist rule", async observed =>
        {
            var id = await cluster.Client.CreateJobAsync("enqueue-http http://169.254.169.254/latest http-refused");
            var job = await cluster.Client.UntilFinishedAsync(id);
            var refused = await cluster.WaitForEventAsync(2240, $"a worker refused the request of {id}", l => l.State.GetValueOrDefault("JobId") == id);
            observed.Add($"job {id}: {job.State}, attempt {job.Attempt}; {refused.Node} logged 2240: {refused.Line.Message}; events {cluster.EventsOf(id)}");
            job.State.Should().Be(JobState.DeadLettered);
            job.Attempt.Should().Be(1, "a refused request is dead-lettered at its first attempt, not retried");
            refused.Line.State["Rule"].Should().Be("DestinationAllowlist");
            refused.Line.State["Host"].Should().Be("169.254.169.254");
        });

        var transactional = store is ScenarioStore.Postgres or ScenarioStore.SqlServer or ScenarioStore.Sqlite;
        await record.StepAsync(
            "Transactional enqueue",
            transactional
                ? "SCN-113, INV-101: a job enqueued in the application's transaction that rolls back is never stored or run"
                : "REQ-153: a transaction is refused with an error naming the capability and the store, and nothing is stored",
            async observed =>
            {
                var answer = await cluster.Client.AskAsync("enqueue-rolled-back rolled-back");
                observed.Add($"{cluster.Client.Name} answered: {answer}");
                if (transactional)
                {
                    answer.Should().StartWith("created ");
                    var id = answer["created ".Length..];
                    // Read before the run creates another job: SQLite may give a rolled-back job's id to the next job created.
                    var read = await cluster.Reader.GetJobAsync(id);
                    observed.Add($"{cluster.Reader.Name} reads {id}: {read?.ToString() ?? "null"}");
                    (read is null || read.Name != "scenario-step").Should().BeTrue("a rolled-back transaction leaves no job; only a recurring occurrence may have taken its id since");
                }
                else
                {
                    answer.Should().Be("refused System.NotSupportedException capability=True store=True");
                }

                // A job created after it, which the workers run: by then they would have claimed the rolled-back one too.
                var after = await cluster.Client.CreateJobAsync("enqueue after-the-transaction");
                (await cluster.Client.UntilFinishedAsync(after)).State.Should().Be(JobState.Succeeded);
                observed.Add($"job {after}, enqueued after it, ran: {cluster.RunsOf(after)}");
                cluster.Runs().Should().NotContain(r => r.Tag == "rolled-back", "no worker ever runs the job of a rolled-back or refused transaction");
            });

        await record.StepAsync(
            "Oversized payload",
            store == ScenarioStore.Redis
                ? "SCN-116, REQ-513: payloads over Redis's hard limit of 256 KB, 300 KB and 2 MB, are rejected and nothing is stored"
                : "SCN-116: a 2 MB payload, over the hard limit of 1 MB, is rejected and nothing is stored; a 300 KB one is stored and run",
            async observed =>
            {
                var twoMegabytes = await cluster.Client.AskAsync($"enqueue-sized {_twoMegabytes} two-megabytes");
                var threeHundred = await cluster.Client.AskAsync($"enqueue-sized {_threeHundredKilobytes} three-hundred-kilobytes");
                var stored = (Large: await cluster.Client.CountTaggedAsync("sized:two-megabytes"), Middle: await cluster.Client.CountTaggedAsync("sized:three-hundred-kilobytes"));
                observed.Add($"2 MB: {twoMegabytes}, {stored.Large} stored; 300 KB: {threeHundred}, {stored.Middle} stored");
                twoMegabytes.Should().Be(_tooLarge);
                stored.Large.Should().Be(0);
                if (store == ScenarioStore.Redis)
                {
                    threeHundred.Should().Be(_tooLarge, "the Redis store's hard limit is 256 KB");
                    stored.Middle.Should().Be(0);
                }
                else
                {
                    threeHundred.Should().StartWith("created ");
                    var id = threeHundred["created ".Length..];
                    var soft = await cluster.WaitForEventAsync(2000, $"the soft limit warning of {id}", l => l.State.GetValueOrDefault("JobId") == id);
                    var job = await cluster.Client.UntilFinishedAsync(id);
                    observed.Add($"300 KB job {id} {job.State}; {soft.Node} logged 2000: {soft.Line.Message}");
                    job.State.Should().Be(JobState.Succeeded);
                }
            });

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }
}
