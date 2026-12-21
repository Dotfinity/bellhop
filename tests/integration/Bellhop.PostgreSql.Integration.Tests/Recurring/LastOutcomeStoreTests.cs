using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.PostgreSql.Tests.TestSupport.PostgresOccurrences;

namespace Bellhop.PostgreSql.Tests.Recurring;

/// <summary>
/// The PostgreSQL store recording a recurring job's last outcome in the same statement as what caused it: an
/// occurrence's job that succeeds, is dead-lettered or is cancelled, by whichever call, and an occurrence that is
/// skipped; and nothing else changing it, an operator's requeue and delete of the job included.
/// </summary>
public sealed class LastOutcomeStoreTests(PostgresServer server)
{
    private const string _name = "sync-crm";

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var policy = ending.Contains("CancelPrevious", StringComparison.Ordinal) ? OverlapPolicy.CancelPrevious : OverlapPolicy.Skip;
        var decision = await store.CreateOccurrenceAsync(
            new NewOccurrence(_name, new NewJob("PlainJob", "{}", _name, maxAttempts: ending.Contains("no attempt left", StringComparison.Ordinal) ? 1 : 3), policy),
            Trigger,
            Ct);
        var id = decision.Job!.Id;

        await EndAsync(occurrences, id, ending, policy);

        var at = (await occurrences.HistoryAsync(id)).Last(t => t.To is JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled).At;
        (await store.GetLastOutcomeAsync(_name, Ct)).Should().Be(new RecurringJobOutcome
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
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        await occurrences.StartedAsync(_name, policy, JobState.Processing);
        if (policy == OverlapPolicy.Queue)
        {
            await occurrences.CreateAsync(_name, policy);
        }

        var now = await FrozenNow.InstallAsync(db);
        await using var frozen = now.CreateStore();
        var skipped = await new PostgresOccurrences(db, frozen).CreateAsync(_name, policy);

        var last = (await store.GetLastOutcomeAsync(_name, Ct))!;
        last.Should().Be(new RecurringJobOutcome
        {
            Kind = RecurringJobOutcomeKind.Skipped,
            OccurrenceId = skipped.Occurrence.Id,
            ScheduledFor = skipped.Occurrence.ScheduledFor,
            SkipReason = reason,
            At = last.At,
        });
        last.At.Should().Be(now.At, "the skip is recorded at the database's now()");
    }

    [Theory]
    [Trait("Req", "REQ-231")]
    [InlineData(JobState.Processing)]
    [InlineData(JobState.Failed)]
    [InlineData(JobState.Unroutable)]
    [InlineData(JobState.Enqueued)]
    public async Task AJobThatRunsFailsAndWaitsForItsRetryOrBecomesUnroutable_LeavesTheLastOutcomeAsItWas(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync(_name, OverlapPolicy.Allow, JobState.Succeeded);
        var before = await store.GetLastOutcomeAsync(_name, Ct);
        var later = await occurrences.StartedAsync(_name, OverlapPolicy.Allow);

        await occurrences.MoveAsync(later, state);

        before!.JobId.Should().Be(earlier);
        (await store.GetLastOutcomeAsync(_name, Ct)).Should().Be(before, $"a job {state} has no outcome");
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task UnderAllow_TheLastOutcome_IsTheOneRecordedLast_EvenWhenAnEarlierOccurrencesJobEndsAfterALaterOnes()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync(_name, OverlapPolicy.Allow, JobState.Processing);
        var later = await occurrences.StartedAsync(_name, OverlapPolicy.Allow);
        var list = await occurrences.OccurrencesAsync(_name);

        await occurrences.MoveAsync(later, JobState.Succeeded);
        (await store.GetLastOutcomeAsync(_name, Ct))!.OccurrenceId.Should().Be(list[1].Id);
        await occurrences.MoveAsync(earlier, JobState.DeadLettered);

        var last = (await store.GetLastOutcomeAsync(_name, Ct))!;
        (last.Kind, last.OccurrenceId, last.JobId).Should().Be(
            (RecurringJobOutcomeKind.DeadLettered, list[0].Id, (JobId?)earlier), "the earlier occurrence's outcome came last, and says which occurrence it was");
    }

    [Theory]
    [Trait("Req", "REQ-231")]
    [InlineData(JobState.Succeeded)]
    [InlineData(JobState.DeadLettered)]
    [InlineData(JobState.Cancelled)]
    public async Task ARequeuedJob_LeavesTheOutcomeUntilItEndsAgain_ThenRecordsTheNewOne(JobState ended)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var id = await occurrences.StartedAsync(_name, OverlapPolicy.Skip, ended);
        var before = await store.GetLastOutcomeAsync(_name, Ct);

