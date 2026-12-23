using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The throttles a claim by id judges, checked the same way on every store: each store's tests call these with its own
/// <see cref="ContinuationStore"/>, empty and with its schema in place. The job's concurrency key and rate-limit key hold
/// it back as they hold back a worker's claim, its LongRunning flag does not, and when several refusals hold the call
/// answers the first of the processing controls, the key and the rate, changing nothing.
/// </summary>
/// <remarks>
/// Rate windows are an hour long, and the in-memory store's clock starts on the hour, so passing an hour always moves
/// the starts so far recorded into the window before.
/// </remarks>
internal static class ClaimByIdThrottleStoreChecks
{
    /// <summary>The queue the judged jobs wait in.</summary>
    public const string Queue = "throttled";

    /// <summary>A queue no judged job uses, for the jobs that hold a key or use a start beside them.</summary>
    public const string OtherQueue = "elsewhere";

    public const string Key = "tenant-7";

    public const string RateKey = "api";

    /// <summary>The node every claim by id is made as, unless a check names another.</summary>
    public const string Inline = "inline";

    public static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>Each processing control that refuses a claim, as a check names it.</summary>
    public static readonly IReadOnlyList<string> Controls = ["maintenance", "a paused queue", "a full queue"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task ANotEnqueuedJob_AnswersNotEnqueued_ThoughEveryOtherRefusalHoldsToo_AndNothingChangesAsync(ContinuationStore s)
    {
        await s.Store.SetRateLimitAsync(RateKey, new RateLimit(1, Hour, RateLimitWindow.Fixed), Ct);
        var holder = await ClaimedAsync(s, Job(Queue, key: Key, rateKey: RateKey));
        var scheduled = await CreateAsync(s, Job(Queue, key: Key, rateKey: RateKey, delay: TimeSpan.FromDays(1)));
        foreach (var control in Controls)
        {
            await SetControlAsync(s, control, on: true);
        }

        await RefusedAsync(s, scheduled, JobClaimByIdOutcome.NotEnqueued, "a scheduled job is not enqueued, whatever else holds it back");
        await RefusedAsync(s, holder.Job.Id, JobClaimByIdOutcome.NotEnqueued, "a processing job is not enqueued, whatever else holds it back");
        (await s.Store.ClaimJobByIdAsync(new JobId("9999999999999999999"), Inline, ContinuationStore.Lease, Ct)).Outcome
            .Should().Be(JobClaimByIdOutcome.NotEnqueued, "the store has no such job");
    }

    /// <summary>
    /// The job is held back by <paramref name="control"/>, its key and its rate at once, then by its key and rate, then by
    /// its rate alone: each answer names the first refusal that still holds, and none changes the job.
    /// </summary>
    public static async Task TheRefusals_AnswerInOrder_TheControlsThenTheKeyThenTheRate_AndNoneChangesTheJobAsync(
        ContinuationStore s, string control)
    {
        await s.Store.SetRateLimitAsync(RateKey, new RateLimit(1, Hour, RateLimitWindow.Fixed), Ct);
        var holder = await ClaimedAsync(s, Job(Queue, key: Key));
        await ClaimedAsync(s, Job(OtherQueue, rateKey: RateKey));
        var job = await CreateAsync(s, Job(Queue, key: Key, rateKey: RateKey));
        await SetControlAsync(s, control, on: true);

        await RefusedAsync(s, job, JobClaimByIdOutcome.ProcessingControls, $"{control} outranks the held key and the used-up rate");
        await SetControlAsync(s, control, on: false);
        await RefusedAsync(s, job, JobClaimByIdOutcome.ConcurrencyKeyHeld, "the held key outranks the used-up rate");
        await SucceedAsync(s, holder);
        await RefusedAsync(s, job, JobClaimByIdOutcome.RateLimitReached, "the key is free, but api's one start in the window is used");
        await s.PassTimeAsync(Hour);
        (await ClaimByIdAsync(s, job)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed, "nothing holds it back once the next window begins");
    }

    public static async Task ARefusedClaim_RecordsNoStart_SoTheRateStillAdmitsWhatItDidBeforeAsync(ContinuationStore s, string control)
    {
        await s.Store.SetRateLimitAsync(RateKey, new RateLimit(2, Hour, RateLimitWindow.Fixed), Ct);
        var holder = await ClaimedAsync(s, Job(Queue, key: Key));
        await ClaimedAsync(s, Job(OtherQueue, rateKey: RateKey));
        var job = await CreateAsync(s, Job(Queue, key: Key, rateKey: RateKey));
        var last = await CreateAsync(s, Job(OtherQueue, rateKey: RateKey));

        await SetControlAsync(s, control, on: true);
        await RefusedAsync(s, job, JobClaimByIdOutcome.ProcessingControls, $"{control} holds it back");
        await SetControlAsync(s, control, on: false);
        await RefusedAsync(s, job, JobClaimByIdOutcome.ConcurrencyKeyHeld, "the first job holds the key");
        await SucceedAsync(s, holder);

        (await ClaimByIdAsync(s, job)).Outcome.Should().Be(
            JobClaimByIdOutcome.Claimed, "neither refusal recorded a start, so the second of api's two is left");
        await RefusedAsync(s, last, JobClaimByIdOutcome.RateLimitReached, "the claim recorded the second start");
    }

    public static async Task AKeyWithMaxTwo_AdmitsTwoHolders_OfOtherNodesAndQueues_EitherWayClaimed_ThenAnswersConcurrencyKeyHeldAsync(
        ContinuationStore s)
    {
        await s.Store.SetConcurrencyKeyMaxAsync(Key, 2, Ct);
        var first = await CreateAsync(s, Job(Queue, key: Key));
        var second = await CreateAsync(s, Job(OtherQueue, key: Key));
        var third = await CreateAsync(s, Job(Queue, key: Key));
        var fourth = await CreateAsync(s, Job(Queue, key: Key));

        var byId = (await ClaimByIdAsync(s, first, "inline-a")).Claimed;
        byId.Should().NotBeNull("the key has two free places");
        (await s.Store.ClaimJobAsync(new JobClaim("worker-b", [OtherQueue], [ContinuationStore.Name], ContinuationStore.Lease), Ct))!
            .Job.Id.Should().Be(second, "a worker's claim takes the second place");

        await RefusedAsync(
            s, third, JobClaimByIdOutcome.ConcurrencyKeyHeld, "two jobs with the key are processing: one claimed by id, one by a worker, on other nodes");
        await SucceedAsync(s, byId!);
        (await ClaimByIdAsync(s, third, "inline-c")).Outcome.Should().Be(JobClaimByIdOutcome.Claimed, "one of the two holders ended");
        await RefusedAsync(s, fourth, JobClaimByIdOutcome.ConcurrencyKeyHeld, "the worker's job and the third hold both places");
    }

    public static async Task AHolderWhoseLeaseRanOut_StillHoldsTheKey_UntilRecoveryTakesItBackAsync(ContinuationStore s)
    {
        var holder = await CreateAsync(s, Job(OtherQueue, key: Key));
        var job = await CreateAsync(s, Job(Queue, key: Key));
        (await s.Store.ClaimJobAsync(new JobClaim("worker-b", [OtherQueue], [ContinuationStore.Name], ContinuationStore.Lease), Ct))!
            .Job.Id.Should().Be(holder);
        await s.ExpireLeaseAsync(holder);

        await RefusedAsync(s, job, JobClaimByIdOutcome.ConcurrencyKeyHeld, "a job whose lease ran out is still processing until it is taken back");
        (await s.Store.RecoverExpiredLeasesAsync(10, "sweeper", Ct)).Select(j => j.Id).Should().Contain(holder);
        (await ClaimByIdAsync(s, job)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed, "recovery took the holder back");
    }

    public static async Task AClaimById_RecordsOneStart_WhichAFixedWindowCounts_UntilTheNextWindowAsync(ContinuationStore s)
    {
        await s.Store.SetRateLimitAsync(RateKey, new RateLimit(2, Hour, RateLimitWindow.Fixed), Ct);
        var jobs = new List<JobId>();
        for (var i = 0; i < 5; i++)
        {
            jobs.Add(await CreateAsync(s, Job(Queue, rateKey: RateKey)));
        }

        var worker = new JobClaim("worker-b", [Queue], [ContinuationStore.Name], ContinuationStore.Lease);

        (await ClaimByIdAsync(s, jobs[0])).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);
        (await s.Store.ClaimJobAsync(worker, Ct))!.Job.Id.Should().Be(jobs[1], "the claim by id used one of api's two starts");
        (await s.Store.ClaimJobAsync(worker, Ct)).Should().BeNull("the claim by id and the worker's claim used both starts");
        await RefusedAsync(s, jobs[2], JobClaimByIdOutcome.RateLimitReached, "both starts of the window are used");

        await s.PassTimeAsync(Hour);

        (await ClaimByIdAsync(s, jobs[2])).Outcome.Should().Be(JobClaimByIdOutcome.Claimed, "the starts lie in the window before");
        (await s.Store.ClaimJobAsync(worker, Ct))!.Job.Id.Should().Be(jobs[3], "the new window counts the claim by id's start as one");
        await RefusedAsync(s, jobs[4], JobClaimByIdOutcome.RateLimitReached, "the claim by id and the worker's claim used the new window's starts");
    }

