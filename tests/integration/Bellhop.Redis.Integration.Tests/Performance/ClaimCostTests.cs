using System.Globalization;
using System.Text;
using Bellhop.Jobs;
using Bellhop.Redis.Storage;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.Performance;

/// <summary>
/// The claim's and the completion's cost per job does not grow with the backlog: with 10,000 jobs enqueued over several
/// queues and priorities, claims and completions send no more commands, and their scripts run no more, than
/// with 2,000. A claim reads the heads of the ready lists, a window at a time, so the backlog behind the heads is never
/// read. The commands are the ones MONITOR recorded for the test's store.
/// </summary>
public sealed class ClaimCostTests(RedisServer server) : RedisTest(server)
{
    private const int _smallBacklog = 2_000;
    private const int _largeBacklog = 10_000;
    private const int _calls = 20;
    private const int _warm = 5;

    // A duty of the generation marker that falls due during the measured calls runs once, not once a call: five commands
    // of a kind over the 20 calls cover it, and a cost that grows with the backlog adds at least one a call.
    private const long _slack = 5;

    private const string _rangeEntries = "entries the LRANGE reads ask for";
    private static readonly string[] _queues = ["q1", "q2", "q3"];

    [Fact]
    [Trait("Req", "NFR-7")]
    [Trait("Req", "TECH-70")]
    public async Task ClaimingAndCompletingAJob_With10000JobsEnqueued_RunsNoMoreCommandsThanWith2000()
    {
        var store = Scope.CreateStore();
        await EnqueueAsync(store, _smallBacklog);
        var small = await MeasureAsync(store);
        await EnqueueAsync(store, _largeBacklog - await Server.AdminDatabase.SortedSetLengthAsync(store.Keys.State(JobState.Enqueued)));
        (await Server.AdminDatabase.SortedSetLengthAsync(store.Keys.State(JobState.Enqueued))).Should().Be(_largeBacklog);
        var large = await MeasureAsync(store);

        var report = new StringBuilder().AppendLine(CultureInfo.InvariantCulture, $"over {_calls} claims and completions:");
        var grown = new List<string>();
        foreach (var command in small.Keys.Union(large.Keys).Order(StringComparer.Ordinal))
        {
            var (before, after) = (small.GetValueOrDefault(command), large.GetValueOrDefault(command));
            report.AppendLine(CultureInfo.InvariantCulture, $"  {command}: {before} at {_smallBacklog}, {after} at {_largeBacklog}");
            if (after > before + _slack)
            {
                grown.Add(command);
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
        string.Join(", ", grown).Should().BeEmpty("a claim reads the heads of the ready lists, a window at a time, whatever the backlog:{0}{1}", Environment.NewLine, report);
        small[_rangeEntries].Should().BePositive("the claims read the ready lists");
    }

    /// <summary>
    /// Enqueues <paramref name="count"/> jobs through the store, 1,000 a call, spread over q1 to q3 and priorities 0, 5
    /// and 10.
    /// </summary>
    private static async Task EnqueueAsync(RedisJobStore store, long count)
    {
        for (var created = 0L; created < count; created += 1_000)
        {
            var jobs = new List<NewJob>();
            for (var i = created; i < Math.Min(count, created + 1_000); i++)
            {
                jobs.Add(new NewJob("PlainJob", "{}", _queues[(int)(i % 3)], priority: (int)(i / 3 % 3) * 5));
            }

            await store.CreateJobsAsync(jobs, "client", Ct);
        }
    }

    /// <summary>
    /// Claims and completes a few jobs, then records <see cref="_calls"/> claims and completions: how many of each command
    /// the store sent and its scripts ran, and how many entries its LRANGE reads asked for.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, long>> MeasureAsync(RedisJobStore store)
    {
        var claim = new JobClaim("node-a", _queues, ["PlainJob"], TimeSpan.FromMinutes(5));
        await ClaimAndCompleteAsync(store, claim, _warm);
        var lines = await CallRecording.RecordAsync(Scope, () => ClaimAndCompleteAsync(store, claim, _calls));

        var commands = lines.Select(l => l.Line).Where(l => !RecordingChecks.IsConnectionManagement(l)).ToList();
        commands.Where(l => l.Command == "LRANGE").Should().OnlyContain(l => long.Parse(l.Arguments[3], CultureInfo.InvariantCulture) >= 0, "every read of a ready list is bounded");
        var counts = commands.GroupBy(l => l.Command, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal);
        counts[_rangeEntries] = commands
            .Where(l => l.Command == "LRANGE")
            .Sum(l => long.Parse(l.Arguments[3], CultureInfo.InvariantCulture) - long.Parse(l.Arguments[2], CultureInfo.InvariantCulture) + 1);
        return counts;
    }

    private static async Task ClaimAndCompleteAsync(RedisJobStore store, JobClaim claim, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var claimed = await store.ClaimJobAsync(claim, Ct);
            claimed.Should().NotBeNull();
            (await store.EndRunAsync(claimed!.Job.Id, claimed.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        }
    }
}
