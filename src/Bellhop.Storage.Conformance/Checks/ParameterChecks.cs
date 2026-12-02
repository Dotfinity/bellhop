using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// Typed per-job parameters as the store keeps them, checked the same way on every store: stored with the job when it is
/// created, carried by its claims, replaced by a run's outcome only when the outcome gives them, kept by a requeue, and
/// refused when no store can keep them.
/// </summary>
internal static class ParameterChecks
{
    public const string Queue = "parameters";

    public const string Name = "PlainJob";

    /// <summary>The outcomes a run can end its attempt with, each of which may give the parameters the run left.</summary>
    public static readonly IReadOnlyList<string> Outcomes = ["succeeded", "retried", "dead-lettered", "cancelled"];

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);

    private static readonly JobFailure Failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Parameters as an enqueue sets them: values of several JSON kinds, a non-ASCII one, and the longest key.</summary>
    public static Dictionary<string, string> Given => new(StringComparer.Ordinal)
    {
        ["tenant"] = "\"acme\"",
        ["limits"] = "{\"max\":3,\"tags\":[\"a\",\"b\"]}",
        ["city"] = "\"Z" + (char)0xFC + "rich\"",
        ["retries"] = "2",
        ["dryRun"] = "true",
        [new string('k', JobParameters.MaxKeyLength)] = "[1,2]",
    };

    /// <summary>Parameters as a run leaves them: one changed, one added, one dropped.</summary>
    public static Dictionary<string, string> Left => new(StringComparer.Ordinal)
    {
        ["tenant"] = "\"acme\"",
        ["limits"] = "{\"max\":4}",
        ["cursor"] = "\"page-9\"",
    };

    public static NewJob Job(IReadOnlyDictionary<string, string>? parameters = null) => new(Name, "{}", Queue, parameters: parameters);

    public static async Task ParametersGivenAtCreation_AreReadBackWithTheJob_AndCarriedByEveryClaimAsync(IJobStore store)
    {
        var claimed = (await store.CreateJobAsync(Job(Given), "client", Ct)).JobId;
        var claimedById = (await store.CreateJobAsync(Job(Given), "client", Ct)).JobId;
        var bulk = (await store.CreateJobsAsync([Job(Given), Job()], "client", Ct)).Select(c => c.JobId).ToList();

        (await store.GetJobAsync(claimed, Ct))!.Parameters.Should().BeEquivalentTo(Given, "the job is stored with its parameters exactly as given");
        (await store.GetJobAsync(bulk[0], Ct))!.Parameters.Should().BeEquivalentTo(Given, "a bulk create stores each job's parameters");
        (await store.GetJobAsync(bulk[1], Ct))!.Parameters.Should().BeEmpty("a job created without parameters has none");

        var claim = await store.ClaimJobAsync(new JobClaim("worker", [Queue], [Name], Lease), Ct);
        claim!.Job.Id.Should().Be(claimed, "it entered the queue first");
        claim.Job.Parameters.Should().BeEquivalentTo(Given, "a claimed job carries its parameters");
        (await store.ClaimJobByIdAsync(claimedById, "inline", Lease, Ct)).Claimed!.Job.Parameters
            .Should().BeEquivalentTo(Given, "a job claimed by id carries its parameters");
    }

    /// <summary>
    /// A run ending its attempt as <paramref name="outcome"/> leaves the stored parameters when it gives none, replaces them
    /// with the ones it gives, an empty set included, and the next claim of a retried job carries what it left.
    /// </summary>
    public static async Task ARunsOutcome_ReplacesTheParametersWhenItGivesThem_AndLeavesThemWhenItGivesNoneAsync(ConformanceStore conformance, string outcome)
    {
        var store = conformance.Store;
        var kept = await EndAsync(store, outcome, given: null);
        (await store.GetJobAsync(kept, Ct))!.Parameters.Should().BeEquivalentTo(Given, "a {0} run that gives no parameters leaves the stored ones", outcome);

        var replaced = await EndAsync(store, outcome, Left);
        (await store.GetJobAsync(replaced, Ct))!.Parameters.Should().BeEquivalentTo(Left, "a {0} run's parameters replace the stored ones", outcome);

        var emptied = await EndAsync(store, outcome, new Dictionary<string, string>());
        (await store.GetJobAsync(emptied, Ct))!.Parameters.Should().BeEmpty("a {0} run that leaves no parameters replaces the stored ones with none", outcome);

        if (outcome == "retried")
        {
            await conformance.PassTimeAsync(TimeSpan.FromSeconds(1), Ct);
            (await store.PromoteDueJobsAsync(10, "promoter", Ct)).Should().HaveCount(3, "each retry is due once time passes");
            var next = await store.ClaimJobByIdAsync(replaced, "runner", Lease, Ct);
            next.Claimed!.Job.Parameters.Should().BeEquivalentTo(Left, "the retry's claim carries the parameters the failed attempt left");
        }
    }

    /// <summary>A requeue keeps the parameters the job's last run left, and the next claim carries them.</summary>
    public static async Task ARequeue_KeepsTheParametersTheLastRunLeft_AndTheNextClaimCarriesThemAsync(IJobStore store)
    {
        var id = await EndAsync(store, "succeeded", Left);

        var requeue = await store.RequeueJobAsync(id, "operator", null, Ct);

        requeue!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await store.GetJobAsync(id, Ct))!.Parameters.Should().BeEquivalentTo(Left, "a requeue keeps the parameters");
        (await store.ClaimJobByIdAsync(id, "runner", Lease, Ct)).Claimed!.Job.Parameters.Should().BeEquivalentTo(Left);
    }

    /// <summary>Every outcome refuses parameters whose key or value no store can keep.</summary>
    public static async Task ParametersNoStoreCanKeep_AreRefusedByEveryOutcomeAsync(IJobStore store)
    {
        Dictionary<string, string>[] unkeepable =
        [
            new() { [""] = "1" },
            new() { [" padded"] = "1" },
            new() { ["padded "] = "1" },
            new() { ["ten" + (char)1 + "ant"] = "1" },
            new() { [new string('k', JobParameters.MaxKeyLength + 1)] = "1" },
            new() { ["tenant"] = "" },
            new() { ["tenant"] = "   " },
            new() { ["tenant"] = "\"ac" + (char)0xD800 + "me\"" },
        ];
        var id = (await store.CreateJobAsync(Job(Given), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(id, "runner", Lease, Ct)).Claimed!.LeaseToken;
        (await store.CancelJobAsync(id, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue();

        foreach (var parameters in unkeepable)
        {
            await FluentActions.Awaiting(() => store.MarkJobSucceededAsync(id, token, "runner", parameters, Ct)).Should().ThrowAsync<ArgumentException>();
            await FluentActions.Awaiting(() => store.MarkJobFailedAsync(id, token, "runner", Failure, null, JobTransitionReason.PermanentFailure, parameters, Ct))
                .Should().ThrowAsync<ArgumentException>();
            await FluentActions.Awaiting(() => store.MarkJobCancelledAsync(id, token, "runner", null, parameters, Ct)).Should().ThrowAsync<ArgumentException>();
        }
    }

    /// <summary>Creates a job with <see cref="Given"/>, claims it, and ends its attempt as <paramref name="outcome"/> with <paramref name="given"/>.</summary>
    private static async Task<JobId> EndAsync(IJobStore store, string outcome, IReadOnlyDictionary<string, string>? given)
    {
        var id = (await store.CreateJobAsync(Job(Given), "client", Ct)).JobId;
        var token = (await store.ClaimJobByIdAsync(id, "runner", Lease, Ct)).Claimed!.LeaseToken;
        object? ended = outcome switch
        {
            "succeeded" => await store.MarkJobSucceededAsync(id, token, "runner", given, Ct),
            "retried" => await store.MarkJobFailedAsync(id, token, "runner", Failure, TimeSpan.Zero, JobTransitionReason.Failed, given, Ct),
            "dead-lettered" => await store.MarkJobFailedAsync(id, token, "runner", Failure, null, JobTransitionReason.AttemptsExhausted, given, Ct),
            "cancelled" => await CancelAsync(store, id, token, given),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Not an outcome of a run."),
        };
        ended.Should().NotBeNull("the run holds job {0}", id);
        return id;
    }

    private static async Task<ResolvedContinuations?> CancelAsync(IJobStore store, JobId id, string token, IReadOnlyDictionary<string, string>? given)
    {
        (await store.CancelJobAsync(id, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue("the job is processing");
        return await store.MarkJobCancelledAsync(id, token, "runner", null, given, Ct);
    }
}