    public static async Task AClaimById_InASlidingWindow_IsAdmittedAgain_OnlyOnceAWholeWindowHasPassedSinceTheStartAsync(ContinuationStore s)
    {
        await s.Store.SetRateLimitAsync(RateKey, new RateLimit(1, Hour, RateLimitWindow.Sliding), Ct);
        var first = await CreateAsync(s, Job(Queue, rateKey: RateKey));
        var second = await CreateAsync(s, Job(Queue, rateKey: RateKey));

        // Half past, so a fixed window would have begun again before the sliding one has passed.
        await s.PassTimeAsync(TimeSpan.FromMinutes(30));
        (await ClaimByIdAsync(s, first)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);
        await RefusedAsync(s, second, JobClaimByIdOutcome.RateLimitReached, "the start lies in the window");
        await s.PassTimeAsync(Hour - TimeSpan.FromMinutes(1));
        await RefusedAsync(s, second, JobClaimByIdOutcome.RateLimitReached, "a sliding window counts the start for its whole length");
        await s.PassTimeAsync(TimeSpan.FromMinutes(1));

        (await ClaimByIdAsync(s, second)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed, "a whole window has passed since the start");
    }

    public static async Task AKeyWithoutARateLimit_NeverHoldsAClaimByIdBack_AndRecordsNoStartAsync(ContinuationStore s)
    {
        var jobs = new List<JobId>();
        for (var i = 0; i < 5; i++)
        {
            jobs.Add(await CreateAsync(s, Job(Queue, rateKey: RateKey)));
        }

        foreach (var job in jobs.Take(3))
        {
            (await ClaimByIdAsync(s, job)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed, "a key without a rate limit holds nothing back");
        }

        await s.Store.SetRateLimitAsync(RateKey, new RateLimit(1, Hour, RateLimitWindow.Fixed), Ct);
        (await ClaimByIdAsync(s, jobs[3])).Outcome.Should().Be(
            JobClaimByIdOutcome.Claimed, "the claims made while the key had no rate limit recorded no start");
        await RefusedAsync(s, jobs[4], JobClaimByIdOutcome.RateLimitReached, "the claim made under the limit recorded its one start");
    }

