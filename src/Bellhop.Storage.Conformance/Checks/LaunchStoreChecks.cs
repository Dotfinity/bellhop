using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Dashboard launch records checked the same way on every store: each store's tests call these with a store of its own,
/// empty and with its schema in place. A record gets an id above every earlier one of its namespace and keeps only the
/// newest launches it is told to, in one atomic step; the list is newest first; a record reads back exactly as given, its
/// time at the store's resolution; and a launch neither touches nor follows the job it names.
/// </summary>
/// <remarks>
/// The launch times a check gives are whole seconds after <see cref="ConformanceTime.Start"/>, unless it checks how a
/// time is kept. The store's own clock plays no part: a launch keeps the time the launching node gives.
/// </remarks>
internal static class LaunchStoreChecks
{
    /// <summary>Text every refused name and launcher holds, in some case, so a message can be searched for it.</summary>
    public const string Marker = "zq7x";

    /// <summary>The job type a check's launches launch unless it names another.</summary>
    public const string JobName = "SendReport";

    /// <summary>The launcher of a check's launches unless it names another.</summary>
    public const string Launcher = "operator:grace";

    /// <summary>The moves of the random run, each of which it must make often enough to test it.</summary>
    public static readonly IReadOnlyList<string> Moves = ["record kept all", "record removed", "list all", "list limited"];

    private static readonly DateTimeOffset _at = ConformanceTime.Start;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A launch with the fields given, the texts null where a check gives null, launched at <paramref name="at"/> or <see cref="ConformanceTime.Start"/>.</summary>
    public static NewLaunch Launch(
        LaunchKind kind, JobId? jobId = null, string? recurringJobName = null, string? jobName = JobName, string? launchedBy = Launcher, DateTimeOffset? at = null) => new()
        {
            Kind = kind,
            JobName = jobName!,
            JobId = jobId,
            RecurringJobName = recurringJobName,
            LaunchedBy = launchedBy!,
            LaunchedAt = at ?? _at,
        };

    /// <summary>A launch that ran <paramref name="job"/> now.</summary>
    public static NewLaunch RunNow(JobId job, int second = 0, string launchedBy = Launcher, string jobName = JobName) =>
        Launch(LaunchKind.RunNow, job, jobName: jobName, launchedBy: launchedBy, at: _at.AddSeconds(second));

    /// <summary>A launch that added the recurring job <paramref name="name"/>.</summary>
    public static NewLaunch Recurring(string name, int second = 0, string launchedBy = Launcher, string jobName = JobName) =>
        Launch(LaunchKind.Recurring, recurringJobName: name, jobName: jobName, launchedBy: launchedBy, at: _at.AddSeconds(second));

    /// <summary>Creates a job the store gives an id of its own form, for the launches that name one.</summary>
    public static async Task<JobId> CreateJobAsync(IJobStore store) =>
        (await store.CreateJobAsync(new NewJob(JobName, "{}", "default"), "node-1", Ct)).JobId;

    public static async Task ARecordedLaunch_IsStoredExactly_UnderAnIdAboveEveryEarlierOne_AndListedNewestFirstAsync(IJobStore store, TimeSpan resolution)
    {
        var enqueued = await CreateJobAsync(store);
        var scheduled = (await store.CreateJobAsync(new NewJob("Nightly: export", "{}", "default", delay: TimeSpan.FromHours(1)), "node-1", Ct)).JobId;

        // Times off every resolution a store may have, in offsets other than UTC: each reads back as the same instant.
        // Names with colons, case and characters outside the BMP, and the longest launcher, read back exactly.
        var launchedAt = _at.AddTicks(1_234_567).ToOffset(TimeSpan.FromHours(2));
        var longest = string.Concat(Enumerable.Repeat("Grüße 😀 ", NewLaunch.MaxLaunchedByLength / 10)).PadRight(NewLaunch.MaxLaunchedByLength, 'é');
        NewLaunch[] launches =
        [
            Launch(LaunchKind.RunNow, enqueued, launchedBy: "  Grace Hopper  ", at: launchedAt),
            Launch(LaunchKind.Schedule, scheduled, jobName: "Nightly: export", launchedBy: "apikey:ci", at: launchedAt.AddDays(1).AddTicks(7).ToOffset(TimeSpan.FromHours(-5))),
            Recurring("weekly: report 😀", launchedBy: longest, jobName: "Bericht/Wöchentlich"),
            RunNow(enqueued, second: -86_400, launchedBy: "anonymous", jobName: new string('j', NewJob.MaxNameLength)),
        ];

        (await store.GetLaunchesAsync(100, Ct)).Should().BeEmpty("a new store holds no launch");
        var recorded = new List<LaunchInfo>();
        foreach (var launch in launches)
        {
            var id = await store.RecordLaunchAsync(launch, keep: 100, Ct);
            id.Should().BePositive("a launch's id is positive");
            if (recorded.Count > 0)
            {
                id.Should().BeGreaterThan(recorded[^1].Id, "a launch's id is above every earlier one of its namespace");
            }

            recorded.Add(Stored(id, launch));
        }

        longest.Length.Should().Be(NewLaunch.MaxLaunchedByLength);
        ShouldMatchAll(await store.GetLaunchesAsync(100, Ct), recorded, resolution, "the launches, listed");
    }

