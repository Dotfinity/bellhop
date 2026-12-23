using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// The validity window over seeded random runs: random schedules, windows with either bound or both, misfire and overlap
/// policies, a job defined in code or at runtime, and two worker nodes triggering at once at each instant of the
/// schedule, every trigger on time, so an instant's due time and the time its occurrence is created coincide. The job is
/// paused and resumed at random in the same run.
/// </summary>
public sealed class ValidityWindowProperties
{
    private const string _name = "windowed";

    private static readonly string[] _schedules =
        ["*/10 * * * *", "0 * * * *", "15 */2 * * *", "30 3 * * *", "0 9 * * 1-5", "@every 00:25:00", "@every 01:10:00", "@every 03:00:00"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "INV-201")]
    [Trait("Req", "INV-203")]
    [Trait("Req", "TECH-12")]
    public async Task TwoNodesTriggeringOnTime_NeverCreateAnOccurrenceOnScheduleBeforeActiveFromOrAfterActiveUntil_OrWhilePaused()
    {
        var reached = new Dictionary<string, int> { ["before"] = 0, ["inside"] = 0, ["after"] = 0, ["paused"] = 0 };
        await RandomCases.ForAllAsync(60, async random =>
        {
            var start = At(2026, random.Next(1, 13), random.Next(1, 29), random.Next(24), random.Next(60));
            var scheduleText = random.Pick(_schedules);
            var schedule = Schedule.Parse(scheduleText);
            var (from, until) = RandomWindow(random, start);
            var misfire = random.Pick([MisfirePolicy.RunOnce, MisfirePolicy.Skip, MisfirePolicy.RunAll]);
            var options = new RecurringJobOptions
            {
                MisfirePolicy = misfire,
                MaxRunAllOccurrences = misfire == MisfirePolicy.RunAll ? random.Next(1, 4) : 1,
                OverlapPolicy = random.Pick([OverlapPolicy.Allow, OverlapPolicy.Skip, OverlapPolicy.Queue]),
                ActiveFrom = from,
                ActiveUntil = until,
            };
            var inCode = random.Chance();
            var clock = new ManualClock(start);
            IJobStore store = new InMemoryJobStore(clock);
            var release = inCode ? new Release((_name, schedule, null, options)) : new Release();
            var nodes = new[] { release.Writers(store), release.Writers(store) };
            if (inCode)
            {
                await release.Reconciler().ReconcileAtStartAsync(store, Ct);
            }
            else
            {
                await nodes[0].Manager.AddAsync<PlainJob>(_name, scheduleText, options: options, ct: Ct);
            }

            var run = $"\"{scheduleText}\" {(inCode ? "in code" : "at runtime")}, from {from:O} until {until:O}, {misfire}, {options.OverlapPolicy}";
            var expected = new List<DateTimeOffset>();
            var paused = false;
            for (var step = 0; step < 40; step++)
            {
                if (Schedule.NextOccurrence(schedule, clock.Now, TimeZoneInfo.Utc) is not { } instant)
                {
                    break;
                }

                var because = $"{run}, step {step} at {instant:O}{(paused ? " (paused)" : string.Empty)}";
                clock.Now = instant;
                await TriggerAtOnceAsync(nodes);

                var inWindow = (from is null || instant >= from) && (until is null || instant <= until);
                reached[paused ? "paused" : !inWindow ? (instant < from ? "before" : "after") : "inside"]++;
                if (!paused && inWindow)
                {
                    expected.Add(instant);
                }

                var occurrences = (await store.AllOccurrencesAsync(_name, Ct)).Select(o => o.ScheduledFor).ToList();
                occurrences.Should().NotContain(o => from != null && o < from, because);
                occurrences.Should().NotContain(o => until != null && o > until, because);
                occurrences.Should().Equal(expected, $"{because}: one occurrence for each instant in the window the job was active at, by INV-201 none while paused");

                var stored = (await store.RecurringAsync(_name))!;
                if (!paused && until is { } end && instant >= end)
                {
                    stored.NextRunAt.Should().BeNull($"{because}: the window has ended");
                }

                if (random.Next(5) == 0)
                {
                    var manager = random.Pick(nodes).Manager;
                    (await (paused ? manager.ResumeAsync(_name, Ct) : manager.PauseAsync(_name, Ct))).Should().BeTrue(because);
                    paused = !paused;
                }
            }
        });

        reached.Should().AllSatisfy(r => r.Value.Should().BeGreaterThan(50, $"the runs must often reach instants {r.Key} the window"));
    }

    /// <summary>A window with no bound, one or both, of whole seconds near <paramref name="start"/>.</summary>
    private static (DateTimeOffset? From, DateTimeOffset? Until) RandomWindow(Random random, DateTimeOffset start)
    {
        DateTimeOffset? from = random.Next(5) == 0 ? null : start.AddSeconds(random.Next(-3600, 3600 * 8));
        DateTimeOffset? until = random.Next(5) == 0 ? null : (from ?? start).AddSeconds(random.Next(0, 3600 * 12));
        return (from, until);
    }

    /// <summary>A trigger pass of each node, started together, so their reads and writes interleave.</summary>
    private static async Task TriggerAtOnceAsync(RecurringWriters[] nodes)
    {
        using var barrier = new Barrier(nodes.Length);
        await Task.WhenAll(nodes.Select(node => Task.Run(
            async () =>
            {
                barrier.SignalAndWait(Ct);
                await node.TriggerAsync(Ct);
            },
            Ct)));
    }
}
