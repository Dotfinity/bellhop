using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The throttles page's read checked the same way on every store: each store's tests call these with a store of its
/// own, empty and with its schema in place. Every key with a setting or a processing holder of any namespace is listed,
/// ascending by key compared ordinally, with its settings; how many jobs of every namespace hold it; the store
/// namespace's holders, ascending by id and at most <see cref="ThrottleKeyState.MaxListedHolders"/>; and how many of the
/// namespace's enqueued jobs wait for it, and since when the longest of them has.
/// </summary>
internal static class ThrottleKeyStoreChecks
{
    /// <summary>The queue every job of the checks is created in.</summary>
    public const string Queue = "throttled";

    public const string Name = "PlainJob";

    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A job with the concurrency key and rate-limit key given.</summary>
    public static NewJob Keyed(string? key, string? rateKey = null, TimeSpan? delay = null, int maxAttempts = 5) =>
        new(Name, "{}", Queue, delay: delay, maxAttempts: maxAttempts, concurrencyKey: key, rateLimitKey: rateKey);

    /// <summary>Creates a job with <paramref name="key"/> and claims it by its id, so it holds the key.</summary>
    public static async Task<(JobId Id, string LeaseToken)> HolderAsync(IJobStore store, string? key, string? rateKey = null, int maxAttempts = 5)
    {
        var id = (await store.CreateJobAsync(Keyed(key, rateKey, maxAttempts: maxAttempts), "client", Ct)).JobId;
        var claim = await store.ClaimJobByIdAsync(id, "runner", Lease, Ct);
        claim.Claimed.Should().NotBeNull("job {0} may hold key {1} ({2})", id, key, claim.Outcome);
        return (id, claim.Claimed!.LeaseToken);
    }

    /// <summary>Creates an enqueued job with <paramref name="key"/>, which waits for it.</summary>
    public static async Task<JobId> WaitingAsync(IJobStore store, string key) =>
        (await store.CreateJobAsync(Keyed(key), "client", Ct)).JobId;

    /// <summary>Every key, read in one call.</summary>
    public static Task<IReadOnlyList<ThrottleKeyState>> AllAsync(IJobStore store) => store.GetThrottleKeysAsync(null, 1000, Ct);

    /// <summary>When the job last entered <see cref="JobState.Enqueued"/>, as its history records it.</summary>
    public static async Task<DateTimeOffset> EnqueuedAtAsync(IJobStore store, JobId id)
    {
        var history = await store.GetJobHistoryAsync(id, Ct) ?? throw new InvalidOperationException($"The store has no job {id}.");
        return history.Last(t => t.To == JobState.Enqueued).At;
    }

    public static async Task EveryKeyWithASettingOrAHolder_IsListedInOrdinalOrder_WithItsSettings_AndNoOtherAsync(IJobStore store)
    {
        (await AllAsync(store)).Should().BeEmpty("a new store has no throttle key");
        var minute = new RateLimit(5, TimeSpan.FromMinutes(1), RateLimitWindow.Fixed);
        var hour = new RateLimit(2, TimeSpan.FromHours(1), RateLimitWindow.Sliding);
        var day = new RateLimit(10, TimeSpan.FromDays(1), RateLimitWindow.Fixed);
        await store.SetConcurrencyKeyMaxAsync("max-only", 3, Ct);
        await store.SetRateLimitAsync("rate-fixed", minute, Ct);
        await store.SetRateLimitAsync("rate-sliding", hour, Ct);
        await store.SetConcurrencyKeyMaxAsync("both", 2, Ct);
        await store.SetRateLimitAsync("both", day, Ct);
        await store.SetConcurrencyKeyMaxAsync("Key", 4, Ct);
        await store.SetConcurrencyKeyMaxAsync("key", 5, Ct);
        await store.SetConcurrencyKeyMaxAsync("Ärger", 6, Ct);
        await store.SetConcurrencyKeyMaxAsync("removed", 4, Ct);
        await store.SetConcurrencyKeyMaxAsync("removed", null, Ct);
        await store.SetRateLimitAsync("removed-rate", minute, Ct);
        await store.SetRateLimitAsync("removed-rate", null, Ct);

        // A mutex held by a job is listed without a setting; a key only waited for is not; a rate-limit key is no
        // concurrency key, so a job started under it holds nothing.
        var held = await HolderAsync(store, "held");
        await WaitingAsync(store, "waiting-only");
        await HolderAsync(store, key: null, rateKey: "rate-fixed");

        string[] order = ["Key", "both", "held", "key", "max-only", "rate-fixed", "rate-sliding", "Ärger"];
        order.Should().BeInAscendingOrder(StringComparer.Ordinal);
        (await AllAsync(store)).Should().BeEquivalentTo(
            [
                State("Key", max: 4),
                State("both", max: 2, rate: day),
                State("held", running: 1, holders: [held.Id]),
                State("key", max: 5),
                State("max-only", max: 3),
                State("rate-fixed", rate: minute),
                State("rate-sliding", rate: hour),
                State("Ärger", max: 6),
            ],
            o => o.WithStrictOrdering(),
            "every key with a Max, a rate limit or a holder is listed, ordinally by key, keys differing in case apart; a removed setting and a key only waited for are not");
    }

