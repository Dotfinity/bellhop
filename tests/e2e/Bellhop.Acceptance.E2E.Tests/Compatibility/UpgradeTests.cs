using System.Diagnostics;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Acceptance.Tests.Compatibility;

/// <summary>
/// An upgrade from the release baseline (version N) to the build under test (N+1), on each store that keeps jobs across
/// a restart. N's nodes leave a job in every state of the jobs module and stop, its worker killed while it runs one, and
/// a node of the build under test starts on the same store after its own migrations. That node reads every job N wrote,
/// carries each unfinished one on through the transitions its state gives it, runs none that had finished, and removes
/// those by retention.
/// </summary>
/// <remarks>
/// <para>
/// N is the commit <see cref="ReleaseBaseline"/> names, packed by the test. The upgrade app (Apps/Upgrade) is built from
/// the same sources against N's packages and against the packages under test, and every node is a process of its own.
/// </para>
/// <para>
/// N's part: a client-only node creates a RoutedLater job, which no worker of N has a handler for; N's worker marks it
/// Unroutable, creates the other jobs and runs those it can, leaves the queue <see cref="_later"/> undrained, and is
/// killed while it holds the first attempt of HoldsFirstAttempt; then a client-only node of N reads what N left. The
/// build under test's worker has every handler, drains <see cref="_later"/> too, and keeps finished jobs one minute.
/// </para>
/// </remarks>
public sealed class UpgradeTests(DemoApps apps)
{
    // The queue only the build under test drains, so jobs in it stay Enqueued while N runs.
    private const string _later = "upgrade-later";

    // How long after N creates it the scheduled job is due, and after its failure the failed one is retried:
    // FailsFirstAttempt's delay is the same. N's worker must be killed before either can come due.
    private const int _dueAfterSeconds = 120;

    // The retry delay less its largest jitter, a fifth: the earliest either job can come due after N created it.
    private static readonly TimeSpan _dueWindow = TimeSpan.FromSeconds(_dueAfterSeconds * 0.8);

    // How long the build under test may take, from its process start, to read the finished jobs N left. Its retention
    // is this longer than their age, so its first retention pass, at its start, cannot remove them before they are read.
    private static readonly TimeSpan _nextReadBudget = TimeSpan.FromSeconds(60);

    // Retention's minimum.
    private static readonly TimeSpan _minRetention = TimeSpan.FromMinutes(1);

    // N's worker has no handler for RoutedLater and leaves it Unroutable at its first heartbeat. Its lease is long enough
    // that the build under test starts before the killed worker's lease ends, and so has to wait for it.
    private static readonly string[] _baselineWorker =
        ["--Upgrade:RouteLater=false", "--Bellhop:LeaseDuration=00:00:15", "--Bellhop:UnroutableAfter=00:00:01"];

    private static readonly string[] _clientOnly = ["--Upgrade:Worker=false"];

    // A short lease bounds the claim pause a Redis store may take.
    private static readonly string[] _nextWorker =
    [
        "--Bellhop:LeaseDuration=00:00:15",
        "--Bellhop:Worker:Queues:0=default",
        $"--Bellhop:Worker:Queues:1={_later}",
    ];

    private static readonly JobState[] _finished = [JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled];

    // The attempts each job's handler runs on each side. Only the job N's worker was running when it was killed runs an
    // attempt on both; the failed job's second attempt is its retry.
    private static readonly Dictionary<JobState, int[]> _baselineRuns = new()
    {
        [JobState.Processing] = [1],
        [JobState.Succeeded] = [1],
        [JobState.Failed] = [1],
        [JobState.DeadLettered] = [1],
    };

    private static readonly Dictionary<JobState, int[]> _nextRuns = new()
    {
        [JobState.Scheduled] = [1],
        [JobState.Enqueued] = [1],
        [JobState.Processing] = [2],
        [JobState.Failed] = [2],
        [JobState.Awaiting] = [1],
        [JobState.Unroutable] = [1],
    };

    private static CancellationToken Ct => AcceptanceRun.Ct;

    [Fact]
    [Trait("Req", "NFR-19")]
    [Trait("Req", "TECH-127")]
    public Task Upgrade_OnPostgreSql_TheBuildUnderTestCarriesOnEveryJobTheBaselineWrote() =>
        UpgradeAsync("upgrade-postgres", _ => UpgradeStore.StartPostgresAsync());

