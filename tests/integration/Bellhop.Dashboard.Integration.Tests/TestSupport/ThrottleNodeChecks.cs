using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// A node that maps only the dashboard and a worker node over one store, as two nodes of a deployment share it: a key's
/// Max and a rate limit changed through the dashboard judge the worker's next claim, without a restart, and leave the
/// jobs it runs alone. Shared by every store's tests, so it uses only the dashboard's public surface; the dashboard is an
/// open Development one, whose anonymous requests operate. The worker's clock is a fake the check moves; the store judges
/// by its own time.
/// </summary>
internal static class ThrottleNodeChecks
{
    private const string _path = "/jobs";
    private const string _key = "tenant:7";
    private const string _rateKey = "mail";

    // Long enough that no handler waiting for the check is abandoned while the worker's clock moves on.
    private static readonly EnqueueOptions _keyed = new() { ConcurrencyKey = _key, Timeout = TimeSpan.FromDays(30) };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <param name="store">The store; the worker node opens it again (<see cref="ConformanceStore.OpenNodeAsync"/>).</param>
    public static async Task ALimitChangedOnTheDashboardNode_JudgesTheWorkerNodesNextClaim_AndLeavesItsRunningJobsAloneAsync(ConformanceStore store)
    {
        var now = await store.Store.GetUtcNowAsync(Ct);
        await using var dashboard = await StartDashboardAsync(store.Store, new FakeTimeProvider(now));
        var runs = new Runs();
        await using var worker = await JobNode.StartAsync(
            await store.OpenNodeAsync(Ct),
            worker: true,
            configure: b =>
            {
                b.Services.AddSingleton(runs);
                b.AddJob<HeldJob, HeldJobHandler>().AddJob<RatedJob, RatedJobHandler>().AddWorker(o => o.Concurrency = 4);
            },
            clock: now);
        try
        {
            (await ChangeAsync(dashboard, "max", $$"""{"key":"{{_key}}","max":2}""")).Should().BeTrue();
            for (var i = 1; i <= 4; i++)
            {
                await worker.Client.EnqueueAsync(new HeldJob(i), _keyed, Ct);
            }

            await RunUntilAsync(worker, () => runs.Running == 2, "the worker node started two jobs with the key");
            await PollAsync(worker);
            runs.Started.Should().HaveCount(2, "the Max of two set on the dashboard node holds on the worker node");
            var listed = await KeyAsync(dashboard, _key);
            (listed.GetProperty("max").GetInt32(), listed.GetProperty("running").GetInt64(), listed.GetProperty("waiting").GetInt64()).Should().Be((2, 2L, 2L));
            listed.GetProperty("holders").EnumerateArray().Select(h => h.GetString()).Should().BeEquivalentTo(runs.Ids.Values.Select(id => id.Value));
            listed.GetProperty("waitingSince").ValueKind.Should().Be(JsonValueKind.String);
            var holders = new List<JobInfo>();
            foreach (var id in runs.Ids.Values)
            {
                holders.Add((await store.Store.GetJobAsync(id, Ct))!);
            }

            (await ChangeAsync(dashboard, "max", $$"""{"key":"{{_key}}","max":3}""")).Should().BeTrue();

            await RunUntilAsync(worker, () => runs.Running == 3, "the worker node's next claim admitted a third job with the raised Max");
            await PollAsync(worker);
            runs.Started.Should().HaveCount(3);
            foreach (var before in holders)
            {
                var job = (await store.Store.GetJobAsync(before.Id, Ct))!;
                (job.State, job.Attempt, job.LeaseOwner, job.CancellationRequested).Should().Be((JobState.Processing, 1, before.LeaseOwner, false), "a running job is left alone");
            }

            (await ChangeAsync(dashboard, "max", $$"""{"key":"{{_key}}","max":1}""")).Should().BeTrue();

            await PollAsync(worker);
            runs.Running.Should().Be(3, "lowering the Max stops no running job");
            var first = runs.Started.Take(2).ToList();
            foreach (var number in first)
            {
                runs.Release(number);
            }

            await RunUntilAsync(
                worker,
                async () => (await store.Store.GetJobAsync(runs.Ids[first[0]], Ct))!.State == JobState.Succeeded
                    && (await store.Store.GetJobAsync(runs.Ids[first[1]], Ct))!.State == JobState.Succeeded,
                "two of the three holders succeeded");
            await PollAsync(worker);
            runs.Started.Should().HaveCount(3, "one job still holds the key, as many as the new Max");
            runs.Release(runs.Started.ElementAt(2));
            await RunUntilAsync(worker, () => runs.Started.Count == 4, "the last job with the key started once none held it");

            (await ChangeAsync(dashboard, "rate", $$"""{"key":"{{_rateKey}}","limit":1,"window":"01:00:00","kind":"fixed"}""")).Should().BeTrue();
            await worker.Client.EnqueueAsync(new RatedJob(5), new EnqueueOptions { Timeout = TimeSpan.FromDays(30) }, Ct);
            await worker.Client.EnqueueAsync(new RatedJob(6), new EnqueueOptions { Timeout = TimeSpan.FromDays(30) }, Ct);
            await RunUntilAsync(worker, () => runs.Started.Count == 5, "one job of the rate-limited key started");
            await PollAsync(worker);
            runs.Started.Should().HaveCount(5, "the rate limit of one start an hour set on the dashboard node holds on the worker node");

            (await ChangeAsync(dashboard, "rate", $$"""{"key":"{{_rateKey}}"}""")).Should().BeTrue();

            await RunUntilAsync(worker, () => runs.Started.Count == 6, "the worker node's next claim started the other once the rate limit was removed");
            worker.Logged("WorkerStarted").Should().ContainSingle("the worker node was not restarted");
        }
        finally
        {
            runs.ReleaseAll();
        }
    }

