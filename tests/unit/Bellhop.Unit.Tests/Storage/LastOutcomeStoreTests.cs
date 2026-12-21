using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Tests.TestSupport.OccurrenceStore;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store recording a recurring job's last outcome in the same write as what caused it: an occurrence's
/// job that succeeds, is dead-lettered or is cancelled, by whichever call, and an occurrence that is skipped; and nothing
/// else changing it, an operator's requeue and delete of the job included.
/// </summary>
public sealed class LastOutcomeStoreTests
{
    private const string _name = "sync-crm";

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every way an occurrence's job can end with an outcome, and the outcome it records.</summary>
    public static TheoryData<string, RecurringJobOutcomeKind> Endings => new()
    {
        { "succeeds", RecurringJobOutcomeKind.Succeeded },
        { "fails for the last time", RecurringJobOutcomeKind.DeadLettered },
        { "times out with no attempt left", RecurringJobOutcomeKind.DeadLettered },
        { "loses its lease with no attempt left", RecurringJobOutcomeKind.DeadLettered },
        { "is cancelled while enqueued", RecurringJobOutcomeKind.Cancelled },
        { "is cancelled while failed", RecurringJobOutcomeKind.Cancelled },
        { "is cancelled while processing", RecurringJobOutcomeKind.Cancelled },
        { "loses its lease while its cancellation is requested", RecurringJobOutcomeKind.Cancelled },
        { "is cancelled by a later occurrence under CancelPrevious", RecurringJobOutcomeKind.Cancelled },
        { "is superseded by a later occurrence", RecurringJobOutcomeKind.Cancelled },
    };

    [Theory]
    [Trait("Req", "REQ-231")]
    [MemberData(nameof(Endings))]
    public async Task AnOccurrencesJobThatEnds_RecordsItsOutcome_WithTheOccurrenceAndJob_InTheWriteThatEndsIt(string ending, RecurringJobOutcomeKind kind)
    {
        var store = new OccurrenceStore();
        var policy = ending.Contains("CancelPrevious", StringComparison.Ordinal) ? OverlapPolicy.CancelPrevious : OverlapPolicy.Skip;
        var decision = await store.Store.CreateOccurrenceAsync(
            new NewOccurrence(_name, new NewJob("PlainJob", "{}", _name, maxAttempts: ending.Contains("no attempt left", StringComparison.Ordinal) ? 1 : 3), policy),
            Trigger,
            Ct);
        var id = decision.Job!.Id;
        store.Clock.Now += TimeSpan.FromMinutes(7);

        await EndAsync(store, id, ending, policy);

        var at = store.Memory.History(id).Last(t => t.To is JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled).At;
        (await store.Store.GetLastOutcomeAsync(_name, Ct)).Should().Be(new RecurringJobOutcome
        {
            Kind = kind,
            OccurrenceId = decision.Occurrence.Id,
            ScheduledFor = decision.Occurrence.ScheduledFor,
            JobId = id,
            At = at,
        });
    }

    [Theory]
    [Trait("Req", "REQ-231")]
    [InlineData(OverlapPolicy.Skip, RecurringOccurrenceSkipReason.Overlap)]
    [InlineData(OverlapPolicy.Queue, RecurringOccurrenceSkipReason.QueueFull)]
    public async Task AnOccurrenceSkippedByItsOverlapPolicy_RecordsTheSkip_WithItsReason(OverlapPolicy policy, RecurringOccurrenceSkipReason reason)
    {
        var store = new OccurrenceStore();
        await store.StartedAsync(_name, policy, JobState.Processing);
        if (policy == OverlapPolicy.Queue)
        {
            await store.CreateAsync(_name, policy);
        }

        store.Clock.Now += TimeSpan.FromMinutes(2);
        var skipped = await store.CreateAsync(_name, policy);

        (await store.Store.GetLastOutcomeAsync(_name, Ct)).Should().Be(new RecurringJobOutcome
        {
            Kind = RecurringJobOutcomeKind.Skipped,
            OccurrenceId = skipped.Occurrence.Id,
            ScheduledFor = skipped.Occurrence.ScheduledFor,
            SkipReason = reason,
            At = store.Clock.Now,
        });
    }