    public static async Task TheList_HoldsAtMostMaxCount_OfTheNewestAsync(IJobStore store, TimeSpan resolution)
    {
        var job = await CreateJobAsync(store);
        var recorded = new List<LaunchInfo>();
        for (var i = 0; i < 5; i++)
        {
            var launch = i % 2 == 0 ? RunNow(job, i) : Recurring($"recurring-{i}", i);
            recorded.Add(Stored(await store.RecordLaunchAsync(launch, keep: 10, Ct), launch));
        }

        foreach (var maxCount in new[] { 1, 2, 4, 5, 6, int.MaxValue })
        {
            ShouldMatchAll(await store.GetLaunchesAsync(maxCount, Ct), recorded.TakeLast(Math.Min(maxCount, recorded.Count)).ToList(), resolution,
                $"the newest {maxCount} launches");
        }
    }

    public static async Task Keep_RemovesTheOldest_AndLeavesExactlyTheNewestItKeepsAsync(IJobStore store, TimeSpan resolution)
    {
        var job = await CreateJobAsync(store);
        var model = new List<LaunchInfo>();

        async Task RecordAsync(int keep, string because)
        {
            var launch = RunNow(job, model.Count, launchedBy: $"operator-{model.Count}");
            model.Add(Stored(await store.RecordLaunchAsync(launch, keep, Ct), launch));
            if (model.Count > keep)
            {
                model.RemoveRange(0, model.Count - keep);
            }

            ShouldMatchAll(await store.GetLaunchesAsync(NewLaunch.MaxKeep, Ct), model, resolution, $"the launches after: {because}");
        }

        await RecordAsync(3, "the first launch, kept");
        await RecordAsync(3, "a second, both kept");
        await RecordAsync(3, "a third, all three kept");
        await RecordAsync(3, "a fourth removes the oldest");
        await RecordAsync(3, "a fifth removes the next oldest");
        await RecordAsync(5, "a record that keeps more removes nothing");
        await RecordAsync(5, "and the next");
        await RecordAsync(1, "a record that keeps one leaves only itself");
        await RecordAsync(NewLaunch.MaxKeep, "the most a record may keep");
        await RecordAsync(2, "two again");
    }