        (await store.RequeueJobAsync(id, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);

        (await store.GetLastOutcomeAsync(_name, Ct)).Should().Be(before, "a requeue is not an outcome");
        await occurrences.MoveAsync(id, JobState.Succeeded);
        var last = (await store.GetLastOutcomeAsync(_name, Ct))!;
        (last.Kind, last.JobId, last.At).Should().Be((RecurringJobOutcomeKind.Succeeded, (JobId?)id, (await occurrences.HistoryAsync(id))[^1].At));
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task ADeletedJob_KeepsTheOutcomeItRecorded_AndTheOutcomeOutlivesTheRecurringJobsRemoval()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var id = await occurrences.StartedAsync(_name, OverlapPolicy.Skip, JobState.DeadLettered);
        var before = await store.GetLastOutcomeAsync(_name, Ct);

        (await store.DeleteJobAsync(id, "operator", Ct)).Should().NotBeNull();
        (await store.ReplaceRecurringAsync((await occurrences.RecurringAsync(_name))!, null, Ct)).Should().BeTrue();
        await occurrences.StoreRecurringAsync(_name);

        (await store.GetLastOutcomeAsync(_name, Ct)).Should().Be(before);
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    public async Task AJobThatNoOccurrenceEnqueued_RecordsNoOutcome_EvenInAQueueNamedAfterTheRecurringJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var created = await store.CreateJobAsync(new NewJob("PlainJob", "{}", _name), "client", Ct);
        var claimed = await store.ClaimJobAsync(new JobClaim(Worker, [_name], ["PlainJob"], Lease), Ct);

        (await store.MarkJobSucceededAsync(created.JobId, claimed!.LeaseToken, Worker, null, null, Ct)).Should().NotBeNull();

        (await store.GetLastOutcomeAsync(_name, Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "TECH-31")]
    public async Task ANameWithNoOutcome_ReadsNull_AndTheReadChecksItsArguments()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        (await store.GetLastOutcomeAsync("never-triggered", Ct)).Should().BeNull();
        await FluentActions.Awaiting(() => store.GetLastOutcomeAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => store.GetLastOutcomeAsync(_name, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>Ends job <paramref name="id"/>, which is enqueued, the way <paramref name="ending"/> says.</summary>
    private static async Task EndAsync(PostgresOccurrences occurrences, JobId id, string ending, OverlapPolicy policy)
    {
        var store = occurrences.Store;
        switch (ending)
        {
            case "succeeds":
                await occurrences.MoveAsync(id, JobState.Succeeded);
                break;
            case "fails for the last time":
                await occurrences.MoveAsync(id, JobState.DeadLettered);
                break;
            case "times out with no attempt left":
                var timedOut = await occurrences.ClaimAsync(id);
                (await store.MarkJobFailedAsync(id, timedOut, Worker, _failure, null, JobTransitionReason.Timeout, null, Ct)).Should().NotBeNull();
                break;
            case "loses its lease with no attempt left":
                await occurrences.ClaimAsync(id);
                await RecoverAsync(occurrences, id, JobState.DeadLettered);
                break;
            case "is cancelled while enqueued":
                await occurrences.MoveAsync(id, JobState.Cancelled);
                break;
            case "is cancelled while failed":
                await occurrences.MoveAsync(id, JobState.Failed);
                await occurrences.MoveAsync(id, JobState.Cancelled);
                break;
            case "is cancelled while processing":
                await occurrences.MoveAsync(id, JobState.Processing);
                await occurrences.MoveAsync(id, JobState.Cancelled);
                break;
            case "loses its lease while its cancellation is requested":
                await occurrences.ClaimAsync(id);
                await store.CancelJobAsync(id, "operator", Ct);
                await RecoverAsync(occurrences, id, JobState.Cancelled);
                break;
            case "is cancelled by a later occurrence under CancelPrevious":
                (await store.CreateOccurrenceAsync(Occurrence(_name, policy), Trigger, Ct)).Cancellations.Should().ContainSingle();
                break;
            case "is superseded by a later occurrence":
                await occurrences.MoveAsync(id, JobState.Unroutable);
                (await store.CreateOccurrenceAsync(Occurrence(_name, policy), Trigger, Ct)).Cancellations.Should().ContainSingle();
                break;
        }

        (await occurrences.JobAsync(id)).State.Should().BeOneOf(JobState.Succeeded, JobState.DeadLettered, JobState.Cancelled);
    }

    /// <summary>Moves the job's lease back past its end, as if that much of the database's time had passed, and recovers it.</summary>
    private static async Task RecoverAsync(PostgresOccurrences occurrences, JobId id, JobState state)
    {
        await occurrences.Db.MoveBackAsync(id, "lease_expires_at", (int)Lease.TotalSeconds + 1);
        (await occurrences.Store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Should().ContainSingle(j => j.Id == id && j.State == state);
    }
}