    [Fact]
    [Trait("Req", "NFR-19")]
    [Trait("Req", "TECH-127")]
    public Task Upgrade_OnSqlServer_TheBuildUnderTestCarriesOnEveryJobTheBaselineWrote() =>
        UpgradeAsync("upgrade-sqlserver", _ => UpgradeStore.StartSqlServerAsync());

    [Fact]
    [Trait("Req", "NFR-19")]
    [Trait("Req", "TECH-127")]
    public Task Upgrade_OnSqlite_TheBuildUnderTestCarriesOnEveryJobTheBaselineWrote() =>
        UpgradeAsync("upgrade-sqlite", UpgradeStore.StartSqliteAsync);

    [Fact]
    [Trait("Req", "NFR-19")]
    [Trait("Req", "TECH-127")]
    public Task Upgrade_OnRedis_TheBuildUnderTestCarriesOnEveryJobTheBaselineWrote() =>
        UpgradeAsync("upgrade-redis", _ => UpgradeStore.StartRedisAsync());

    private async Task UpgradeAsync(string test, Func<string, Task<UpgradeStore>> startStore)
    {
        AcceptanceRun.RequireEnabled();
        var records = AcceptanceRun.RecordsDirectory(test);
        var building = apps.GetUpgradeAsync();
        var (baseline, baselineApp) = await apps.GetBaselineUpgradeAsync();
        var nextApp = await building;
        baseline.Version.Should().NotBe(apps.Version, "the baseline's packages are never taken for the ones under test");

        await using var store = await startStore(records);
        var log = new List<string>
        {
            $"store: {store.Kind}, {store.Description}",
            $"baseline (N): {baseline.Reference} = {baseline.Commit}, packed as {baseline.Version} in {baseline.PackTime:mm\\:ss}",
            $"build under test (N+1): packed as {apps.Version}",
        };
        if (baseline.SameTreeAsHead)
        {
            log.Add($"{baseline.Reference} has the same files as HEAD: both builds come from one source tree, so the run checks no change between them.");
        }

        foreach (var line in log)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(line);
        }

        var nodes = new List<NodeProcess>();
        try
        {
            await RunAsync(store, records, baselineApp, nextApp, nodes, log);
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.DisposeAsync();
            }