    private static async Task<WebApplication> StartDashboardAsync(IJobStore store, FakeTimeProvider clock)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();

        // Before AddBellhop, which only adds a clock when none is registered.
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddBellhop(b => b.UseStore(store));
        var app = builder.Build();
        app.UseRouting();
        app.MapBellhopDashboard(_path);
        await app.StartAsync(Ct);
        return app;
    }

    /// <summary>Runs the worker's clock on a poll at a time until <paramref name="condition"/> holds.</summary>
    private static Task RunUntilAsync(JobNode worker, Func<bool> condition, string what) =>
        Eventually.Async(condition, what, () => worker.Clock.Advance(worker.PollInterval));

    /// <summary>Runs the worker's clock on a poll at a time until the store shows what <paramref name="condition"/> reads.</summary>
    private static async Task RunUntilAsync(JobNode worker, Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting until {what}.");
            }

            worker.Clock.Advance(worker.PollInterval);
            await Task.Delay(2, Ct);
        }
    }

    /// <summary>Lets the worker, whose slots are not all busy, try three more claims.</summary>
    private static async Task PollAsync(JobNode worker)
    {
        var before = worker.Store.ClaimCalls;
        await RunUntilAsync(worker, () => worker.Store.ClaimCalls >= before + 3, "the worker node tried three more claims");
    }

    private static async Task<bool> ChangeAsync(WebApplication node, string action, string body)
    {
        using var client = node.GetTestClient();
        using var response = await client.PostAsync($"{_path}/api/throttles/{action}", new StringContent(body, Encoding.UTF8, "application/json"), Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, "{0} answered {1}", body, text);
        using var answer = JsonDocument.Parse(text);
        return answer.RootElement.GetProperty("changed").GetBoolean();
    }

    private static async Task<JsonElement> KeyAsync(WebApplication node, string key)
    {
        using var client = node.GetTestClient();
        using var response = await client.GetAsync($"{_path}/api/throttles", Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("keys").EnumerateArray().Should().ContainSingle(k => k.GetProperty("key").GetString() == key).Subject.Clone();
    }

    /// <summary>A job whose handler waits until the check releases its number.</summary>
    private sealed record HeldJob(int Number) : IJob;

    /// <summary>A held job whose starts the rate limit of <see cref="_rateKey"/> counts.</summary>
    [RateLimit(_rateKey)]
    private sealed record RatedJob(int Number) : IJob;

    private sealed class HeldJobHandler(Runs runs) : IJobHandler<HeldJob>
    {
        public Task HandleAsync(HeldJob job, JobContext ctx, CancellationToken ct) => runs.RunAsync(job.Number, ctx.JobId);
    }

    private sealed class RatedJobHandler(Runs runs) : IJobHandler<RatedJob>
    {
        public Task HandleAsync(RatedJob job, JobContext ctx, CancellationToken ct) => runs.RunAsync(job.Number, ctx.JobId);
    }

    /// <summary>Where the worker's handlers report and wait.</summary>
    private sealed class Runs
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _gates = new();
        private int _running;
        private volatile bool _releasedAll;

        /// <summary>The numbers whose handlers started, in order.</summary>
        public ConcurrentQueue<int> Started { get; } = new();

        /// <summary>The job each number's handler ran.</summary>
        public ConcurrentDictionary<int, JobId> Ids { get; } = new();

        public int Running => Volatile.Read(ref _running);

        public async Task RunAsync(int number, JobId id)
        {
            Ids[number] = id;
            Started.Enqueue(number);
            Interlocked.Increment(ref _running);
            try
            {
                await Gate(number).Task;
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        public void Release(int number) => Gate(number).TrySetResult();

        public void ReleaseAll()
        {
            _releasedAll = true;
            foreach (var gate in _gates.Values)
            {
                gate.TrySetResult();
            }
        }

        private TaskCompletionSource Gate(int number)
        {
            var gate = _gates.GetOrAdd(number, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (_releasedAll)
            {
                gate.TrySetResult();
            }

            return gate;
        }
    }
}
