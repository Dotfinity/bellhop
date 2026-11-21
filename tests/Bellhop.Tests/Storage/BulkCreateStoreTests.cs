using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store's bulk create. The checks are every store's, see <see cref="BulkCreateStoreChecks"/>; here the
/// store's clock is a manual one, and the in-memory store's own atomic step is checked against concurrent claimers.
/// </summary>
public sealed class BulkCreateStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (InMemoryJobStore Store, Func<Task<long>> CountJobs) NewStore()
    {
        var store = new InMemoryJobStore(new ManualClock(JobNode.Start));
        return (store, async () => (await KeyHolders.AllJobsAsync(store)).Count);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-31")]
    public async Task EveryJobOfTheCall_IsStoredEnqueued_WithItsSettingsAndCreatedTransition_InTheListsOrder()
    {
        var (store, countJobs) = NewStore();
        await BulkCreateStoreChecks.EveryJobOfTheCall_IsStoredEnqueued_WithItsSettingsAndCreatedTransition_InTheListsOrderAsync(store, countJobs);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "INV-111")]
    public async Task EqualPriorityJobsOfOneCall_AreClaimedInTheListsOrder_BetweenTheJobsEnqueuedBeforeAndAfter()
    {
        var (store, _) = NewStore();
        await BulkCreateStoreChecks.EqualPriorityJobsOfOneCall_AreClaimedInTheListsOrder_BetweenTheJobsEnqueuedBeforeAndAfterAsync(store);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task AnEmptyCall_AnswersNoCreations_AndStoresNothing()
    {
        var (store, countJobs) = NewStore();
        await BulkCreateStoreChecks.AnEmptyCall_AnswersNoCreations_AndStoresNothingAsync(store, countJobs);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "TECH-31")]
    public async Task ACallTheContractForbids_IsRefused_NamingTheJob_AndStoresNothing()
    {
        var (store, countJobs) = NewStore();
        await BulkCreateStoreChecks.ACallTheContractForbids_IsRefused_NamingTheJob_AndStoresNothingAsync(store, countJobs);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-152")]
    public async Task AHeldKeyUnderError_FailsTheWholeCall_NamingTheFirstSuchJobAndItsHolder_AndChangesNothing()
    {
        var (store, countJobs) = NewStore();
        await BulkCreateStoreChecks.AHeldKeyUnderError_FailsTheWholeCall_NamingTheFirstSuchJobAndItsHolder_AndChangesNothingAsync(store, countJobs);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-150")]
    public async Task AHeldKeyUnderIgnoreOrReplaceSchedule_AnswersItsHolder_AndTheRestOfTheCallIsStored()
    {
        var (store, countJobs) = NewStore();
        await BulkCreateStoreChecks.AHeldKeyUnderIgnoreOrReplaceSchedule_AnswersItsHolder_AndTheRestOfTheCallIsStoredAsync(store, countJobs);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task ACallWithACancelledToken_IsCancelled_AndStoresNothing()
    {
        var (store, countJobs) = NewStore();
        await BulkCreateStoreChecks.ACallWithACancelledToken_IsCancelled_AndStoresNothingAsync(store, countJobs);
    }

    [Theory]
    [Trait("Req", "INV-102")]
    [InlineData(1)]
    [InlineData(5_000)]
    public async Task ALargeCall_IsStoredWhole_AndEachResultIsItsOwnJobsId(int count)
    {
        var (store, countJobs) = NewStore();
        await BulkCreateStoreChecks.ALargeCall_IsStoredWhole_AndEachResultIsItsOwnJobsIdAsync(store, countJobs, count);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task TheCall_ReadsTheStoresClockOnce_ForAllOfItsJobs()
    {
        var clock = new SteppingClock(JobNode.Start);
        var store = new InMemoryJobStore(clock);

        var creations = await store.CreateJobsAsync([BulkCreateStoreChecks.Job(0), BulkCreateStoreChecks.Job(1), BulkCreateStoreChecks.Job(2)], "client", Ct);

        clock.Reads.Should().Be(1);
        creations.Select(c => store.Job(c.JobId).CreatedAt).Should().AllBeEquivalentTo(JobNode.Start);
    }

    [Fact]
    [Trait("Req", "INV-102")]
    public async Task ClaimersRacingBulkCalls_NeverSeePartOfACall()
    {
        var (store, _) = NewStore();
        const int Calls = 60;
        const int Size = 12;
        var claim = new JobClaim("node-a", ["default"], ["PlainJob"], TimeSpan.FromMinutes(1));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var seen = new List<int>();
        var claimers = Enumerable.Range(0, 3).Select(_ => Task.Run(
            async () =>
            {
                var observations = new List<int>();
                while (!stop.IsCancellationRequested)
                {
                    if (await store.ClaimJobAsync(claim, CancellationToken.None) is not { } claimed)
                    {
                        await Task.Yield();
                        continue;
                    }

                    // The claimed job's call: every job of it must be stored already, whatever its state.
                    var call = CallOf(claimed.Job.Payload);
                    observations.Add((await KeyHolders.AllJobsAsync(store)).Count(job => CallOf(job.Payload) == call));
                }

                return observations;
            },
            CancellationToken.None)).ToList();

        for (var call = 0; call < Calls; call++)
        {
            var jobs = Enumerable.Range(0, Size).Select(i => new NewJob("PlainJob", PayloadOf(call, i), "default")).ToList();
            await Task.Run(() => store.CreateJobsAsync(jobs, "client", Ct), Ct);
        }

        await Eventually.Async(() => store.Job(Payloads.NthId(Calls * Size)).State == JobState.Processing, "every job was claimed");
        await stop.CancelAsync();
        foreach (var claimer in claimers)
        {
            seen.AddRange(await claimer);
        }

        seen.Should().HaveCount(Calls * Size);
        seen.Should().OnlyContain(visible => visible == Size, "a claimer that took one job of a call finds every job of it stored");
    }

    private static string PayloadOf(int call, int index) => FormattableString.Invariant($"{{\"To\":\"call-{call}\",\"Count\":{index}}}");

    private static int CallOf(string payload)
    {
        var start = payload.IndexOf("call-", StringComparison.Ordinal) + 5;
        return int.Parse(payload.AsSpan(start, payload.IndexOf('"', start) - start), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>A store's clock that moves on a millisecond at every read, so a test can count the reads.</summary>
    private sealed class SteppingClock(DateTimeOffset start) : TimeProvider
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public override DateTimeOffset GetUtcNow() => start.AddMilliseconds(Interlocked.Increment(ref _reads) - 1);
    }
}