            await File.WriteAllLinesAsync(Path.Combine(records, "upgrade.txt"), log, CancellationToken.None);
        }
    }

    private static async Task RunAsync(UpgradeStore store, string records, BuiltApp baselineApp, BuiltApp nextApp, List<NodeProcess> nodes, List<string> log)
    {
        async Task<NodeProcess> StartAsync(BuiltApp app, string name, string[] arguments)
        {
            var node = await NodeProcess.StartAsync(
                app,
                name,
                records,
                new Dictionary<string, string> { ["Upgrade__Store"] = store.Kind, ["ConnectionStrings__Bellhop"] = store.ConnectionString },
                arguments);
            nodes.Add(node);
            return node;
        }

        var clock = Stopwatch.StartNew();

        // N: a client-only node creates the job no worker of N can run, and stops.
        var creator = await StartAsync(baselineApp, "baseline-client", _clientOnly);
        var jobs = new Dictionary<JobState, string>
        {
            [JobState.Unroutable] = await creator.CreateJobAsync($"enqueue routed-later default {JobState.Unroutable}"),
        };
        (await creator.StopAsync()).Should().Be(0, "the baseline's client-only node stops gracefully");

        // N's worker creates the rest and runs what it can.
        var worker = await StartAsync(baselineApp, "baseline-worker", _baselineWorker);
        var sinceDue = Stopwatch.StartNew();
        jobs[JobState.Scheduled] = await worker.CreateJobAsync($"schedule-in {_dueAfterSeconds} {JobState.Scheduled}");
        jobs[JobState.Failed] = await worker.CreateJobAsync($"enqueue fails-first-attempt default {JobState.Failed}");
        jobs[JobState.Processing] = await worker.CreateJobAsync($"enqueue holds-first-attempt default {JobState.Processing}");
        // The finished jobs' age, by the test's clock, is never more than this.
        var sinceFinished = Stopwatch.StartNew();
        jobs[JobState.Succeeded] = await worker.CreateJobAsync($"enqueue step default {JobState.Succeeded}");
        jobs[JobState.DeadLettered] = await worker.CreateJobAsync($"enqueue gives-up default {JobState.DeadLettered}");
        jobs[JobState.Enqueued] = await worker.CreateJobAsync($"enqueue step {_later} {JobState.Enqueued}");
        jobs[JobState.Awaiting] = await worker.CreateJobAsync($"continue {jobs[JobState.Enqueued]} {JobState.Awaiting}");
        jobs[JobState.Cancelled] = await worker.CreateJobAsync($"enqueue step {_later} {JobState.Cancelled}");
        (await worker.CancelJobAsync(jobs[JobState.Cancelled])).Should().Be(nameof(JobState.Cancelled), "a job no worker has claimed is cancelled at once");
        jobs.Keys.Should().BeEquivalentTo(Enum.GetValues<JobState>(), "the baseline writes a job in every state of the jobs module");

        await Poll.UntilAsync(
            async () =>
            {
                var states = new Dictionary<JobState, JobState?>();
                foreach (var (state, job) in jobs)
                {
                    states[state] = (await worker.ReadJobAsync(job))?.State;
                }

                return states;
            },
            states => states.All(s => s.Key == s.Value),
            $"the baseline's worker has left each job in its state, within the {_dueWindow.TotalSeconds:0} s before the scheduled job or the failed job's retry can come due",
            _dueWindow - sinceDue.Elapsed);
        worker.Runs().Should().Contain(r => r.Job == jobs[JobState.Processing] && r.Attempt == 1, "the processing job's handler is running");

        // Killed mid-job: the processing job keeps the lease N's worker last renewed.
        await worker.KillAsync();
        sinceDue.Elapsed.Should().BeLessThan(
            _dueWindow,
            "the baseline's worker must be killed within the {0:0} s before the scheduled job or the failed job's retry can come due, so the build under test runs them",
            _dueWindow.TotalSeconds);
        Record(log, $"{clock.Elapsed:mm\\:ss} the baseline's worker was killed");

        // What N left, as a client-only node of N reads it.
        var reader = await StartAsync(baselineApp, "baseline-reader", _clientOnly);
        var left = new Dictionary<JobState, JobRead>();
        foreach (var (state, job) in jobs)
        {
            var read = await reader.ReadJobAsync(job);
            read.Should().NotBeNull("the baseline reads job {0}, which it left {1}", job, state);
            read!.State.Should().Be(state, "the baseline left job {0} {1}", job, state);
            left[state] = read;
            Record(log, $"N left job {job} {state}, attempt {read.Attempt}, scheduled at {read.ScheduledAt:O}, retry at {read.RetryAt:O}, lease until {read.LeaseExpiresAt:O}");
        }

        (await reader.StopAsync()).Should().Be(0, "the baseline's reading node stops gracefully");
        left[JobState.Scheduled].ScheduledAt.Should().NotBeNull();
        left[JobState.Failed].RetryAt.Should().NotBeNull();
        left[JobState.Processing].LeaseExpiresAt.Should().NotBeNull("the killed worker's lease is still on the job");

        // N+1, after its migrations, keeping the finished jobs N left until it has read them.
        var retention = TimeSpan.FromSeconds(Math.Ceiling((sinceFinished.Elapsed + _nextReadBudget).TotalSeconds));
        retention = retention < _minRetention ? _minRetention : retention;
        var next = await StartAsync(
            nextApp,
            "next",
            [
                .. _nextWorker,
                $"--Bellhop:RetentionSucceeded={retention:c}",
                $"--Bellhop:RetentionCancelled={retention:c}",
                $"--Bellhop:RetentionDeadLettered={retention:c}",
            ]);
        var running = await next.WaitForEventAsync(1004, "logs that its node runs");
        running.State["SchemaVersion"].Should().Be(running.State["ExpectedSchemaVersion"], "the build under test migrates the baseline's store to the schema it expects");
        Record(
            log,
            $"{clock.Elapsed:mm\\:ss} the build under test runs on schema version {running.State["SchemaVersion"]}; " +
            (next.Logs.FirstOrDefault(l => l.IsBellhop && l.EventId == 1008) is { } migrated
                ? $"it migrated the store: {migrated.Message}"
                : "it had nothing to migrate"));

        var finished = new Dictionary<JobState, JobRead?>();
        foreach (var state in _finished)
        {
            finished[state] = await next.ReadJobAsync(jobs[state]);
        }

        sinceFinished.Elapsed.Should().BeLessThan(
            retention,
            "the build under test must read the finished jobs within its retention of {0}, which it set {1} longer than their age when it started",
            retention,
            _nextReadBudget);
        Record(log, $"{clock.Elapsed:mm\\:ss} the build under test read the finished jobs; it keeps them {retention:c}");
        foreach (var state in _finished)
        {
            finished[state].Should().BeEquivalentTo(left[state], "the build under test reads finished job {0} as the baseline left it", state);
        }

        // Each job is read, with its history, as soon as it has succeeded: retention removes the early ones while the
        // late ones still wait to come due. One that is gone before it succeeded was dropped.
        var unfinished = _nextRuns.Keys.ToList();
        var histories = new Dictionary<JobState, IReadOnlyList<TransitionRow>>();
        await Poll.UntilAsync(
            async () =>
            {
                foreach (var state in unfinished.Where(s => !histories.ContainsKey(s)))
                {
                    var read = await next.ReadJobAsync(jobs[state]);
                    read.Should().NotBeNull("the build under test never drops job {0}, which the baseline left {1}", jobs[state], state);
                    if (read!.State != JobState.Succeeded)
                    {
                        continue;
                    }

                    read.Payload.Should().Be(left[state].Payload, "the build under test keeps job {0}'s payload as the baseline wrote it", state);
                    var history = await next.ReadHistoryAsync(jobs[state]);
                    history.Should().NotBeNull("the build under test reads the history of job {0}, which just succeeded", jobs[state]);
                    histories[state] = history!;
                }

                return unfinished.Where(s => !histories.ContainsKey(s)).ToList();
            },
            waiting => waiting.Count == 0,
            "the build under test has carried every unfinished job the baseline left through to success",
            TimeSpan.FromMinutes(4));
        Record(log, $"{clock.Elapsed:mm\\:ss} every unfinished job succeeded");
        foreach (var (state, history) in histories)
        {
            foreach (var transition in history)
            {
                Record(log, $"job {jobs[state]} ({state} when N stopped): {transition}");
            }
        }

        // Node ids are compared whole, as process ids can be reused: N's from the jobs each of its nodes created, and the
        // build under test's as the one other node that moved these jobs.
        var clientNode = histories[JobState.Unroutable][0].Node;
        var workerNode = histories[JobState.Scheduled][0].Node;
        histories.Values.Select(h => h[0]).Should().OnlyContain(
            t => t.Reason == JobTransitionReason.Created && (t.Node == workerNode || t.Node == clientNode), "N's nodes created every job");
        clientNode.Should().NotBe(workerNode);
        var nextNode = histories.Values.SelectMany(h => h).Select(t => t.Node).Distinct().Except([clientNode, workerNode])
            .Should().ContainSingle("one node, the build under test's, moved the jobs after N stopped").Subject;
        Record(log, $"nodes: baseline client {clientNode}, baseline worker {workerNode}, build under test {nextNode}");
        foreach (var (state, history) in histories)
        {
            history[^1].Reason.Should().Be(JobTransitionReason.Succeeded);
            history[^1].Node.Should().Be(nextNode, "the build under test completes job {0}, which the baseline left {1}", jobs[state], state);
        }

        CheckTransitions(jobs, left, histories, workerNode, nextNode);

        await Poll.UntilAsync(
            async () =>
            {
                var remaining = new List<string>();
                foreach (var state in _finished)
                {
                    if (await next.ReadJobAsync(jobs[state]) is { } read)
                    {
                        remaining.Add($"{read.Id} {read.State}");
                    }
                }

                return remaining;
            },
            remaining => remaining.Count == 0,
            "the build under test's retention has removed the finished jobs the baseline left",
            // Retention runs at the node's start and then a minute after each run ends.
            retention + TimeSpan.FromMinutes(2));
        Record(log, $"{clock.Elapsed:mm\\:ss} retention removed every finished job the baseline left");

        (await next.StopAsync()).Should().Be(0, "the build under test's node stops gracefully");
        next.Logs.Should().NotContain(
            l => l.IsBellhop && (l.Level == "Error" || l.Level == "Critical"),
            "the build under test handles every job the baseline wrote without an error");

        CheckRuns(jobs, worker, _baselineRuns, "the baseline's worker");
        CheckRuns(jobs, next, _nextRuns, "the build under test");
        if (store.Password is { } password)
        {
            foreach (var node in nodes)
            {
                node.ShouldNeverHaveWritten(password, $"{node.Name} must never write its connection string's password");
            }
        }
    }

    // Each unfinished job moves on as the specs say its state does, on the build under test's node.
    private static void CheckTransitions(
        Dictionary<JobState, string> jobs,
        Dictionary<JobState, JobRead> left,
        Dictionary<JobState, IReadOnlyList<TransitionRow>> histories,
        string workerNode,
        string nextNode)
    {
        IReadOnlyList<TransitionRow> Claims(JobState state) => [.. histories[state].Where(t => t.Reason == JobTransitionReason.Claimed)];

        var scheduled = Claims(JobState.Scheduled).Should().ContainSingle("the scheduled job runs once").Subject;
        scheduled.Node.Should().Be(nextNode, "the build under test claims the scheduled job");
        scheduled.At.Should().BeOnOrAfter(left[JobState.Scheduled].ScheduledAt!.Value, "a scheduled job runs when it is due, not before");

        Claims(JobState.Enqueued).Should().ContainSingle("the enqueued job runs once")
            .Which.Node.Should().Be(nextNode, "the build under test claims the job the baseline left enqueued");

        var parentSucceeded = histories[JobState.Enqueued].Single(t => t.Reason == JobTransitionReason.Succeeded).At;
        var continuation = Claims(JobState.Awaiting).Should().ContainSingle("the continuation runs once").Subject;
        continuation.Node.Should().Be(nextNode, "the build under test claims the continuation");
        continuation.At.Should().BeOnOrAfter(parentSucceeded, "an awaiting continuation runs once its parent has succeeded");

        var unroutable = histories[JobState.Unroutable];
        var returned = unroutable.Should().ContainSingle(t => t.From == JobState.Unroutable, "the Unroutable job leaves that state once").Subject;
        returned.To.Should().Be(JobState.Enqueued);
        returned.Reason.Should().Be(JobTransitionReason.HandlerRegistered, "it is enqueued again because a running worker now has its handler");
        returned.Node.Should().Be(nextNode, "the build under test, which has the handler, enqueues the Unroutable job again");
        Claims(JobState.Unroutable).Should().ContainSingle().Which.Node.Should().Be(nextNode);

        var processing = histories[JobState.Processing];
        var interrupted = processing.Should().ContainSingle(t => t.Reason == JobTransitionReason.Interrupted, "the killed worker's job is taken back once").Subject;
        interrupted.Node.Should().Be(nextNode, "the build under test takes back the killed worker's job");
        interrupted.At.Should().BeAfter(left[JobState.Processing].LeaseExpiresAt!.Value, "a processing job is recovered only once its lease has expired");
        interrupted.To.Should().Be(JobState.Enqueued);
        var processingClaims = Claims(JobState.Processing);
        processingClaims.Should().HaveCount(2, "the processing job runs again once, within the at-least-once window, and no more");
        processingClaims[0].Node.Should().Be(workerNode);
        processingClaims[1].Node.Should().Be(nextNode);
        processingClaims[1].At.Should().BeOnOrAfter(interrupted.At);

        var failedClaims = Claims(JobState.Failed);
        failedClaims.Should().HaveCount(2, "the failed job's first attempt ran on the baseline and its retry on the build under test");
        failedClaims[0].Node.Should().Be(workerNode);
        failedClaims[1].Node.Should().Be(nextNode, "the build under test retries the failed job");
        failedClaims[1].At.Should().BeOnOrAfter(left[JobState.Failed].RetryAt!.Value, "a failed job is retried once its retry time has passed");

        foreach (var (state, history) in histories)
        {
            history.SkipWhile(t => t.Node != nextNode).Should().OnlyContain(
                t => t.Node == nextNode, "once the build under test moved job {0}, no node of the baseline did", jobs[state]);
        }
    }

    // A finished job never runs again, and only the job the baseline's worker was running when it was killed runs an
    // attempt on both sides. Each run's tag is the one its job was created with, so the handler read the baseline's payload.
    private static void CheckRuns(Dictionary<JobState, string> jobs, NodeProcess node, Dictionary<JobState, int[]> expected, string who)
    {
        var runs = node.Runs();
        foreach (var (state, job) in jobs)
        {
            runs.Where(r => r.Job == job).Select(r => r.Attempt).Should().Equal(
                expected.GetValueOrDefault(state, []),
                "{0} runs these attempts of job {1}, which the baseline left {2}", who, job, state);
        }

        runs.Should().OnlyContain(r => jobs.ContainsValue(r.Job), "{0} runs only the jobs the test created", who);
        foreach (var (job, _, tag) in runs)
        {
            tag.Should().Be(jobs.Single(j => j.Value == job).Key.ToString(), "{0} reads job {1}'s payload as it was written", who, job);
        }
    }


    private static void Record(List<string> log, string line)
    {
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        log.Add(line);
    }
}