    public static async Task InvalidArguments_AreRefusedWithTheDocumentedException_WithoutQuotingThem_AndNothingIsStoredAsync(IJobStore store, TimeSpan resolution)
    {
        var job = await CreateJobAsync(store);
        var valid = RunNow(job);
        var kept = Stored(await store.RecordLaunchAsync(valid, keep: 10, Ct), valid);

        foreach (var keep in new[] { 0, -1, int.MinValue, NewLaunch.MaxKeep + 1, int.MaxValue })
        {
            var exception = (await FluentActions.Awaiting(() => store.RecordLaunchAsync(RunNow(job, 1), keep, Ct))
                .Should().ThrowAsync<ArgumentOutOfRangeException>("keeping {0} launches is refused", keep)).Which;
            exception.ParamName.Should().Be("keep");
        }

        foreach (var maxCount in new[] { 0, -1, int.MinValue })
        {
            var exception = (await FluentActions.Awaiting(() => store.GetLaunchesAsync(maxCount, Ct))
                .Should().ThrowAsync<ArgumentOutOfRangeException>("listing {0} launches is refused", maxCount)).Which;
            exception.ParamName.Should().Be("maxCount");
        }

        foreach (var (kind, launch, thrown, quoted) in InvalidLaunches(job))
        {
            var exception = (await FluentActions.Awaiting(() => store.RecordLaunchAsync(launch!, keep: 10, Ct))
                .Should().ThrowAsync<ArgumentException>("{0} is refused", kind)).Which;
            exception.Should().BeOfType(thrown, "{0} is refused with the documented exception", kind);
            exception.ParamName.Should().Be("launch", kind);
            if (quoted is not null)
            {
                exception.Message.Should().NotContainEquivalentOf(quoted, "the message never quotes the refused value ({0})", kind);
            }
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.RecordLaunchAsync(RunNow(job, 2), keep: 10, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => store.GetLaunchesAsync(10, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        ShouldMatchAll(await store.GetLaunchesAsync(100, Ct), [kept], resolution, "the one valid launch, after every refused or cancelled call");
    }

    public static async Task ALaunch_TouchesNoJob_AndOutlivesTheJobItNamesAsync(IJobStore store, TimeSpan resolution)
    {
        var job = await CreateJobAsync(store);
        var before = await store.GetJobAsync(job, Ct);
        var history = await store.GetJobHistoryAsync(job, Ct);
        var recurring = await store.GetRecurringJobsAsync(Ct);

        var launches = new[] { RunNow(job), Recurring("never-added", 1) };
        var recorded = new List<LaunchInfo>();
        foreach (var launch in launches)
        {
            recorded.Add(Stored(await store.RecordLaunchAsync(launch, keep: 10, Ct), launch));
        }

        (await store.GetJobAsync(job, Ct)).Should().BeEquivalentTo(before, "recording a launch of a job leaves the job as it was");
        (await store.GetJobHistoryAsync(job, Ct)).Should().BeEquivalentTo(history, "recording a launch adds nothing to its job's history");
        (await store.GetRecurringJobsAsync(Ct)).Should().BeEquivalentTo(recurring, "a recurring launch adds no recurring job");

        (await store.DeleteJobAsync(job, "operator", Ct)).Should().NotBeNull("the job is stored");
        (await store.GetJobAsync(job, Ct)).Should().BeNull("the job is deleted");
        ShouldMatchAll(await store.GetLaunchesAsync(10, Ct), recorded, resolution, "the launches, once the job they name is deleted");
    }

    public static async Task ALaunchOfA_IsNotListedInB_AndBKeepsItsOwnAsync(IJobStore a, IJobStore b, TimeSpan resolution)
    {
        var jobOfA = await CreateJobAsync(a);
        var ofA = RunNow(jobOfA, launchedBy: "operator:a");
        var keptOfA = Stored(await a.RecordLaunchAsync(ofA, keep: 10, Ct), ofA);

        (await b.GetLaunchesAsync(10, Ct)).Should().BeEmpty("B lists no launch of A");

        var jobOfB = await CreateJobAsync(b);
        var keptOfB = new List<LaunchInfo>();
        for (var i = 0; i < 3; i++)
        {
            var launch = RunNow(jobOfB, i, launchedBy: "operator:b");
            keptOfB.Add(Stored(await b.RecordLaunchAsync(launch, keep: 1, Ct), launch));
        }

        ShouldMatchAll(await a.GetLaunchesAsync(10, Ct), [keptOfA], resolution, "A's launch, which B's records keeping one leave");
        ShouldMatchAll(await b.GetLaunchesAsync(10, Ct), [keptOfB[^1]], resolution, "B's newest launch, the one its last record kept");
        keptOfB[^1].Id.Should().BeGreaterThan(keptOfB[0].Id);

        var second = Recurring("of-a", 1, launchedBy: "operator:a");
        var keptSecond = Stored(await a.RecordLaunchAsync(second, keep: 1, Ct), second);
        keptSecond.Id.Should().BeGreaterThan(keptOfA.Id, "a namespace's next launch id is above its earlier ones, whatever B recorded");
        ShouldMatchAll(await a.GetLaunchesAsync(10, Ct), [keptSecond], resolution, "A's newest launch, the one its record kept");
        ShouldMatchAll(await b.GetLaunchesAsync(10, Ct), [keptOfB[^1]], resolution, "B's launch, which A's record keeping one left");
    }

    public static async Task RecordsAtOnceFromSeveralNodes_GetIdsOfTheirOwn_AndLeaveExactlyTheNewestKeptAsync(IReadOnlyList<IJobStore> nodes, int callers, int rounds)
    {
        var store = nodes[0];
        var job = await CreateJobAsync(store);
        var seen = new HashSet<long>();
        for (var round = 0; round < rounds; round++)
        {
            // Rounds alternate between keeping fewer than the callers record and more than every launch so far.
            var keep = round % 2 == 0 ? callers / 2 : callers + 4;
            var before = (await store.GetLaunchesAsync(NewLaunch.MaxKeep, Ct)).Select(l => l.Id).ToList();

            var ids = await RaceGate.RunAsync(callers, c => nodes[c % nodes.Count].RecordLaunchAsync(RunNow(job, round, launchedBy: $"caller-{c}"), keep, Ct));

            ids.Should().OnlyHaveUniqueItems("round {0}: every record gets an id of its own", round);
            ids.Should().OnlyContain(id => id > 0 && !seen.Contains(id), "round {0}: no id is given twice", round);
            ids.Should().OnlyContain(id => before.Count == 0 || id > before.Max(), "round {0}: every id is above those recorded before the round", round);
            seen.UnionWith(ids);

            var expected = before.Concat(ids).OrderDescending().Take(Math.Min(before.Count + callers, keep)).ToList();
            var after = await store.GetLaunchesAsync(NewLaunch.MaxKeep, Ct);
            after.Select(l => l.Id).Should().Equal(expected, "round {0}: exactly the newest {1} launches remain, newest first", round, keep);
            foreach (var launch in after.Where(l => ids.Contains(l.Id)))
            {
                launch.LaunchedBy.Should().Be($"caller-{Array.IndexOf(ids, launch.Id)}", "round {0}: each id names the record that answered it", round);
            }
        }
    }

    /// <summary>
    /// A seeded run of records keeping between one and six launches and of lists of between one and eight, each checked
    /// against a model and followed by a read of every launch; <paramref name="seen"/> counts each of <see cref="Moves"/>.
    /// </summary>
    public static async Task RandomRunAsync(IJobStore store, TimeSpan resolution, Random random, int steps, IDictionary<string, int> seen)
    {
        var job = await CreateJobAsync(store);
        var model = new List<LaunchInfo>();

        void Saw(string move) => seen[move] = seen.TryGetValue(move, out var count) ? count + 1 : 1;

        for (var step = 0; step < steps; step++)
        {
            if (random.Next(3) < 2)
            {
                var keep = random.Next(1, 7);
                var launch = random.Chance() ? RunNow(job, step, $"operator-{random.Next(3)}") : Recurring($"recurring-{random.Next(4)}", step);
                var id = await store.RecordLaunchAsync(launch, keep, Ct);
                if (model.Count > 0)
                {
                    id.Should().BeGreaterThan(model[^1].Id, "step {0}: a launch's id is above every earlier one", step);
                }

                model.Add(Stored(id, launch));
                var removed = model.Count > keep;
                if (removed)
                {
                    model.RemoveRange(0, model.Count - keep);
                }

                Saw(removed ? "record removed" : "record kept all");
            }
            else
            {
                var maxCount = random.Next(1, 9);
                var expected = model.TakeLast(Math.Min(maxCount, model.Count)).ToList();
                ShouldMatchAll(await store.GetLaunchesAsync(maxCount, Ct), expected, resolution, $"step {step}: the newest {maxCount} launches");
                Saw(maxCount < model.Count ? "list limited" : "list all");
            }

            ShouldMatchAll(await store.GetLaunchesAsync(NewLaunch.MaxKeep, Ct), model, resolution, $"the launches after step {step}");
        }
    }

    private static LaunchInfo Stored(long id, NewLaunch launch) => new()
    {
        Id = id,
        Kind = launch.Kind,
        JobName = launch.JobName,
        JobId = launch.JobId,
        RecurringJobName = launch.RecurringJobName,
        LaunchedBy = launch.LaunchedBy,
        LaunchedAt = launch.LaunchedAt,
    };

    /// <summary>Every field as expected, the time within the store's resolution of the instant given.</summary>
    private static void ShouldMatch(LaunchInfo read, LaunchInfo expected, TimeSpan resolution, string what)
    {
        (read.Id, read.Kind, read.JobName, read.JobId, read.RecurringJobName, read.LaunchedBy).Should()
            .Be((expected.Id, expected.Kind, expected.JobName, expected.JobId, expected.RecurringJobName, expected.LaunchedBy), "{0} reads back as recorded", what);
        read.LaunchedAt.Should().BeCloseTo(expected.LaunchedAt, resolution, "{0} keeps its launch time", what);
    }

    /// <summary>The launches listed are exactly the ones expected, given oldest first, newest first, each matching.</summary>
    private static void ShouldMatchAll(IReadOnlyList<LaunchInfo> read, IReadOnlyList<LaunchInfo> expected, TimeSpan resolution, string what)
    {
        var newestFirst = expected.Reverse().ToList();
        read.Select(l => l.Id).Should().Equal(newestFirst.Select(l => l.Id), "{0} are listed, newest first", what);
        for (var i = 0; i < newestFirst.Count; i++)
        {
            ShouldMatch(read[i], newestFirst[i], resolution, $"{what}: launch {newestFirst[i].Id}");
        }
    }

    /// <summary>Launches no store can keep, each named by what is wrong with it and what it is refused with; the text a message must not hold.</summary>
    private static IReadOnlyList<(string Kind, NewLaunch? Launch, Type Thrown, string? Quoted)> InvalidLaunches(JobId job)
    {
        NewLaunch Now(string? jobName = JobName, string? launchedBy = Launcher, JobId? jobId = null, string? recurringJobName = null) =>
            Launch(LaunchKind.RunNow, jobId ?? job, recurringJobName, jobName, launchedBy);
        NewLaunch Added(string? recurringJobName) => Launch(LaunchKind.Recurring, recurringJobName: recurringJobName);

        return
        [
            ("no launch", null, typeof(ArgumentNullException), null),
            ("a null job name", Now(jobName: null), typeof(ArgumentNullException), null),
            ("a null launcher", Now(launchedBy: null), typeof(ArgumentNullException), null),
            ("kind 3", Launch((LaunchKind)3, job), typeof(ArgumentOutOfRangeException), null),
            ("kind -1", Launch((LaunchKind)(-1), job), typeof(ArgumentOutOfRangeException), null),
            ("a run-now launch without a job id", Launch(LaunchKind.RunNow), typeof(ArgumentException), null),
            ("a scheduled launch without a job id", Launch(LaunchKind.Schedule), typeof(ArgumentException), null),
            ("a run-now launch with a recurring job name", Now(recurringJobName: "weekly"), typeof(ArgumentException), null),
            ("a scheduled launch with a recurring job name", Launch(LaunchKind.Schedule, job, "weekly"), typeof(ArgumentException), null),
            ("a recurring launch with a job id", Launch(LaunchKind.Recurring, job, "weekly"), typeof(ArgumentException), null),
            ("a recurring launch without a recurring job name", Added(null), typeof(ArgumentException), null),
            ("a job id of a form no store gives", Now(jobId: new JobId("never-" + Marker)), typeof(ArgumentException), Marker),
            ("an empty job name", Now(jobName: string.Empty), typeof(ArgumentException), null),
            ("a job name too long", Now(jobName: Marker + new string('j', NewJob.MaxNameLength + 1 - Marker.Length)), typeof(ArgumentException), Marker),
            ("a job name with a control character", Now(jobName: Marker + "\tx"), typeof(ArgumentException), Marker),
            ("a job name with white space at its end", Now(jobName: Marker + " "), typeof(ArgumentException), Marker),
            ("an empty recurring job name", Added(string.Empty), typeof(ArgumentException), null),
            ("a recurring job name too long", Added(Marker + new string('r', NewJob.MaxNameLength + 1 - Marker.Length)), typeof(ArgumentException), Marker),
            ("a recurring job name with a NUL character", Added(Marker + (char)0 + "x"), typeof(ArgumentException), Marker),
            ("an empty launcher", Now(launchedBy: string.Empty), typeof(ArgumentException), null),
            ("a launcher too long", Now(launchedBy: Marker + new string('l', NewLaunch.MaxLaunchedByLength + 1 - Marker.Length)), typeof(ArgumentException), Marker),
            ("a launcher with a NUL character", Now(launchedBy: Marker + (char)0 + "x"), typeof(ArgumentException), Marker),
            ("a launcher with an unpaired surrogate", Now(launchedBy: Marker + (char)0xD800), typeof(ArgumentException), Marker),
        ];
    }
}
