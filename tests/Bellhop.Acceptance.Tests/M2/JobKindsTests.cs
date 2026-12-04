using System.Text.Json;
using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.M2;

/// <summary>
/// The M2 run's happy path, per store: fire-and-forget, delayed and recurring jobs, recurring jobs defined in
/// configuration with validity windows, and a configuration change applied without a restart.
/// </summary>
public sealed class JobKindsTests(DemoApps apps)
{
    // Every two seconds: the run waits for a few occurrences, not for minutes.
    private const string EveryTwoSeconds = "@every 00:00:02";

    private static readonly DateTimeOffset WindowEnded = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset WindowAhead = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(M2Stores.Selected), MemberType = typeof(M2Stores))]
    [Trait("Req", "REQ-120")]
    [Trait("Req", "REQ-121")]
    [Trait("Req", "REQ-122")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "REQ-127")]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "TECH-120")]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-232")]
    public async Task FireAndForgetDelayedRecurringAndConfiguredJobs_RunToSucceeded(M2Store store)
    {
        await using var cluster = await M2Cluster.StartAsync(apps, store, "m2-job-kinds", Settings(added: false));
        var record = cluster.Record;

        await record.StepAsync("Fire-and-forget", "REQ-120, REQ-123, REQ-127: stored Enqueued, claimed by a worker, Succeeded", async observed =>
        {
            var id = await cluster.Client.CreateJobAsync("enqueue fire-and-forget");
            var job = await cluster.Client.UntilFinishedAsync(id);
            var history = (await cluster.Client.ReadHistoryAsync(id))!;
            observed.Add($"job {id} created on {cluster.Client.Name}: {history.Describe()}; runs {cluster.RunsOf(id)}; events {cluster.EventsOf(id)}");
            job.State.Should().Be(JobState.Succeeded);
            history.Select(t => t.To).Should().Equal(JobState.Enqueued, JobState.Processing, JobState.Succeeded);
            cluster.Runs().Where(r => r.Job == id).Should().ContainSingle(r => cluster.Workers.Any(w => w.Name == r.Node)).Which.Attempt.Should().Be(1);
        });

        await record.StepAsync("Delayed", "REQ-121, REQ-122: stored Scheduled at the store's now plus the delay, enqueued once due, then run", async observed =>
        {
            var id = await cluster.Client.CreateJobAsync("schedule-in 3 delayed");
            var scheduled = (await cluster.Client.GetJobAsync(id))!;
            observed.Add($"job {id} read {scheduled.State}, created {scheduled.CreatedAt:O}, scheduled at {scheduled.ScheduledAt:O}");
            scheduled.State.Should().Be(JobState.Scheduled);
            scheduled.ScheduledAt.Should().NotBeNull();
            (scheduled.ScheduledAt!.Value - scheduled.CreatedAt).Should().BeCloseTo(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1));

            var job = await cluster.Client.UntilFinishedAsync(id);
            var history = (await cluster.Client.ReadHistoryAsync(id))!;
            observed.Add($"{history.Describe()}; events {cluster.EventsOf(id)}");
            job.State.Should().Be(JobState.Succeeded);
            history.Select(t => t.To).Should().StartWith([JobState.Scheduled, JobState.Enqueued, JobState.Processing]);
            history.Single(t => t.To == JobState.Enqueued).At.Should().BeOnOrAfter(scheduled.ScheduledAt.Value, "a job is enqueued once its time has come by the store's clock");
        });

        await record.StepAsync("Recurring, in code", "REQ-203, REQ-221: the definition stored from code, its occurrences started and their jobs run", async observed =>
        {
            var tick = (await cluster.Client.GetRecurringAsync("m2-tick"))!;
            observed.Add($"m2-tick: {tick.Origin}, {tick.State}, {tick.Schedule}, next run {tick.NextRunAt:O}; created by {Logged(cluster, 2100, "m2-tick")}");
            tick.Origin.Should().Be("Code");
            tick.State.Should().Be("Active");
            tick.Schedule.Should().Be(EveryTwoSeconds);
            var occurrences = await OccurrencesRunAsync(cluster, "m2-tick", 2);
            observed.Add($"occurrences {string.Join(", ", occurrences.Select(o => $"{o.ScheduledFor:HH:mm:ss}→{o.JobId}"))}; started (2117) by {Logged(cluster, 2117, "m2-tick")}");
            occurrences.Select(o => o.ScheduledFor).Should().OnlyHaveUniqueItems("one occurrence per due instant");
        });

        await record.StepAsync("Recurring, in configuration", "TECH-120, INV-202: stored with origin Configuration and run; none outside its validity window", async observed =>
        {
            var configured = (await cluster.Client.GetRecurringAsync("m2-configured"))!;
            observed.Add($"m2-configured: {configured.Origin}, {configured.State}, next run {configured.NextRunAt:O}");
            configured.Origin.Should().Be("Configuration");
            configured.State.Should().Be("Active");
            var occurrences = await OccurrencesRunAsync(cluster, "m2-configured", 2);
            cluster.Runs().Where(r => occurrences.Any(o => o.JobId == r.Job)).Should().OnlyContain(r => r.Tag == "configured", "the occurrences carry the payload of the configuration");

            var ended = (await cluster.Client.GetRecurringAsync("m2-window-ended"))!;
            var ahead = (await cluster.Client.GetRecurringAsync("m2-window-ahead"))!;
            var endedOccurrences = await cluster.Client.GetOccurrencesAsync("m2-window-ended");
            var aheadOccurrences = await cluster.Client.GetOccurrencesAsync("m2-window-ahead");
            observed.Add(
                $"m2-window-ended (until {ended.ActiveUntil:O}): next run {ended.NextRunAt?.ToString("O") ?? "none"}, {endedOccurrences.Count} occurrences; " +
                $"m2-window-ahead (from {ahead.ActiveFrom:O}): next run {ahead.NextRunAt:O}, {aheadOccurrences.Count} occurrences");
            ended.ActiveUntil.Should().Be(WindowEnded);
            ended.NextRunAt.Should().BeNull("a window that has ended leaves no next run");
            endedOccurrences.Should().BeEmpty();
            ahead.ActiveFrom.Should().Be(WindowAhead);
            ahead.NextRunAt.Should().Be(WindowAhead, "the first instant of the schedule in the window");
            aheadOccurrences.Should().BeEmpty();
        });

        await record.StepAsync("Configuration changed while running", "REQ-232: an entry added to Bellhop:RecurringJobs is stored without a restart", async observed =>
        {
            await cluster.ChangeSettingsAsync(Settings(added: true));
            var applied = await cluster.WaitForEventAsync(2172, "a worker applied the changed recurring jobs");
            observed.Add($"{applied.Node} logged 2172: {applied.Line.Message}");
            var added = await Poll.UntilAsync(() => cluster.Client.GetRecurringAsync("m2-added"), r => r is not null, "m2-added is stored");
            observed.Add($"m2-added: {added!.Origin}, {added.State}, next run {added.NextRunAt:O}");
            added.Origin.Should().Be("Configuration");
            await OccurrencesRunAsync(cluster, "m2-added", 1);
            cluster.Workers.Should().OnlyContain(w => !w.HasExited, "no node restarted");
        });

        cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
    }

    private static string Settings(bool added)
    {
        var jobs = new Dictionary<string, object>
        {
            ["m2-configured"] = Entry("configured"),
            ["m2-window-ended"] = new Dictionary<string, string>(Entry("ended")) { ["ActiveUntil"] = WindowEnded.ToString("O") },
            ["m2-window-ahead"] = new Dictionary<string, string>(Entry("ahead")) { ["ActiveFrom"] = WindowAhead.ToString("O") },
        };
        if (added)
        {
            jobs["m2-added"] = Entry("added");
        }

        return JsonSerializer.Serialize(new { Bellhop = new { RecurringJobs = jobs } });

        static Dictionary<string, string> Entry(string tag) => new()
        {
            ["Job"] = "m2-step",
            ["Schedule"] = EveryTwoSeconds,
            ["Payload"] = JsonSerializer.Serialize(new { Tag = tag }),
        };
    }

    // Waits until the recurring job has started at least that many occurrences whose jobs have succeeded.
    private static async Task<IReadOnlyList<OccurrenceRow>> OccurrencesRunAsync(M2Cluster cluster, string name, int count)
    {
        var started = await Poll.UntilAsync(
            () => cluster.Client.GetOccurrencesAsync(name),
            o => o.Count(x => x.JobId is not null) >= count,
            $"{name} has started {count} occurrences");
        var run = started.Where(o => o.JobId is not null).Take(count).ToList();
        foreach (var occurrence in run)
        {
            (await cluster.Client.UntilFinishedAsync(occurrence.JobId!)).State.Should().Be(JobState.Succeeded, "the job of {0}'s occurrence for {1:O} runs", name, occurrence.ScheduledFor);
        }

        return run;
    }

    // The nodes that logged the event about the recurring job.
    private static string Logged(M2Cluster cluster, int eventId, string name) => string.Join(
        ", ",
        cluster.Nodes.Where(n => n.Logs.Any(l => l.IsBellhop && l.EventId == eventId && l.State.GetValueOrDefault("RecurringJobName") == name)).Select(n => n.Name));
}
