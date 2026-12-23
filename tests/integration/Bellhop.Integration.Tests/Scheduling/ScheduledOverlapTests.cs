using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Scheduled occurrences go through the same overlap decisions as trigger now's, in the trigger's own write: the
/// scenarios of a job that runs every minute while an earlier run is still processing.
/// </summary>
public sealed class ScheduledOverlapTests
{
    private const string _job = "every-minute";

    private static readonly DateTimeOffset _ten = At(2026, 11, 10, 10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-201")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "INV-204")]
    public async Task UnderSkip_AMinutesTriggerWhileTheEarlierRunProcesses_IsSkipped_AndEnqueuesNothing()
    {
        await using var scheduler = await Schedulers.StartAsync(_ten.AddMinutes(-1));
        await scheduler.AddAsync(_job, "* * * * *", _ten, overlap: OverlapPolicy.Skip);
        await scheduler.PollAtAsync(_ten.AddSeconds(1));
        var at1000 = (await scheduler.OccurrencesAsync(_job)).Single();
        await ClaimAsync(scheduler, at1000.JobId!);
        var jobs = (await KeyHolders.AllJobsAsync(scheduler.Memory)).Count;

        await scheduler.PollAtAsync(_ten.AddMinutes(1).AddSeconds(1));

        var at1001 = (await scheduler.OccurrencesAsync(_job))[^1];
        (at1001.ScheduledFor, at1001.State, at1001.SkipReason).Should().Be((_ten.AddMinutes(1), RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap));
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
        await using var scheduler = await Schedulers.StartAsync(_ten.AddMinutes(-1));
        await scheduler.AddAsync(_job, "* * * * *", _ten, overlap: OverlapPolicy.Queue);
        await scheduler.PollAtAsync(_ten.AddSeconds(1));
        var at1000 = (await scheduler.OccurrencesAsync(_job)).Single();
        await ClaimAsync(scheduler, at1000.JobId!);

        await scheduler.PollAtAsync(_ten.AddMinutes(1).AddSeconds(1));
        await scheduler.PollAtAsync(_ten.AddMinutes(2).AddSeconds(1));

        (await scheduler.OccurrencesAsync(_job)).Select(o => (o.ScheduledFor, o.State, o.SkipReason)).Should().Equal(
            (_ten, RecurringOccurrenceState.Started, (RecurringOccurrenceSkipReason?)null),
            (_ten.AddMinutes(1), RecurringOccurrenceState.Waiting, null),
            (_ten.AddMinutes(2), RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull));
        Processing(scheduler).Should().Equal(at1000.JobId!);
    }

    [Fact]
    [Trait("Req", "SCN-213")]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-235")]
    [Trait("Req", "INV-204")]
    public async Task AWaitingOccurrence_IsNeverOvertaken_ByATriggerThatComesBeforeItStarts()
    {
        await using var scheduler = await Schedulers.StartAsync(_ten.AddMinutes(-1));
        await scheduler.AddAsync(_job, "* * * * *", _ten, overlap: OverlapPolicy.Queue);
        await scheduler.PollAtAsync(_ten.AddSeconds(1));
        var at1000 = (await scheduler.OccurrencesAsync(_job)).Single();
        var token = await ClaimAsync(scheduler, at1000.JobId!);
        await scheduler.PollAtAsync(_ten.AddMinutes(1).AddSeconds(1));

        // The waiting start does not get there before the 10:02 trigger.
        scheduler.Node.Store.WaitingStartFailure = new TimeoutException("the waiting start is slow");
        scheduler.StoreClock.Now = _ten.AddMinutes(1).AddSeconds(50);
        (await scheduler.Store.EndRunAsync(at1000.JobId!, token.LeaseToken, "node-x", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        await scheduler.PollAtAsync(_ten.AddMinutes(2).AddSeconds(1));
        scheduler.Node.Store.WaitingStartFailure = null;
        await scheduler.Node.RunPromotionAsync();

        var occurrences = await scheduler.OccurrencesAsync(_job);
        occurrences.Select(o => (o.ScheduledFor, o.State, o.SkipReason)).Should().Equal(
            (_ten, RecurringOccurrenceState.Started, (RecurringOccurrenceSkipReason?)null),
            (_ten.AddMinutes(1), RecurringOccurrenceState.Started, null),
            (_ten.AddMinutes(2), RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.QueueFull));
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
        [.. scheduler.Store.AllOccurrencesAsync(_job, Ct).GetAwaiter().GetResult()
            .Where(o => o.JobId is not null && scheduler.Memory.Job(o.JobId).State == JobState.Processing)
            .Select(o => o.JobId!)];
}