    public static async Task ALongRunningJob_IsClaimedById_ThoughItsNodeHoldsAsManyLongRunningJobsAsItsWorkersLimitAsync(ContinuationStore s)
    {
        var jobs = new List<JobId>();
        for (var i = 0; i < 3; i++)
        {
            jobs.Add(await CreateAsync(s, Job(Queue, longRunning: true)));
        }

        var worker = new JobClaim(Inline, [Queue], [ContinuationStore.Name], ContinuationStore.Lease, longRunningLimit: 2);
        (await s.Store.ClaimJobAsync(worker, Ct))!.Job.Id.Should().Be(jobs[0]);
        (await s.Store.ClaimJobAsync(worker, Ct))!.Job.Id.Should().Be(jobs[1]);
        (await s.Store.ClaimJobAsync(worker, Ct)).Should().BeNull("the node's worker holds its two LongRunning jobs");

        var claimed = await ClaimByIdAsync(s, jobs[2]);

        (claimed.Outcome, claimed.Claimed?.Job.LeaseOwner).Should().Be(
            (JobClaimByIdOutcome.Claimed, Inline), "the LongRunning limit is a worker's, and a claim by id is no worker's");
    }

    private static NewJob Job(string queue, string? key = null, string? rateKey = null, bool longRunning = false, TimeSpan? delay = null) =>
        new(ContinuationStore.Name, ContinuationStore.Payload, queue, delay: delay, concurrencyKey: key, rateLimitKey: rateKey, isLongRunning: longRunning);

    private static async Task<JobId> CreateAsync(ContinuationStore s, NewJob job) => (await s.Store.CreateJobAsync(job, ContinuationStore.Client, Ct)).JobId;

    private static Task<JobClaimById> ClaimByIdAsync(ContinuationStore s, JobId id, string node = Inline) =>
        s.Store.ClaimJobByIdAsync(id, node, ContinuationStore.Lease, Ct);

    /// <summary>Creates the job and claims it by id as the node "runner".</summary>
    private static async Task<ClaimedJob> ClaimedAsync(ContinuationStore s, NewJob job) => await s.ClaimAsync(await CreateAsync(s, job));

    private static async Task SucceedAsync(ContinuationStore s, ClaimedJob claimed) =>
        (await s.Store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, claimed.Job.LeaseOwner!, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

    /// <summary>Claims the job by id, expecting <paramref name="refusal"/> and the job, its attempt and its history as they were.</summary>
    private static async Task RefusedAsync(ContinuationStore s, JobId id, JobClaimByIdOutcome refusal, string because)
    {
        var before = await s.JobAsync(id);
        var history = (await s.HistoryAsync(id)).Count;

        var answer = await ClaimByIdAsync(s, id);

        (answer.Outcome, answer.Claimed).Should().Be((refusal, (ClaimedJob?)null), because);
        (await s.JobAsync(id)).Should().BeEquivalentTo(before, "a refused job is left as it is");
        (await s.HistoryAsync(id)).Should().HaveCount(history, "a refusal records no transition");
    }

    /// <summary>
    /// Turns the processing control on or off. A full queue is <see cref="Queue"/> with a concurrency limit of 1, which
    /// the check's key holder, processing in it, fills.
    /// </summary>
    private static async Task SetControlAsync(ContinuationStore s, string control, bool on)
    {
        switch (control)
        {
            case "maintenance":
                await s.Store.SetMaintenanceAsync(on, Ct);
                break;
            case "a paused queue":
                await s.Store.SetQueuePausedAsync(Queue, on, Ct);
                break;
            case "a full queue":
                await s.Store.SetQueueConcurrencyLimitAsync(Queue, on ? 1 : null, Ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(control), control, "No such processing control.");
        }
    }
}