    public static async Task Running_CountsTheHoldersOfEveryNamespace_AndHoldersAndWaitingOnlyTheStoresOwnAsync(IJobStore a, IJobStore b, TimeSpan resolution)
    {
        await a.SetConcurrencyKeyMaxAsync("shared", 5, Ct);
        var inA = new[] { (await HolderAsync(a, "shared")).Id, (await HolderAsync(a, "shared")).Id };
        var inB = (await HolderAsync(b, "shared")).Id;
        var bOnly = (await HolderAsync(b, "b-held")).Id;
        var waitingInA = await WaitingAsync(a, "shared");
        var waitingInB = new[] { await WaitingAsync(b, "shared"), await WaitingAsync(b, "shared") };
        var sinceInA = await EnqueuedAtAsync(a, waitingInA);
        var sinceInB = await EnqueuedAtAsync(b, waitingInB[0]);

        var fromA = await AllAsync(a);
        var fromB = await AllAsync(b);

        fromA.Select(k => k.Key).Should().Equal(["b-held", "shared"], "a key another namespace's job holds is listed in every namespace");
        fromB.Select(k => k.Key).Should().Equal(["b-held", "shared"]);
        Shape(fromA[0]).Should().Be(((int?)null, 1L, "", 0L), "B's holder counts in Running everywhere, but A has no holder of it");
        Shape(fromB[0]).Should().Be(((int?)null, 1L, bOnly.Value, 0L));
        Shape(fromA[1]).Should().Be(((int?)5, 3L, Ids(inA), 1L), "Running counts every namespace's holders, Holders and Waiting A's own");
        Shape(fromB[1]).Should().Be(((int?)5, 3L, inB.Value, 2L), "Running counts every namespace's holders, Holders and Waiting B's own");
        fromA[1].WaitingSince.Should().BeCloseTo(sinceInA, resolution, "A's waiting job is A's longest-waiting");
        fromB[1].WaitingSince.Should().BeCloseTo(sinceInB, resolution, "B's first waiting job is B's longest-waiting");
    }

    public static async Task Holders_AreTheNamespacesHoldersAscendingById_AtMostTheListedMost_AndRunningCountsThemAllAsync(IJobStore store)
    {
        const int crowd = ThrottleKeyState.MaxListedHolders + 2;
        await store.SetConcurrencyKeyMaxAsync("crowd", crowd + 3, Ct);
        await store.SetConcurrencyKeyMaxAsync("pair", 2, Ct);
        var holders = new List<JobId>();
        for (var i = 0; i < crowd; i++)
        {
            holders.Add((await HolderAsync(store, "crowd")).Id);
        }

        var pair = new[] { (await HolderAsync(store, "pair")).Id, (await HolderAsync(store, "pair")).Id };

        var keys = await AllAsync(store);

        keys.Select(k => k.Key).Should().Equal("crowd", "pair");
        var crowded = keys[0];
        crowded.Running.Should().Be(crowd, "Running counts every holder, however many are listed");
        crowded.Holders.Select(id => id.Value).Should().Equal(
            holders.Select(id => id.Value).Order(StringComparer.Ordinal).Take(ThrottleKeyState.MaxListedHolders),
            "the holders listed are the first {0} by id, ascending ordinally", ThrottleKeyState.MaxListedHolders);
        keys[1].Holders.Select(id => id.Value).Should().Equal(pair.Select(id => id.Value).Order(StringComparer.Ordinal));
        keys[1].Running.Should().Be(2);
    }

