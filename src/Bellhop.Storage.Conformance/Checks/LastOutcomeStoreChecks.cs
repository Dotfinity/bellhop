using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.RecurringStore;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A recurring job's last outcome, checked the same way on every store: recorded in the same write as what caused it, an
/// occurrence's job that succeeds, is dead-lettered or is cancelled by whichever call, or an occurrence that is skipped,
/// and changed by nothing else, an operator's requeue and delete of the job included.
/// </summary>
internal static class LastOutcomeStoreChecks
{
    private const string _name = "sync-crm";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task AnOccurrencesJobThatEnds_RecordsItsOutcome_WithTheOccurrenceAndJob_InTheWriteThatEndsItAsync(
        RecurringStore store, string ending, RecurringJobOutcomeKind kind)
    {
        var policy = ending.Contains("CancelPrevious", StringComparison.Ordinal) ? OverlapPolicy.CancelPrevious : OverlapPolicy.Skip;
        var attempts = ending.Contains("no attempt left", StringComparison.Ordinal) ? 1 : 3;
        var decision = await store.TriggerAsync(Occurrence(_name, policy, maxAttempts: attempts));
        var id = decision.Job!.Id;
        await store.PassTimeAsync(TimeSpan.FromMinutes(7));

        await EndAsync(store, id, ending, policy);

        var end = (await store.HistoryAsync(id))[^1];
        end.To.Should().BeOneOf(JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled);
        (await store.LastOutcomeAsync(_name)).Should().Be(new RecurringJobOutcome
        {
            Kind = kind,
            OccurrenceId = decision.Occurrence.Id,
            ScheduledFor = (await store.OccurrencesAsync(_name))[0].ScheduledFor,
            JobId = id,
            At = end.At,
        });
    }

    public static async Task AnOccurrenceSkippedByItsOverlapPolicy_RecordsTheSkip_WithItsReasonAsync(
        RecurringStore store, OverlapPolicy policy, RecurringOccurrenceSkipReason reason)
    {
        await store.StartedAsync(_name, policy, JobState.Processing);
        if (policy == OverlapPolicy.Queue)
        {
            await store.CreateAsync(_name, policy);
        }

        await store.PassTimeAsync(TimeSpan.FromMinutes(2));
        var (skipped, window) = await store.TimedAsync(() => store.CreateAsync(_name, policy));

        var last = await store.LastOutcomeAsync(_name);
        last.Should().NotBeNull();
        last.Should().Be(new RecurringJobOutcome
        {
            Kind = RecurringJobOutcomeKind.Skipped,
            OccurrenceId = skipped.Occurrence.Id,
            ScheduledFor = skipped.Occurrence.ScheduledFor,
            SkipReason = reason,
            At = last!.At,
        });
        last.At.Should().BeOnOrAfter(window.Earliest).And.BeOnOrBefore(window.Latest, "the skip is recorded at the time of the decision");
    }