    [Theory]
    [Trait("Req", "REQ-231")]
    [InlineData(JobState.Processing)]
    [InlineData(JobState.Failed)]
    [InlineData(JobState.Unroutable)]
    [InlineData(JobState.Enqueued)]
    public async Task AJobThatRunsFailsAndWaitsForItsRetryOrBecomesUnroutable_LeavesTheLastOutcomeAsItWas(JobState state)
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Succeeded);
        var before = await store.Store.GetLastOutcomeAsync(_name, Ct);
        var later = await store.StartedAsync(_name, OverlapPolicy.Allow);

        await store.MoveAsync(later, state);

        before!.JobId.Should().Be(earlier);
        (await store.Store.GetLastOutcomeAsync(_name, Ct)).Should().Be(before, $"a job {state} has no outcome");
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task ALaterOutcome_ReplacesTheEarlierOne()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Succeeded);
        var succeeded = await store.Store.GetLastOutcomeAsync(_name, Ct);
        store.Clock.Now += TimeSpan.FromHours(1);

        var second = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.DeadLettered);

        succeeded!.Kind.Should().Be(RecurringJobOutcomeKind.Succeeded);
        succeeded.JobId.Should().Be(first);
        var last = await store.Store.GetLastOutcomeAsync(_name, Ct);
        (last!.Kind, last.JobId, last.At).Should().Be((RecurringJobOutcomeKind.DeadLettered, (JobId?)second, store.Clock.Now));
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task UnderAllow_TheLastOutcome_IsTheOneRecordedLast_EvenWhenAnEarlierOccurrencesJobEndsAfterALaterOnes()
    {
        var store = new OccurrenceStore();
        var earlier = await store.StartedAsync(_name, OverlapPolicy.Allow, JobState.Processing);
        var later = await store.StartedAsync(_name, OverlapPolicy.Allow);
        var occurrences = await store.OccurrencesAsync(_name);

        await store.MoveAsync(later, JobState.Succeeded);
        (await store.Store.GetLastOutcomeAsync(_name, Ct))!.OccurrenceId.Should().Be(occurrences[1].Id);
        store.Clock.Now += TimeSpan.FromMinutes(5);
        await store.MoveAsync(earlier, JobState.DeadLettered);

        var last = await store.Store.GetLastOutcomeAsync(_name, Ct);
        (last!.Kind, last.OccurrenceId, last.JobId, last.At).Should().Be(
            (RecurringJobOutcomeKind.DeadLettered, occurrences[0].Id, (JobId?)earlier, store.Clock.Now),
            "the earlier occurrence's outcome came last, and says which occurrence it was");
    }

    [Theory]
    [Trait("Req", "REQ-231")]
    [InlineData(JobState.Succeeded)]
    [InlineData(JobState.DeadLettered)]
    [InlineData(JobState.Cancelled)]
    public async Task ARequeuedJob_LeavesTheOutcomeUntilItEndsAgain_ThenRecordsTheNewOne(JobState ended)
    {
        var store = new OccurrenceStore();
        var id = await store.StartedAsync(_name, OverlapPolicy.Skip, ended);
        var before = await store.Store.GetLastOutcomeAsync(_name, Ct);

        (await store.Store.RequeueJobAsync(id, "operator", null, Ct)).Should().NotBeNull();

        (await store.Store.GetLastOutcomeAsync(_name, Ct)).Should().Be(before, "a requeue is not an outcome");
        store.Clock.Now += TimeSpan.FromMinutes(1);
        await store.MoveAsync(id, JobState.Succeeded);
        var last = await store.Store.GetLastOutcomeAsync(_name, Ct);
        (last!.Kind, last.JobId, last.At).Should().Be((RecurringJobOutcomeKind.Succeeded, (JobId?)id, store.Clock.Now));
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task ADeletedJob_KeepsTheOutcomeItRecorded()
    {
        var store = new OccurrenceStore();
        var id = await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.DeadLettered);
        var before = await store.Store.GetLastOutcomeAsync(_name, Ct);

        (await store.Store.DeleteJobAsync(id, "operator", Ct)).Should().NotBeNull();

        (await store.Store.GetLastOutcomeAsync(_name, Ct)).Should().Be(before);
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task AJobThatNoOccurrenceEnqueued_RecordsNoOutcome_EvenInAQueueNamedAfterTheRecurringJob()
    {
        var store = new OccurrenceStore();
        var created = await store.Store.CreateJobAsync(new NewJob("PlainJob", "{}", _name), "client", Ct);
        var claimed = await store.Store.ClaimJobAsync(new JobClaim(Worker, [_name], ["PlainJob"], Lease), Ct);

        await store.Store.MarkJobSucceededAsync(created.JobId, claimed!.LeaseToken, Worker, null, null, Ct);

        (await store.Store.GetLastOutcomeAsync(_name, Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task TheLastOutcome_BelongsToTheName_SoItOutlivesARemovalUntilTheJobAddedAgainRecordsItsOwn()
    {
        var store = new OccurrenceStore();
        await store.StartedAsync(_name, OverlapPolicy.Skip, JobState.Succeeded);
        var before = await store.Store.GetLastOutcomeAsync(_name, Ct);
        var read = (await store.RecurringAsync(_name))!;
        (await store.Store.ReplaceRecurringAsync(read, null, Ct)).Should().BeTrue();
        await store.StoreRecurringAsync(_name);

        (await store.Store.GetLastOutcomeAsync(_name, Ct)).Should().Be(before);
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task ANameWithNoOutcome_ReadsNull_AndTheReadChecksItsArguments()
    {
        var store = new OccurrenceStore();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        (await store.Store.GetLastOutcomeAsync("never-triggered", Ct)).Should().BeNull();
        await FluentActions.Awaiting(() => store.Store.GetLastOutcomeAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.Store.GetLastOutcomeAsync(_name, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>Ends job <paramref name="id"/>, which is enqueued, the way <paramref name="ending"/> says.</summary>
    private static async Task EndAsync(OccurrenceStore store, JobId id, string ending, OverlapPolicy policy)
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
                var timedOut = await ClaimAsync(store);
                (await store.Store.MarkJobFailedAsync(id, timedOut, Worker, _failure, null, JobTransitionReason.Timeout, null, Ct)).Should().NotBeNull();
                break;
            case "loses its lease with no attempt left":
                await ClaimAsync(store);
                await RecoverAsync(store, id, JobState.DeadLettered);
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
                await ClaimAsync(store);
                await store.Store.CancelJobAsync(id, "operator", Ct);
                await RecoverAsync(store, id, JobState.Cancelled);
                break;
            case "is cancelled by a later occurrence under CancelPrevious":
                (await store.Store.CreateOccurrenceAsync(Occurrence(_name, policy), Trigger, Ct)).Cancellations.Should().ContainSingle();
                break;
            case "is superseded by a later occurrence":
                await store.MoveAsync(id, JobState.Unroutable);
                (await store.Store.CreateOccurrenceAsync(Occurrence(_name, policy), Trigger, Ct)).Cancellations.Should().ContainSingle();
                break;
        }

        store.Memory.Job(id).State.Should().BeOneOf(JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled);
    }

    private static async Task<string> ClaimAsync(OccurrenceStore store) =>
        (await store.Store.ClaimJobAsync(new JobClaim(Worker, [_name], ["PlainJob"], Lease), Ct))!.LeaseToken;

    private static async Task RecoverAsync(OccurrenceStore store, JobId id, JobState state)
    {
        store.Clock.Now += Lease + TimeSpan.FromSeconds(1);
        (await store.Store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Should().ContainSingle(j => j.Id == id && j.State == state);
    }
}
