using System.Globalization;
using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.Scenarios;

/// <summary>
/// The scenario run's happy path, per store: a unique key held by one job across nodes, a concurrency key as a mutex across
/// the workers, and a rate limit set at runtime that every worker follows.
/// </summary>
public sealed class KeysAndThrottlesTests(DemoApps apps)
{
    // The rate limit the run sets: at most this many starts in any window of this length.
    private const int _rateLimit = 2;
    private static readonly TimeSpan _rateWindow = TimeSpan.FromSeconds(5);

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(ScenarioStores.Selected), MemberType = typeof(ScenarioStores))]
    [Trait("Req", "SCN-105")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "SCN-106")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "REQ-157")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "REQ-158")]
    public async Task UniqueKeysConcurrencyKeysAndRateLimits_HoldAcrossTheNodes(ScenarioStore store)
    {
        await using var cluster = await ScenarioCluster.StartAsync(apps, store, "scenario-keys-and-throttles");
        var record = cluster.Record;
        var other = cluster.Workers[0];

        await record.StepAsync("Unique key", "SCN-105, REQ-150: a second call with the key, from another node, creates nothing and returns the holder with WasDuplicate", async observed =>
        {
            var first = (await cluster.Client.AskForAsync("enqueue-unique order-42 60 unique-1", "created ")).Split(' ');
            var second = (await other.AskForAsync("enqueue-unique order-42 60 unique-2", "created ")).Split(' ');
            var holder = (await cluster.Client.GetJobAsync(first[0]))!;
            observed.Add($"{cluster.Client.Name}: {string.Join(" ", first)}; {other.Name}: {string.Join(" ", second)}; holder {holder.State}, key {holder.UniqueKey}");
            first[1].Should().Be("new");
            second.Should().Equal(first[0], "duplicate");
            holder.State.Should().Be(JobState.Scheduled);
            holder.UniqueKey.Should().Be("order-42");

            (await cluster.Client.CancelJobAsync(first[0])).Should().Be(nameof(JobState.Cancelled));
            var third = (await other.AskForAsync("enqueue-unique order-42 60 unique-3", "created ")).Split(' ');
            observed.Add($"after the holder was cancelled, {other.Name}: {string.Join(" ", third)}; events {cluster.EventsOf(first[0])}");
            third[1].Should().Be("new", "the key is free once its job is cancelled");
            third[0].Should().NotBe(first[0]);
        });

        await record.StepAsync("Concurrency key", "SCN-106, INV-108, REQ-156, REQ-157: two jobs of tenant:7 (Max 1) never process at once; the second waits Enqueued, its attempt unchanged", async observed =>
        {
            string[] mutex = [await cluster.Client.CreateJobAsync("enqueue-tenant 7 tenant-7-a"), await cluster.Client.CreateJobAsync("enqueue-tenant 7 tenant-7-b")];
            var runs = new List<(string Id, DateTimeOffset Start, DateTimeOffset End, IReadOnlyList<TransitionRow> History)>();
            foreach (var id in mutex)
            {
                var job = await cluster.Client.UntilFinishedAsync(id);
                job.State.Should().Be(JobState.Succeeded);
                job.Attempt.Should().Be(1, "waiting for the key counts no attempt");
                var history = (await cluster.Client.ReadHistoryAsync(id))!;
                runs.Add((id, history.Single(t => t.To == JobState.Processing).At, history.Single(t => t.To == JobState.Succeeded).At, history));
                observed.Add($"{id}: {history.Describe()}");
            }

            runs[0].Start.Should().BeBefore(runs[1].Start);
            runs[1].Start.Should().BeOnOrAfter(runs[0].End, "the second job of tenant:7 starts only once the first has finished");
            runs.Should().OnlyContain(r => r.History.Select(t => t.To).SequenceEqual(new[] { JobState.Enqueued, JobState.Processing, JobState.Succeeded }));
        });

        await record.StepAsync("Rate limit", "INV-109, REQ-156, REQ-158: a limit of 2 starts per sliding 5 s, set at runtime, holds on every worker; held jobs wait Enqueued", async observed =>
        {
            var set = await cluster.Client.AskForAsync($"rate-limit scenario-rate {_rateLimit} {_rateWindow.TotalSeconds:0}", "set ");
            var applied = await cluster.WaitForEventAsync(2211, "the rate limit is logged as set");
            observed.Add($"set {set}; {applied.Node} logged 2211: {applied.Line.Message}");
            var ids = new List<string>();
            for (var i = 1; i <= 2 * _rateLimit; i++)
            {
                ids.Add(await cluster.Client.CreateJobAsync($"enqueue-rated rated-{i}"));
            }

            var starts = new List<DateTimeOffset>();
            foreach (var id in ids)
            {
                var job = await cluster.Client.UntilFinishedAsync(id, TimeSpan.FromSeconds(90));
                job.State.Should().Be(JobState.Succeeded);
                job.Attempt.Should().Be(1, "waiting for the rate limit counts no attempt");
                starts.Add((await cluster.Client.ReadHistoryAsync(id))!.Single(t => t.To == JobState.Processing).At);
            }

            starts.Sort();
            observed.Add($"starts {string.Join(", ", starts.Select(s => s.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)))} by {string.Join(", ", ids.Select(cluster.RunsOf))}");
            foreach (var start in starts)
            {
                starts.Count(s => s > start - _rateWindow && s <= start).Should().BeLessThanOrEqualTo(_rateLimit, "no more than {0} jobs start in the {1} window ending at {2:O}", _rateLimit, _rateWindow, start);
            }
        });

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
        record.ShouldHaveRunAStep();
    }
}
