using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// Unique keys in a bulk call: a held key under Ignore or ReplaceSchedule answers its holder while the rest of the call
/// is stored, a held key under Error stores none of the call, and two jobs of one call may not share a key.
/// </summary>
public sealed class EnqueueManyKeyTests
{
    private const string _key = KeyTest.Key;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly PlainJob[] _jobs = [new("p0", 0), new("p1", 1), new("p2", 2), new("p3", 3)];

    public static TheoryData<JobState, DuplicatePolicy> ActiveStatesUnderIgnoreAndReplaceSchedule()
    {
        var data = new TheoryData<JobState, DuplicatePolicy>();
        foreach (var state in KeyHolders.ActiveStates)
        {
            data.Add(state, DuplicatePolicy.Ignore);
            data.Add(state, DuplicatePolicy.ReplaceSchedule);
        }

        return data;
    }

    public static TheoryData<JobState> ActiveStates => KeyHolders.ActiveStates;

    [Theory]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "INV-102")]
    [MemberData(nameof(ActiveStatesUnderIgnoreAndReplaceSchedule))]
    public async Task ABulkCallWithAHeldKey_AnswersTheHolderForThatJob_AndStoresTheRest(JobState state, DuplicatePolicy policy)
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(state);
        var before = test.Snapshot(holder);

        var results = await test.Node.Client.EnqueueManyAsync(
            _jobs, job => job.Count == 2 ? new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = policy } : null, Ct);

        results[2].Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        var created = results.Where((_, index) => index != 2).ToList();
        created.Should().OnlyContain(r => !r.WasDuplicate).And.OnlyHaveUniqueItems();
        created.Select(r => test.Store.Job(r.JobId).State).Should().AllBeEquivalentTo(JobState.Enqueued);
        (await test.JobCountAsync()).Should().Be(4, "the holder and the three jobs whose keys were free");
        test.Snapshot(holder).Should().BeEquivalentTo(before, "the holder is left as it was, a scheduled one's time included");
        test.Events.All.Select(e => (e.Event, e.Job.JobId)).Should().Equal(created.Select(r => ("OnEnqueued", r.JobId)), "only the created jobs are announced");
        var ignored = test.Node.Logged("DuplicateJobIgnored").Should().ContainSingle().Which;
        (ignored.EventId.Id, ignored.Value("ExistingJobId"), ignored.Value("Policy")).Should().Be((2004, (object?)holder, (object?)policy));
        ignored.Message.Should().NotContain(_key);
        test.Node.Logged("DuplicateJobRescheduled").Should().BeEmpty("a bulk call schedules nothing");
    }

    [Theory]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "INV-102")]
    [MemberData(nameof(ActiveStates))]
    public async Task ABulkCallWithAKeyHeldUnderError_StoresNoneOfItsJobs_AndFailsNamingTheHolder(JobState state)
    {
        const string key = "customer-ada@example.com";
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(state, key);
        var before = test.Snapshot(holder);

        var thrown = (await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync(
                _jobs,
                job => job.Count == 2 ? new EnqueueOptions { UniqueKey = key, DuplicatePolicy = DuplicatePolicy.Error } : new EnqueueOptions { UniqueKey = $"free-{job.Count}" },
                Ct))
            .Should().ThrowAsync<DuplicateJobException>()).Which;

        (thrown.JobName, thrown.UniqueKey, thrown.ExistingJobId).Should().Be(("PlainJob", key, holder));
        thrown.Message.Should().NotContain(key, "a key can carry application data, and messages end up in logs");
        (await test.JobCountAsync()).Should().Be(1, "none of the call's jobs was stored, the ones with free keys included");
        test.Snapshot(holder).Should().BeEquivalentTo(before);
        test.Events.All.Should().BeEmpty();
        var rejected = test.Node.Logged("DuplicateJobRejected").Should().ContainSingle().Which;
        (rejected.EventId.Id, rejected.Level, rejected.Value("JobName"), rejected.Value("ExistingJobId"))
            .Should().Be((2006, LogLevel.Debug, (object?)"PlainJob", (object?)holder));
        test.Node.Logs.Entries.Should().NotContain(e => e.EventId.Id == 2200 || e.EventId.Id == 2001, "the store did not fail; the call was refused");
        (await test.Node.Client.EnqueueAsync(new PlainJob("p9", 9), new EnqueueOptions { UniqueKey = "free-0" }, Ct)).WasDuplicate
            .Should().BeFalse("the refused call took none of its free keys");
    }

    [Fact]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "INV-123")]
    [Trait("Req", "INV-102")]
    public async Task EachJobsOwnKey_IsHeldUnderTheJobTypesPolicy_WhenItsOptionsGiveNone()
    {
        // AttributedJob carries [Unique(Policy = Error)].
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(JobState.Enqueued, "attributed-1");

        var thrown = await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync(
                [new AttributedJob(), new AttributedJob(), new AttributedJob()],
                SequentialKeys(),
                Ct))
            .Should().ThrowAsync<DuplicateJobException>();

        (thrown.Which.JobName, thrown.Which.ExistingJobId).Should().Be(("AttributedJob", holder));
        (await test.JobCountAsync()).Should().Be(1);
    }

    [Theory]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-152")]
    [InlineData(DuplicatePolicy.Ignore, false)]
    [InlineData(DuplicatePolicy.ReplaceSchedule, false)]
    [InlineData(DuplicatePolicy.Error, false)]
    [InlineData(DuplicatePolicy.Ignore, true)]
    [InlineData(DuplicatePolicy.Error, true)]
    public async Task TwoJobsOfOneCallWithTheSameKey_AreRefused_NamingBothIndexes_WhateverThePolicyOrHolder(DuplicatePolicy policy, bool held)
    {
        await using var test = await KeyTest.StartAsync();
        var jobs = held ? 1 : 0;
        if (held)
        {
            await test.HolderAsync(JobState.Enqueued);
        }

        var thrown = (await FluentActions.Awaiting(() => test.Node.Client.EnqueueManyAsync(
                _jobs, job => job.Count is 1 or 3 ? new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = policy } : null, Ct))
            .Should().ThrowAsync<ArgumentException>()).Which;

        thrown.Should().NotBeOfType<DuplicateJobException>();
        thrown.Message.Should().StartWith("The jobs at indexes 1 and 3 have the same unique key, so nothing was stored.").And.NotContain(_key);
        (await test.JobCountAsync()).Should().Be(jobs);
        test.Node.Store.BulkCreateCalls.Should().Be(0);
        test.Node.Logs.Entries.Should().NotContain(e => e.EventId.Id >= 2000, "the caller's mistake is thrown, not logged");
    }

    [Theory]
    [Trait("Req", "INV-102")]
    [Trait("Req", "REQ-150")]
    [InlineData("order-42", "Order-42")]
    [InlineData("straße", "strasse")]
    public async Task KeysThatDifferInAnyCharacter_AreDifferentKeysInOneCall(string first, string second)
    {
        await using var test = await KeyTest.StartAsync();

        var results = await test.Node.Client.EnqueueManyAsync(
            _jobs[..2], job => new EnqueueOptions { UniqueKey = job.Count == 0 ? first : second }, Ct);

        results.Should().OnlyContain(r => !r.WasDuplicate);
        results.Select(r => test.Store.Job(r.JobId).UniqueKey).Should().Equal(first, second);
    }

    private static Func<AttributedJob, EnqueueOptions?> SequentialKeys()
    {
        var next = 0;
        return _ => new EnqueueOptions { UniqueKey = $"attributed-{next++}" };
    }
}
