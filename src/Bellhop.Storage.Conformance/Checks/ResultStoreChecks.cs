using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// A store's job results, <see cref="IJobStore.MarkJobSucceededWithResultAsync"/> and
/// <see cref="IJobStore.GetJobResultAsync"/>, checked the same way on every store: each store's tests call these with its
/// own <see cref="ContinuationStore"/>, empty and with its schema in place.
/// </summary>
internal static class ResultStoreChecks
{
    public const string SumJson = "{\"Sum\":3}";

    // Stored as written, so its size is its UTF-8 bytes: 5 characters, 7 bytes.
    public const string MultiByteJson = "\"été\"";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task AResult_IsStoredByTheSuccessWrite_AndReadBackAsItWasAsync(ContinuationStore s)
    {
        var (sum, sumClaim) = await s.ProcessingAsync();
        var (text, textClaim) = await s.ProcessingAsync();

        (await s.Store.MarkJobSucceededWithResultAsync(sum, sumClaim.LeaseToken, "runner", null, StoredResult.Of(SumJson), Ct)).Should().NotBeNull();
        (await s.Store.MarkJobSucceededWithResultAsync(text, textClaim.LeaseToken, "runner", null, StoredResult.Of(MultiByteJson), Ct)).Should().NotBeNull();

        (await s.JobAsync(sum)).State.Should().Be(JobState.Succeeded);
        (await s.Store.GetJobResultAsync(sum, Ct)).Should().Be(StoredResult.Of(SumJson));
        var multiByte = await s.Store.GetJobResultAsync(text, Ct);
        (multiByte!.Json, multiByte.Size, multiByte.DroppedForSize).Should().Be((MultiByteJson, 7L, false), "the size counts UTF-8 bytes, not characters");
        Shape(await s.HistoryAsync(sum))[^1].Should().Be((JobState.Processing, JobState.Succeeded, JobTransitionReason.Succeeded, "runner"));
    }

    public static async Task ADroppedMark_IsStoredWithItsSize_AndTheJobStillSucceedsAsync(ContinuationStore s)
    {
        var (id, claim) = await s.ProcessingAsync();

        (await s.Store.MarkJobSucceededWithResultAsync(id, claim.LeaseToken, "runner", null, StoredResult.Dropped(1_048_577), Ct)).Should().NotBeNull();

        (await s.JobAsync(id)).State.Should().Be(JobState.Succeeded);
        var stored = await s.Store.GetJobResultAsync(id, Ct);
        (stored!.DroppedForSize, stored.Json, stored.Size).Should().Be((true, (string?)null, 1_048_577L));
        stored.Should().Be(StoredResult.Dropped(1_048_577));
    }

    public static async Task AJobWithoutAResult_OrNoJob_ReadsAsNoneAsync(ContinuationStore s)
    {
        var enqueued = await s.CreateAsync(JobState.Enqueued);
        var succeeded = await s.CreateAsync(JobState.Succeeded);
        var deadLettered = await s.CreateAsync(JobState.DeadLettered);

        (await s.Store.GetJobResultAsync(enqueued, Ct)).Should().BeNull();
        (await s.Store.GetJobResultAsync(succeeded, Ct)).Should().BeNull("MarkJobSucceededAsync stores no result");
        (await s.Store.GetJobResultAsync(deadLettered, Ct)).Should().BeNull();
        (await s.Store.GetJobResultAsync(new JobId("0000000000009999999"), Ct)).Should().BeNull();
        (await s.Store.GetJobResultAsync(new JobId("not-a-job-id"), Ct)).Should().BeNull();
    }