    public static async Task AJobThatRunsFailsAndWaitsForItsRetryOrBecomesUnroutable_LeavesTheLastOutcomeAsItWasAsync(RecurringStore store, JobState state)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Succeeded);
        var later = await store.StartedAsync(_name, OverlapPolicy.Allow);
        await store.PassUnroutableWaitAsync();
        var before = await store.LastOutcomeAsync(_name);

        if (state == JobState.Unroutable)
        {
            await store.MarkUnroutableAsync(later);
        }
        else
        {
            await store.MoveAsync(later, state);
        }

        before!.JobId.Should().Be(earlier);
        (await store.LastOutcomeAsync(_name)).Should().Be(before, "a job {0} has no outcome", state);
    }

    public static async Task ALaterOutcome_ReplacesTheEarlierOneAsync(RecurringStore store)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Succeeded);
        var succeeded = (await store.LastOutcomeAsync(_name))!;
        await store.PassTimeAsync(TimeSpan.FromHours(1));

        var second = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.DeadLettered);

        (succeeded.Kind, succeeded.JobId).Should().Be((RecurringJobOutcomeKind.Succeeded, (JobId?)first));
        var last = (await store.LastOutcomeAsync(_name))!;
        (last.Kind, last.JobId, last.At).Should().Be((RecurringJobOutcomeKind.DeadLettered, (JobId?)second, (await store.HistoryAsync(second))[^1].At));
    }

    public static async Task UnderAllow_TheLastOutcome_IsTheOneRecordedLast_EvenWhenAnEarlierOccurrencesJobEndsAfterALaterOnesAsync(RecurringStore store)
    {
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Processing);
        var later = await store.StartedAsync(_name, OverlapPolicy.Allow);
        var occurrences = await store.OccurrencesAsync(_name);

        await store.MoveAsync(later, JobState.Succeeded);
        (await store.LastOutcomeAsync(_name))!.OccurrenceId.Should().Be(occurrences[1].Id);
        await store.PassTimeAsync(TimeSpan.FromMinutes(5));
        await store.MoveAsync(earlier, JobState.DeadLettered);

        var last = (await store.LastOutcomeAsync(_name))!;
        (last.Kind, last.OccurrenceId, last.JobId, last.At).Should().Be(
            (RecurringJobOutcomeKind.DeadLettered, occurrences[0].Id, (JobId?)earlier, (await store.HistoryAsync(earlier))[^1].At),
            "the earlier occurrence's outcome came last, and says which occurrence it was");
    }

    public static async Task ARequeuedJob_LeavesTheOutcomeUntilItEndsAgain_ThenRecordsTheNewOneAsync(RecurringStore store, JobState ended)
    {
        var id = await store.StartedAsync(_name, OverlapPolicy.Skip, ended);
        var before = await store.LastOutcomeAsync(_name);

        (await store.Store.RequeueJobAsync(id, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);

        before.Should().NotBeNull();
        (await store.LastOutcomeAsync(_name)).Should().Be(before, "a requeue is not an outcome");
        await store.PassTimeAsync(TimeSpan.FromMinutes(1));
        await store.MoveAsync(id, JobState.Succeeded);
        var last = (await store.LastOutcomeAsync(_name))!;
        (last.Kind, last.JobId, last.At).Should().Be((RecurringJobOutcomeKind.Succeeded, (JobId?)id, (await store.HistoryAsync(id))[^1].At));
    }

    public static async Task ADeletedJob_KeepsTheOutcomeItRecordedAsync(RecurringStore store)
    {
        var id = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.DeadLettered);
        var before = await store.LastOutcomeAsync(_name);

        (await store.Store.DeleteJobAsync(id, "operator", Ct)).Should().NotBeNull();

        before.Should().NotBeNull();
        (await store.LastOutcomeAsync(_name)).Should().Be(before);
    }

    public static async Task TheLastOutcome_BelongsToTheName_SoItOutlivesARemovalAndANewJobOfTheNameAsync(RecurringStore store)
    {
        await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Succeeded);
        var before = await store.LastOutcomeAsync(_name);

        (await store.Store.ReplaceRecurringAsync(await store.RecurringAsync(_name), null, Ct)).Should().BeTrue();
        (await store.Store.AddRecurringJobAsync(Definition(_name), Ct)).Should().BeTrue();

        before.Should().NotBeNull();
        (await store.LastOutcomeAsync(_name)).Should().Be(before);
    }

    public static async Task AJobThatNoOccurrenceEnqueued_RecordsNoOutcome_EvenInAQueueNamedAfterTheRecurringJobAsync(RecurringStore store)
    {
        var id = (await store.Store.CreateJobAsync(new NewJob("PlainJob", "{}", _name), "client", Ct)).JobId;

        await store.MoveAsync(id, JobState.Succeeded);

        (await store.LastOutcomeAsync(_name)).Should().BeNull();
    }

    public static async Task ANameWithNoOutcome_ReadsNull_AndTheReadChecksItsArgumentsAsync(RecurringStore store)
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        (await store.LastOutcomeAsync("never-triggered")).Should().BeNull();
        await FluentActions.Awaiting(() => store.Store.GetLastOutcomesAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.Store.GetLastOutcomesAsync([_name], cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>Ends job <paramref name="id"/>, which is enqueued, the way <paramref name="ending"/> says.</summary>
    private static async Task EndAsync(RecurringStore store, JobId id, string ending, OverlapPolicy policy)
    {
        switch (ending)
        {
            case "succeeds":
                await store.MoveAsync(id, JobState.Succeeded);
                break;
            case "fails for the last time":
                await store.MoveAsync(id, JobState.DeadLettered);
                break;
            case "times out with no attempt left":
                var token = (await store.ClaimAsync(id)).LeaseToken;
                (await store.Store.EndRunAsync(id, token, Worker, RunOutcome.Failed(ConformanceJobs.Failure, null, JobTransitionReason.Timeout), Ct)).Should().NotBeNull();
                break;
            case "loses its lease with no attempt left":
                await store.ClaimAsync(id);
                await store.LoseLeaseAsync(id, JobState.DeadLettered);
                break;
            case "is cancelled while enqueued":
                await store.MoveAsync(id, JobState.Cancelled);
                break;
            case "is cancelled while failed":
                await store.MoveAsync(id, JobState.Failed);
                await store.MoveAsync(id, JobState.Cancelled);
                break;
            case "is cancelled while processing":
                await store.MoveAsync(id, JobState.Processing);
                await store.MoveAsync(id, JobState.Cancelled);
                break;
            case "loses its lease while its cancellation is requested":
                await store.ClaimAsync(id);
                await store.Store.CancelJobAsync(id, "operator", Ct);
                await store.LoseLeaseAsync(id, JobState.Cancelled);
                break;
            case "is cancelled by a later occurrence under CancelPrevious":
                (await store.TriggerAsync(Occurrence(_name, policy))).Cancellations.Should().ContainSingle();
                break;
            case "is superseded by a later occurrence":
                await store.MoveAsync(id, JobState.Unroutable);
                (await store.TriggerAsync(Occurrence(_name, policy))).Cancellations.Should().ContainSingle();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(ending), ending, "Not an ending the checks make.");
        }
    }
}
