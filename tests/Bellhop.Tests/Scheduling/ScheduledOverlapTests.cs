using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Scheduled occurrences go through the same overlap decisions as trigger now's, in the trigger's own write: the
/// scenarios of a job that runs every minute while an earlier run is still processing.
/// </summary>
public sealed class ScheduledOverlapTests
{
    private const string Job = "every-minute";

    private static readonly DateTimeOffset Ten = At(2026, 11, 10, 10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-201")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "INV-204")]
    public async Task UnderSkip_AMinutesTriggerWhileTheEarlierRunProcesses_IsSkipped_AndEnqueuesNothing()
    {
        await using var scheduler = await Schedulers.StartAsync(Ten.AddMinutes(-1));
        await scheduler.AddAsync(Job, "* * * * *", Ten, overlap: OverlapPolicy.Skip);
        await scheduler.PollAtAsync(Ten.AddSeconds(1));
        var at1000 = (await scheduler.OccurrencesAsync(Job)).Single();
        await ClaimAsync(scheduler, at1000.JobId!);
        var jobs = (await KeyHolders.AllJobsAsync(scheduler.Memory)).Count;

        await scheduler.PollAtAsync(Ten.AddMinutes(1).AddSeconds(1));

        var at1001 = (await scheduler.OccurrencesAsync(Job))[^1];
        (at1001.ScheduledFor, at1001.State, at1001.SkipReason).Should().Be((Ten.AddMinutes(1), RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap));
        (await KeyHolders.AllJobsAsync(scheduler.Memory)).Should().HaveCount(jobs, "no second job was enqueued");
        Processing(scheduler).Should().Equal(at1000.JobId!);
    }

    [Fact]
    [Trait("Req", "SCN-210")]
    [Trait("Req", "REQ-223")]
    [Trait("Req", "REQ-235")]
    [Trait("Req", "INV-204")]
    public async Task UnderQueue_OneOccurrenceWaits_AndTheNextIsSkippedAsQueueFull_WhileTheEarlierRunProcesses()
    {
        await using var scheduler = await Schedulers.StartAsync(Ten.AddMinutes(-1));
        await scheduler.AddAsync(Job, "* * * * *", Ten, overlap: OverlapPolicy.Queue);
        await scheduler.PollAtAsync(Ten.AddSeconds(1));
        var at1000 = (await scheduler.OccurrencesAsync(Job)).Single();
        await ClaimAsync(scheduler, at1000.JobId!);

        await scheduler.PollAtAsync(Ten.AddMinutes(1).AddSeconds(1));
        await scheduler.PollAtAsync(Ten.AddMinutes(2).AddSeconds(1));

        (await scheduler.OccurrencesAsync(Job)).Select(o => (o.ScheduledFor, o.State, o.SkipReason)).Should().Equal(
            (Ten, RecurringOccurrenceState.Started, (RecurringOccurrenceSkipReason?)null),
            (Ten.AddMinutes(1), RecurringOccurrenceState.Waiting, null),
            (Ten.AddMinutes(2), RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull));
        Processing(scheduler).Should().Equal(at1000.JobId!);
    }

    [Fact]
    [Trait("Req", "SCN-213")]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-235")]
    [Trait("Req", "INV-204")]
    public async Task AWaitingOccurrence_IsNeverOvertaken_ByATriggerThatComesBeforeItStarts()
    {
        await using var scheduler = await Schedulers.StartAsync(Ten.AddMinutes(-1));
        await scheduler.AddAsync(Job, "* * * * *", Ten, overlap: OverlapPolicy.Queue);
        await scheduler.PollAtAsync(Ten.AddSeconds(1));
        var at1000 = (await scheduler.OccurrencesAsync(Job)).Single();
        var token = await ClaimAsync(scheduler, at1000.JobId!);
        await scheduler.PollAtAsync(Ten.AddMinutes(1).AddSeconds(1));

        // The waiting start does not get there before the 10:02 trigger.
        scheduler.Node.Store.WaitingStartFailure = new TimeoutException("the waiting start is slow");
        scheduler.StoreClock.Now = Ten.AddMinutes(1).AddSeconds(50);
        (await scheduler.Store.MarkJobSucceededAsync(at1000.JobId!, token.LeaseToken, "node-x", null, Ct)).Should().NotBeNull();
        await scheduler.PollAtAsync(Ten.AddMinutes(2).AddSeconds(1));
        scheduler.Node.Store.WaitingStartFailure = null;
        await scheduler.Node.RunPromotionAsync();

        var occurrences = await scheduler.OccurrencesAsync(Job);
        occurrences.Select(o => (o.ScheduledFor, o.State, o.SkipReason)).Should().Equal(
            (Ten, RecurringOccurrenceState.Started, (RecurringOccurrenceSkipReason?)null),
            (Ten.AddMinutes(1), RecurringOccurrenceState.Started, null),
            (Ten.AddMinutes(2), RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull));
        await ClaimAsync(scheduler, occurrences[1].JobId!);
        Processing(scheduler).Should().Equal(occurrences[1].JobId!);
    }

    private static async Task<ClaimedJob> ClaimAsync(Schedulers scheduler, JobId id)
    {
        var job = scheduler.Memory.Job(id);
        var claimed = await scheduler.Store.ClaimJobAsync(new JobClaim("node-x", [job.Queue], [job.Name], TimeSpan.FromHours(1)), Ct);
        claimed!.Job.Id.Should().Be(id);
        return claimed;
    }

    /// <summary>The ids of the job's occurrences' jobs that are processing.</summary>
    private static IReadOnlyList<JobId> Processing(Schedulers scheduler) =>
        [.. scheduler.Store.GetOccurrencesAsync(Job, Ct).GetAwaiter().GetResult()
            .Where(o => o.JobId is not null && scheduler.Memory.Job(o.JobId).State == JobState.Processing)
            .Select(o => o.JobId!)];
}