    public static async Task ASuccessWriteTheLeaseDoesNotCover_ChangesNothing_AndStoresNoResultAsync(ContinuationStore s)
    {
        var (held, claim) = await s.ProcessingAsync();
        var enqueued = await s.CreateAsync(JobState.Enqueued);
        var before = await s.JobAsync(held);
        var history = (await s.HistoryAsync(held)).Count;
        var result = StoredResult.Of(SumJson);

        (await s.Store.MarkJobSucceededWithResultAsync(held, "0000000000000999999", "runner", null, result, Ct)).Should().BeNull("another token");
        (await s.Store.MarkJobSucceededWithResultAsync(enqueued, claim.LeaseToken, "runner", null, result, Ct)).Should().BeNull("not processing");
        (await s.Store.MarkJobSucceededWithResultAsync(new JobId("0000000000009999999"), claim.LeaseToken, "runner", null, result, Ct)).Should().BeNull("no such job");

        (await s.JobAsync(held)).Should().BeEquivalentTo(before);
        (await s.HistoryAsync(held)).Should().HaveCount(history);
        (await s.Store.GetJobResultAsync(held, Ct)).Should().BeNull();
        (await s.Store.GetJobResultAsync(enqueued, Ct)).Should().BeNull();
        (await s.JobAsync(enqueued)).State.Should().Be(JobState.Enqueued);

        (await s.Store.MarkJobSucceededWithResultAsync(held, claim.LeaseToken, "runner", null, result, Ct)).Should().NotBeNull();
        (await s.Store.MarkJobSucceededWithResultAsync(held, claim.LeaseToken, "runner", null, StoredResult.Of("{\"Sum\":4}"), Ct))
            .Should().BeNull("the run has ended; its token holds nothing now");
        (await s.Store.GetJobResultAsync(held, Ct)).Should().Be(result, "a refused write stores no result");
    }

    public static async Task ParametersAndContinuations_AreResolvedAsMarkJobSucceededResolvesThemAsync(ContinuationStore s)
    {
        IReadOnlyDictionary<string, string> parameters = new Dictionary<string, string>(StringComparer.Ordinal) { ["cursor"] = "\"42\"" };
        var (plain, plainClaim) = await s.ProcessingAsync();
        var (withResult, resultClaim) = await s.ProcessingAsync();
        var plainChildren = new[] { await s.AddAwaitingAsync(plain, ContinuationCondition.OnSuccess), await s.AddAwaitingAsync(plain, ContinuationCondition.OnFailure) };
        var resultChildren = new[] { await s.AddAwaitingAsync(withResult, ContinuationCondition.OnSuccess), await s.AddAwaitingAsync(withResult, ContinuationCondition.OnFailure) };

        var plainResolved = await s.Store.MarkJobSucceededAsync(plain, plainClaim.LeaseToken, "runner", parameters, Ct);
        var resultResolved = await s.Store.MarkJobSucceededWithResultAsync(withResult, resultClaim.LeaseToken, "runner", parameters, StoredResult.Of(SumJson), Ct);

        Resolution(resultResolved!, resultChildren).Should().Equal(Resolution(plainResolved!, plainChildren), "the result changes nothing else the success does");
        Resolution(resultResolved!, resultChildren).Should().Equal((0, JobState.Enqueued), (1, JobState.Cancelled));
        (await s.JobAsync(withResult)).Parameters.Should().BeEquivalentTo(parameters);
        (await s.JobAsync(plain)).Parameters.Should().BeEquivalentTo(parameters);
        for (var i = 0; i < 2; i++)
        {
            (await s.JobAsync(resultChildren[i])).State.Should().Be((await s.JobAsync(plainChildren[i])).State);
            Shape(await s.HistoryAsync(resultChildren[i])).Should().Equal(Shape(await s.HistoryAsync(plainChildren[i])));
        }

        Shape(await s.HistoryAsync(withResult)).Should().Equal(Shape(await s.HistoryAsync(plain)));
    }