    public static async Task Waiting_CountsTheEnqueuedJobsOfTheKey_AndWaitingSinceIsWhenTheLongestWaitingOneEnteredEnqueuedAsync(ConformanceStore s)
    {
        var store = s.Store;
        await store.SetConcurrencyKeyMaxAsync("k", 1, Ct);

        // Jobs of the key in other states, made while the key is free: none of them waits for it.
        var failed = await HolderAsync(store, "k");
        (await store.EndRunAsync(failed.Id, failed.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct))
            .Should().NotBeNull();
        var deadLetter = await HolderAsync(store, "k", maxAttempts: 1);
        (await store.EndRunAsync(deadLetter.Id, deadLetter.LeaseToken, "runner", RunOutcome.Failed(ContinuationStore.Failure, null, JobTransitionReason.AttemptsExhausted), Ct))
            .Should().NotBeNull();
        await store.CreateJobAsync(Keyed("k", delay: TimeSpan.FromDays(1)), "client", Ct);
        var cancelled = await WaitingAsync(store, "k");
        (await store.CancelJobAsync(cancelled, "operator", Ct))!.Changed.Should().BeTrue();
        var holder = await HolderAsync(store, "k");

        var first = await WaitingAsync(store, "k");
        await s.PassTimeAsync(TimeSpan.FromMinutes(1), Ct);
        var second = await WaitingAsync(store, "k");
        await s.PassTimeAsync(TimeSpan.FromHours(1), Ct);

        var key = (await AllAsync(store)).Should().ContainSingle().Subject;
        (key.Key, key.Running, key.Waiting).Should().Be(("k", 1L, 2L), "only the enqueued jobs of the key wait for it");
        key.Holders.Should().Equal([holder.Id]);
        key.WaitingSince.Should().BeCloseTo(await EnqueuedAtAsync(store, first), s.TimeResolution, "the first enqueued job has waited longest");

        // A requeued job waits from its requeue, not from its creation an hour and more before.
        (await store.RequeueJobAsync(deadLetter.Id, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
        (await store.CancelJobAsync(first, "operator", Ct))!.Changed.Should().BeTrue();
        (await store.CancelJobAsync(second, "operator", Ct))!.Changed.Should().BeTrue();

        key = (await AllAsync(store)).Should().ContainSingle().Subject;
        key.Waiting.Should().Be(1);
        var requeuedAt = await EnqueuedAtAsync(store, deadLetter.Id);
        key.WaitingSince.Should().BeCloseTo(requeuedAt, s.TimeResolution, "the requeued job entered Enqueued when it was requeued");
        (requeuedAt - (await store.GetJobAsync(deadLetter.Id, Ct))!.CreatedAt).Should().BeGreaterThan(TimeSpan.FromHours(1));

        (await store.CancelJobAsync(deadLetter.Id, "operator", Ct))!.Changed.Should().BeTrue();
        key = (await AllAsync(store)).Should().ContainSingle().Subject;
        (key.Waiting, key.WaitingSince).Should().Be((0L, (DateTimeOffset?)null), "none waits now");
    }

    public static async Task AKeyWithNeitherASettingNorAHolder_IsNotListed_HoweverManyWaitAsync(IJobStore store)
    {
        var holder = await HolderAsync(store, "mutex");
        await WaitingAsync(store, "mutex");
        await WaitingAsync(store, "mutex");
        (await AllAsync(store)).Should().ContainSingle().Which.Should().BeEquivalentTo(State("mutex", running: 1, holders: [holder.Id], waiting: 2), o => o.Excluding(k => k.WaitingSince));

        (await store.EndRunAsync(holder.Id, holder.LeaseToken, "runner", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

        (await AllAsync(store)).Should().BeEmpty("the mutex has no setting and no holder now, though two jobs wait for it");
    }

    public static async Task PagingByTheLastKey_ReturnsEveryKeyOnce_InOrdinalOrder_WhateverTheCountAsync(IJobStore store)
    {
        // A key of U+E000 to U+FFFF and a held key outside the BMP: ordinally, by UTF-16 code unit, the surrogate pair
        // comes first, where a store ordering by code point or by UTF-8 byte puts it last.
        var fullWidth = ((char)0xFF21).ToString();
        const string emoji = "\U0001F600";
        string[] keys = ["B", "a1", "a2", "b3", "c", "é", fullWidth];
        foreach (var (key, i) in keys.Select((k, i) => (k, i)))
        {
            await store.SetConcurrencyKeyMaxAsync(key, i + 1, Ct);
        }

        await HolderAsync(store, "held");
        await HolderAsync(store, emoji);
        var all = keys.Append("held").Append(emoji).Order(StringComparer.Ordinal).ToList();
        all[^2..].Should().Equal([emoji, fullWidth], "a surrogate pair sorts below U+FF21 by code unit");

        foreach (var maxCount in new[] { 1, 2, 3, all.Count - 1, all.Count, all.Count + 1 })
        {
            var read = new List<string>();
            string? after = null;
            while (true)
            {
                var page = await store.GetThrottleKeysAsync(after, maxCount, Ct);
                page.Count.Should().BeLessThanOrEqualTo(maxCount, "a read holds at most its count");
                read.AddRange(page.Select(k => k.Key));
                if (page.Count < maxCount)
                {
                    break;
                }

                after = page[^1].Key;
                read.Count.Should().BeLessThanOrEqualTo(all.Count, "paging by {0} ends", maxCount);
            }

            read.Should().Equal(all, "reads of {0} after the last key give every key once, ordinally", maxCount);
        }

        (await store.GetThrottleKeysAsync("b", 1000, Ct)).Select(k => k.Key).Should().Equal(
            all.Where(k => string.CompareOrdinal(k, "b") > 0), "a key need not be listed to read after it");
        (await store.GetThrottleKeysAsync("é", 1000, Ct)).Select(k => k.Key).Should().Equal([emoji, fullWidth], "both follow U+00E9");
        (await store.GetThrottleKeysAsync(emoji, 1000, Ct)).Select(k => k.Key).Should().Equal([fullWidth], "U+FF21 follows the surrogate pair");
        (await store.GetThrottleKeysAsync(fullWidth, 1000, Ct)).Should().BeEmpty("no key follows the last");
    }

    public static async Task InvalidArguments_AndCancelledCalls_AreRefusedWithTheDocumentedException_AndChangeNothingAsync(IJobStore store)
    {
        await store.SetConcurrencyKeyMaxAsync("k", 2, Ct);
        var before = await AllAsync(store);

        foreach (var maxCount in new[] { 0, -1, int.MinValue, 1001, int.MaxValue })
        {
            (await FluentActions.Awaiting(() => store.GetThrottleKeysAsync(null, maxCount, Ct))
                .Should().ThrowExactlyAsync<ArgumentOutOfRangeException>("reading {0} keys is refused", maxCount)).Which.ParamName.Should().Be("maxCount");
        }

        foreach (var after in new[] { "", " ", " k", "k ", "a\0b", "a\nb", new string('k', NewJob.MaxThrottleKeyLength + 1) })
        {
            (await FluentActions.Awaiting(() => store.GetThrottleKeysAsync(after, 10, Ct))
                .Should().ThrowExactlyAsync<ArgumentException>("a key no store can keep is refused")).Which.ParamName.Should().Be("after");
        }

        (await store.GetThrottleKeysAsync(new string('k', NewJob.MaxThrottleKeyLength), 1, Ct)).Should().BeEmpty("the longest key is a valid cursor");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await FluentActions.Awaiting(() => store.GetThrottleKeysAsync(null, 10, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await AllAsync(store)).Should().BeEquivalentTo(before, o => o.WithStrictOrdering(), "a refused read changes nothing");
    }

    /// <summary>The state a check expects of a key, with nothing waiting unless it says so.</summary>
    public static ThrottleKeyState State(
        string key, int? max = null, RateLimit? rate = null, long running = 0, IReadOnlyList<JobId>? holders = null, long waiting = 0) => new()
        {
            Key = key,
            ConcurrencyKeyMax = max,
            RateLimit = rate,
            Running = running,
            Holders = holders ?? [],
            Waiting = waiting,
        };

    private static (int? Max, long Running, string Holders, long Waiting) Shape(ThrottleKeyState state) =>
        (state.ConcurrencyKeyMax, state.Running, Ids(state.Holders), state.Waiting);

    private static string Ids(IEnumerable<JobId> ids) => string.Join(",", ids.Select(id => id.Value).Order(StringComparer.Ordinal));
}