    public static async Task TheArguments_AreCheckedAsync(ContinuationStore s)
    {
        var (id, claim) = await s.ProcessingAsync();
        var token = claim.LeaseToken;
        var result = StoredResult.Of(SumJson);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => s.Store.MarkJobSucceededWithResultAsync(id, token, "runner", null, null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => s.Store.MarkJobSucceededWithResultAsync(null!, token, "runner", null, result, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => s.Store.MarkJobSucceededWithResultAsync(id, null!, "runner", null, result, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => s.Store.MarkJobSucceededWithResultAsync(id, token, null!, null, result, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => s.Store.MarkJobSucceededWithResultAsync(id, token, " ", null, result, Ct)).Should().ThrowAsync<ArgumentException>();
        await FluentActions.Awaiting(() => s.Store.MarkJobSucceededWithResultAsync(id, token, "runner", null, result, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => s.Store.GetJobResultAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => s.Store.GetJobResultAsync(id, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await s.JobAsync(id)).State.Should().Be(JobState.Processing, "a refused call changes nothing");
        (await s.Store.GetJobResultAsync(id, Ct)).Should().BeNull();
    }

    public static async Task ARequeuedJob_HasNoResult_UntilItSucceedsAgain_WhichReplacesItAsync(ContinuationStore s)
    {
        var (id, first) = await s.ProcessingAsync();
        (await s.Store.MarkJobSucceededWithResultAsync(id, first.LeaseToken, "runner", null, StoredResult.Of(SumJson), Ct)).Should().NotBeNull();

        (await s.Store.RequeueJobAsync(id, "operator", JobState.Succeeded, Ct)).Should().NotBeNull();

        (await s.Store.GetJobResultAsync(id, Ct)).Should().BeNull("a requeued job has no result until it succeeds again");
        var second = await s.ClaimAsync(id);
        (await s.Store.GetJobResultAsync(id, Ct)).Should().BeNull();
        (await s.Store.MarkJobSucceededWithResultAsync(id, second.LeaseToken, "runner", null, StoredResult.Dropped(5_000_000), Ct)).Should().NotBeNull();
        (await s.Store.GetJobResultAsync(id, Ct)).Should().Be(StoredResult.Dropped(5_000_000), "the next success's result replaces the first");

        (await s.Store.RequeueJobAsync(id, "operator", JobState.Succeeded, Ct)).Should().NotBeNull();
        var third = await s.ClaimAsync(id);
        (await s.Store.MarkJobSucceededAsync(id, third.LeaseToken, "runner", null, Ct)).Should().NotBeNull();
        (await s.Store.GetJobResultAsync(id, Ct)).Should().BeNull("the requeue cleared the mark, and this success stored nothing");
    }

    public static async Task DeleteAndRetention_RemoveTheResultWithItsJobAsync(ContinuationStore s)
    {
        var retention = TimeSpan.FromHours(1);
        var (deleted, deletedClaim) = await s.ProcessingAsync();
        var (expired, expiredClaim) = await s.ProcessingAsync();
        var (kept, keptClaim) = await s.ProcessingAsync();
        (await s.Store.MarkJobSucceededWithResultAsync(deleted, deletedClaim.LeaseToken, "runner", null, StoredResult.Of(SumJson), Ct)).Should().NotBeNull();
        (await s.Store.MarkJobSucceededWithResultAsync(expired, expiredClaim.LeaseToken, "runner", null, StoredResult.Of(SumJson), Ct)).Should().NotBeNull();

        (await s.Store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();
        await s.AgeAsync(expired, retention * 2);
        (await s.Store.MarkJobSucceededWithResultAsync(kept, keptClaim.LeaseToken, "runner", null, StoredResult.Of(MultiByteJson), Ct)).Should().NotBeNull();
        var removed = await s.Store.RemoveExpiredJobsAsync(retention, retention, retention, 100, "cleaner", Ct);

        removed.Jobs.Select(j => j.Id).Should().Contain(expired).And.NotContain(kept);
        (await s.Store.GetJobResultAsync(deleted, Ct)).Should().BeNull("the result went with its deleted job");
        (await s.Store.GetJobResultAsync(expired, Ct)).Should().BeNull("the result went with its job at retention");
        (await s.Store.GetJobResultAsync(kept, Ct)).Should().Be(StoredResult.Of(MultiByteJson));
    }

    private static List<(int Child, JobState State)> Resolution(ResolvedContinuations resolved, JobId[] children) =>
        [.. resolved.Jobs.Select(j => (Array.IndexOf(children, j.Id), j.State)).OrderBy(r => r.Item1)];

    private static List<(JobState? From, JobState To, JobTransitionReason Reason, string Node)> Shape(IReadOnlyList<JobTransition> history) =>
        [.. history.Select(t => (t.From, t.To, t.Reason, t.Node))];
}
