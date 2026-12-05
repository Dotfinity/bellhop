using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Jobs;

/// <summary>
/// Creating a job with a unique key through the client: which states hold a key, what Ignore and Error do with a call
/// whose key is held, which policy decides, and the keys and policies a call may give.
/// </summary>
public sealed class UniqueKeyTests
{
    private const string _key = KeyTest.Key;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState> ActiveStates => KeyHolders.ActiveStates;

    public static TheoryData<JobState, DuplicatePolicy> FinishedStatesUnderEveryPolicy()
    {
        var data = new TheoryData<JobState, DuplicatePolicy>();
        foreach (var state in KeyHolders.FinishedStates)
        {
            foreach (var policy in Enum.GetValues<DuplicatePolicy>())
            {
                data.Add(state, policy);
            }
        }

        return data;
    }

    [Theory]
    [Trait("Req", "REQ-107")]
    [Trait("Req", "REQ-150")]
    [MemberData(nameof(ActiveStates))]
    public async Task Enqueue_WithAKeyAnActiveJobHolds_AndNoPolicy_CreatesNothing_AndReturnsTheHoldersId(JobState state)
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(state);
        var before = test.Snapshot(holder);

        var result = await test.Node.Client.EnqueueAsync(new PlainJob("p2", 2), new EnqueueOptions { UniqueKey = _key }, Ct);

        result.Should().Be(new EnqueueResult(holder, WasDuplicate: true), "Ignore is the default policy");
        (await test.JobCountAsync()).Should().Be(1, "no job was created");
        test.Snapshot(holder).Should().BeEquivalentTo(before, "the holder is left as it was");
        test.Events.All.Should().BeEmpty("nothing was enqueued, so no OnEnqueued is raised");
    }

    [Theory]
    [Trait("Req", "REQ-107")]
    [Trait("Req", "REQ-120")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-152")]
    [MemberData(nameof(FinishedStatesUnderEveryPolicy))]
    public async Task Enqueue_WithAKeyOnlyAFinishedJobHeld_CreatesAJobHoldingIt(JobState state, DuplicatePolicy policy)
    {
        await using var test = await KeyTest.StartAsync();
        var finished = await test.HolderAsync(state);
        var before = test.Snapshot(finished);

        var result = await test.Node.Client.EnqueueAsync(new PlainJob("p2", 2), new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = policy }, Ct);

        result.WasDuplicate.Should().BeFalse($"a {state} job no longer holds its key");
        result.JobId.Should().NotBe(finished);
        var created = test.Store.Job(result.JobId);
        (created.State, created.UniqueKey, created.Name, created.Queue).Should().Be((JobState.Enqueued, _key, "PlainJob", "default"));
        test.Snapshot(finished).Should().BeEquivalentTo(before);
        var enqueued = test.Events.All.Should().ContainSingle().Which;
        (enqueued.Event, enqueued.Job.JobId).Should().Be(("OnEnqueued", result.JobId));
    }

    [Theory]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-150")]
    [MemberData(nameof(ActiveStates))]
    public async Task KeyTakenAgainAfterItsHolderFinished_IsHeldByTheNewJob(JobState newHoldersState)
    {
        await using var test = await KeyTest.StartAsync();
        var first = (await test.Node.Client.EnqueueAsync(new PlainJob("p1", 1), new EnqueueOptions { UniqueKey = _key }, Ct)).JobId;
        await test.Store.CancelJobAsync(first, "operator", Ct);
        var second = await test.HolderAsync(newHoldersState);

        var third = await test.Node.Client.EnqueueAsync(new PlainJob("p3", 3), new EnqueueOptions { UniqueKey = _key }, Ct);

        third.Should().Be(new EnqueueResult(second, WasDuplicate: true), "the key's holder is now the job that took it last");
    }

    [Theory]
    [Trait("Req", "REQ-150")]
    [MemberData(nameof(ActiveStates))]
    public async Task EveryCreatingCallUnderIgnore_WithAHeldKey_CreatesNothing_RaisesNoOnEnqueued_AndLogsTheDuplicate(JobState state)
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(state);
        var before = test.Snapshot(holder);

        var results = new List<EnqueueResult>();
        foreach (var call in EnqueueTests.CreatingCalls(test.Node.Client, new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = DuplicatePolicy.Ignore }))
        {
            results.Add(await call());
        }

        results.Should().AllBeEquivalentTo(new EnqueueResult(holder, WasDuplicate: true));
        (await test.JobCountAsync()).Should().Be(1);
        test.Snapshot(holder).Should().BeEquivalentTo(before, "Ignore leaves the holder as it was, a scheduled one's time included");
        test.Events.All.Should().BeEmpty();
        var logged = test.Node.Logged("DuplicateJobIgnored");
        logged.Should().HaveCount(3);
        logged.Should().AllSatisfy(entry =>
        {
            (entry.EventId.Id, entry.Level).Should().Be((2004, LogLevel.Debug));
            (entry.Value("JobName"), entry.Value("ExistingJobId"), entry.Value("Policy"))
                .Should().Be(((object?)"PlainJob", (object?)holder, (object?)DuplicatePolicy.Ignore));
            entry.Message.Should().NotContain(_key, "a key can carry application data");
        });
    }

    [Theory]
    [Trait("Req", "REQ-150")]
    [MemberData(nameof(ActiveStates))]
    public async Task EnqueueUnderReplaceSchedule_WithAHeldKey_IsTreatedAsIgnore_EvenForAScheduledHolder(JobState state)
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(state);
        var before = test.Snapshot(holder);

        var result = await test.Node.Client.EnqueueAsync(
            new PlainJob("p2", 2), new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = DuplicatePolicy.ReplaceSchedule }, Ct);

        result.Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        (await test.JobCountAsync()).Should().Be(1);
        test.Snapshot(holder).Should().BeEquivalentTo(before, "an enqueue does not schedule, so there is no time to move to");
        test.Node.Logged("DuplicateJobIgnored").Should().ContainSingle().Which.Value("Policy").Should().Be(DuplicatePolicy.ReplaceSchedule);
        test.Node.Logged("DuplicateJobRescheduled").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "INV-100")]
    public async Task CallForAnotherJobNameAndQueue_WithAHeldKey_IsStillADuplicate()
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(JobState.Enqueued);

        var result = await test.Node.Client.EnqueueAsync(
            new SendWelcomeEmail("ada@example.com"), new EnqueueOptions { UniqueKey = _key, Queue = "mail" }, Ct);

        result.Should().Be(new EnqueueResult(holder, WasDuplicate: true), "a key's scope is the namespace, not the job name or queue");
        (await test.JobCountAsync()).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-120")]
    public async Task CallsWithoutAKey_CreateAJobEachTime_WhateverThePolicy()
    {
        await using var test = await KeyTest.StartAsync();

        var results = new List<EnqueueResult>();
        foreach (var policy in Enum.GetValues<DuplicatePolicy>())
        {
            foreach (var call in EnqueueTests.CreatingCalls(test.Node.Client, new EnqueueOptions { DuplicatePolicy = policy }))
            {
                results.Add(await call());
            }
        }

        results.Add(await test.Node.Client.EnqueueAsync(new AttributedJob(), ct: Ct));
        results.Add(await test.Node.Client.EnqueueAsync(new AttributedJob(), ct: Ct));

        results.Should().HaveCount(11).And.OnlyContain(r => !r.WasDuplicate);
        results.Select(r => r.JobId).Should().OnlyHaveUniqueItems();
        (await test.JobCountAsync()).Should().Be(11);
        (await KeyHolders.AllJobsAsync(test.Store)).Should().OnlyContain(job => job.UniqueKey == null);
    }

    public static TheoryData<string, DuplicatePolicy> CallKindsUnderEveryPolicy()
    {
        var data = new TheoryData<string, DuplicatePolicy>();
        foreach (var kind in new[] { "enqueue", "future time", "past time", "now", "future delay", "zero delay", "negative delay" })
        {
            foreach (var policy in Enum.GetValues<DuplicatePolicy>())
            {
                data.Add(kind, policy);
            }
        }

        return data;
    }

    [Theory]
    [Trait("Req", "REQ-120")]
    [Trait("Req", "REQ-121")]
    [Trait("Req", "REQ-182")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-152")]
    [MemberData(nameof(CallKindsUnderEveryPolicy))]
    public async Task CallWithAFreeKey_CreatesTheJobAsWithoutAKey_HoldingTheKey(string kind, DuplicatePolicy policy)
    {
        await using var test = await KeyTest.StartAsync();
        var options = new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = policy };
        var now = KeyTest.StoreStart;
        var client = test.Node.Client;
        var job = new PlainJob("p1", 1);

        var (result, state, scheduledAt) = kind switch
        {
            "enqueue" => (await client.EnqueueAsync(job, options, Ct), JobState.Enqueued, (DateTimeOffset?)null),
            "future time" => (await client.ScheduleAsync(job, now.AddHours(1), options, Ct), JobState.Scheduled, now.AddHours(1)),
            "past time" => (await client.ScheduleAsync(job, now.AddHours(-1), options, Ct), JobState.Enqueued, now.AddHours(-1)),
            "now" => (await client.ScheduleAsync(job, now, options, Ct), JobState.Enqueued, now),
            "future delay" => (await client.ScheduleAsync(job, TimeSpan.FromMinutes(5), options, Ct), JobState.Scheduled, now.AddMinutes(5)),
            "zero delay" => (await client.ScheduleAsync(job, TimeSpan.Zero, options, Ct), JobState.Enqueued, now),
            _ => (await client.ScheduleAsync(job, TimeSpan.FromMinutes(-5), options, Ct), JobState.Enqueued, now.AddMinutes(-5)),
        };

        result.Should().Be(new EnqueueResult(Payloads.NthId(1), WasDuplicate: false));
        var stored = test.Store.Job(result.JobId);
        (stored.State, stored.ScheduledAt, stored.UniqueKey).Should().Be((state, scheduledAt, _key));
        test.Events.All.Should().ContainSingle().Which.Event.Should().Be("OnEnqueued");
        test.Node.Logs.Entries.Select(e => e.EventId.Id).Should().NotContain([2004, 2005, 2006]);
    }

    [Theory]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "INV-100")]
    [InlineData("order-42", "Order-42")]
    [InlineData("order-42", "ORDER-42")]
    [InlineData("café", "café")]
    [InlineData("straße", "strasse")]
    public async Task KeysThatDifferInAnyCharacter_AreDifferentKeys(string first, string second)
    {
        await using var test = await KeyTest.StartAsync();

        var a = await test.Node.Client.EnqueueAsync(new PlainJob("a", 1), new EnqueueOptions { UniqueKey = first }, Ct);
        var b = await test.Node.Client.EnqueueAsync(new PlainJob("b", 2), new EnqueueOptions { UniqueKey = second }, Ct);

        (a.WasDuplicate, b.WasDuplicate).Should().Be((false, false), "keys are compared ordinally, with no case or culture folding");
        a.JobId.Should().NotBe(b.JobId);
    }

    public static TheoryData<bool, DuplicatePolicy?, DuplicatePolicy?, DuplicatePolicy> PolicyLayers() => new()
    {
        // [Unique(Policy = Error)] on AttributedJob; BareJob has no attribute.
        { true, null, null, DuplicatePolicy.Error },
        { true, DuplicatePolicy.Ignore, null, DuplicatePolicy.Ignore },
        { true, DuplicatePolicy.ReplaceSchedule, null, DuplicatePolicy.ReplaceSchedule },
        { true, null, DuplicatePolicy.Ignore, DuplicatePolicy.Ignore },
        { true, DuplicatePolicy.Ignore, DuplicatePolicy.Error, DuplicatePolicy.Error },
        { true, DuplicatePolicy.Ignore, DuplicatePolicy.ReplaceSchedule, DuplicatePolicy.ReplaceSchedule },
        { true, DuplicatePolicy.ReplaceSchedule, DuplicatePolicy.Ignore, DuplicatePolicy.Ignore },
        { false, null, null, DuplicatePolicy.Ignore },
        { false, DuplicatePolicy.Error, null, DuplicatePolicy.Error },
        { false, DuplicatePolicy.Error, DuplicatePolicy.ReplaceSchedule, DuplicatePolicy.ReplaceSchedule },
    };

    [Theory]
    [Trait("Req", "INV-123")]
    [Trait("Req", "REQ-107")]
    [Trait("Req", "TECH-17")]
    [Trait("Req", "TECH-20")]
    [MemberData(nameof(PolicyLayers))]
    public async Task DuplicatePolicy_IsTheCallsThenTheFluentThenTheAttributesThenIgnore(
        bool attributed, DuplicatePolicy? fluent, DuplicatePolicy? perCall, DuplicatePolicy expected)
    {
        await using var test = await KeyTest.StartAsync(bellhop =>
        {
            if (fluent is { } policy)
            {
                if (attributed)
                {
                    bellhop.ConfigureJob<AttributedJob>(job => job.Unique(policy));
                }
                else
                {
                    bellhop.ConfigureJob<BareJob>(job => job.Unique(policy));
                }
            }
        });
        object job = attributed ? new AttributedJob() : new BareJob();
        var t1 = KeyTest.StoreStart.AddHours(1);
        var t2 = KeyTest.StoreStart.AddHours(2);
        var holder = (await test.Node.Client.ScheduleAsync(job, t1, new EnqueueOptions { UniqueKey = _key }, Ct)).JobId;

        var second = FluentActions.Awaiting(() => test.Node.Client.ScheduleAsync(
            job, t2, new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = perCall }, Ct));

        if (expected == DuplicatePolicy.Error)
        {
            (await second.Should().ThrowAsync<DuplicateJobException>()).Which.ExistingJobId.Should().Be(holder);
        }
        else
        {
            (await second.Should().NotThrowAsync()).Which.Should().Be(new EnqueueResult(holder, WasDuplicate: true));
        }

        test.Store.Job(holder).ScheduledAt.Should().Be(expected == DuplicatePolicy.ReplaceSchedule ? t2 : t1, $"{expected} decides");
        (await test.JobCountAsync()).Should().Be(1);
    }

    [Theory]
    [Trait("Req", "REQ-152")]
    [Trait("Req", "REQ-107")]
    [MemberData(nameof(ActiveStates))]
    public async Task EveryCreatingCallUnderError_WithAHeldKey_FailsNamingTheHolder_AndCreatesNothing(JobState state)
    {
        const string key = "customer-ada@example.com";
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(state, key);
        var before = test.Snapshot(holder);

        foreach (var call in EnqueueTests.CreatingCalls(test.Node.Client, new EnqueueOptions { UniqueKey = key, DuplicatePolicy = DuplicatePolicy.Error }))
        {
            var thrown = (await FluentActions.Awaiting(call).Should().ThrowAsync<DuplicateJobException>()).Which;
            (thrown.JobName, thrown.UniqueKey, thrown.ExistingJobId).Should().Be(("PlainJob", key, holder));
            thrown.Should().BeAssignableTo<InvalidOperationException>();
            thrown.Message.Should().Contain(holder.ToString()).And.Contain("\"PlainJob\"").And.Contain("Error")
                .And.NotContain(key, "a key can carry application data, and messages end up in logs");
        }

        (await test.JobCountAsync()).Should().Be(1);
        test.Snapshot(holder).Should().BeEquivalentTo(before);
        test.Events.All.Should().BeEmpty();
        var logged = test.Node.Logged("DuplicateJobRejected");
        logged.Should().HaveCount(3);
        logged.Should().AllSatisfy(entry =>
        {
            (entry.EventId.Id, entry.Level, entry.Value("JobName"), entry.Value("ExistingJobId"))
                .Should().Be((2006, LogLevel.Debug, (object?)"PlainJob", (object?)holder));
            entry.Message.Should().NotContain(key);
        });
        test.Node.Logged("JobCreationFailed").Should().BeEmpty("the store did not fail; the call was refused");
    }

    // Keyed by name, so test discovery never has to serialize a NUL or a lone surrogate.
    private static readonly Dictionary<string, (string Value, string Problem)> _invalidKeys = new()
    {
        ["empty"] = ("", "*empty or white space*"),
        ["blank"] = ("   ", "*empty or white space*"),
        ["padded"] = ("order-42 ", "*starts or ends with white space*"),
        ["nul"] = ("a\0b", "*NUL character at position 1*"),
        ["lone surrogate"] = ("a\uD800b", "*unpaired surrogate at position 1*"),
        ["line break"] = ("a\r\nFAKE LOG LINE", "*control character at position 1*"),
        ["C1 control"] = ("a\u0085b", "*control character at position 1*"),
        ["too long"] = (new string('k', NewJob.MaxUniqueKeyLength + 1), "*201 characters long; at most 200*"),
    };

    [Theory]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-20")]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("padded")]
    [InlineData("nul")]
    [InlineData("lone surrogate")]
    [InlineData("line break")]
    [InlineData("C1 control")]
    [InlineData("too long")]
    public async Task InvalidKey_IsRejected_WithoutQuotingIt_AndNothingIsStoredOrLogged(string invalid)
    {
        var (key, problem) = _invalidKeys[invalid];
        await using var test = await KeyTest.StartAsync();

        foreach (var call in EnqueueTests.CreatingCalls(test.Node.Client, new EnqueueOptions { UniqueKey = key }))
        {
            var thrown = (await FluentActions.Awaiting(call).Should().ThrowAsync<ArgumentException>()
                .WithMessage("EnqueueOptions.UniqueKey is not a valid unique key, so nothing was stored. " + problem)).Which;
            if (key.Trim().Length > 0)
            {
                thrown.Message.Should().NotContain(key.Trim(), "the key may come from user input and is never quoted");
            }
        }

        (await test.JobCountAsync()).Should().Be(0);
        test.Node.Logs.Entries.Should().NotContain(e => e.EventId.Id >= 2000, "the caller's mistake is thrown, not logged");
    }

    [Theory]
    [Trait("Req", "INV-100")]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("padded")]
    [InlineData("nul")]
    [InlineData("lone surrogate")]
    [InlineData("line break")]
    [InlineData("C1 control")]
    [InlineData("too long")]
    public void NewJob_RejectsAKeyThatNoStoreCanKeep_WithoutQuotingIt(string invalid)
    {
        var (key, problem) = _invalidKeys[invalid];

        var thrown = FluentActions.Invoking(() => new NewJob("PlainJob", "{}", "default", uniqueKey: key))
            .Should().Throw<ArgumentException>().WithMessage($"The uniqueKey is not valid. {problem}").Which;

        thrown.ParamName.Should().Be("uniqueKey");
        if (key.Trim().Length > 0)
        {
            thrown.Message.Should().NotContain(key.Trim());
        }
    }

    [Fact]
    [Trait("Req", "INV-100")]
    public async Task KeyOfTheLongestAllowedLength_IsStored_AndHeld()
    {
        await using var test = await KeyTest.StartAsync();
        var key = new string('k', NewJob.MaxUniqueKeyLength);

        var first = await test.Node.Client.EnqueueAsync(new PlainJob("a", 1), new EnqueueOptions { UniqueKey = key }, Ct);
        var second = await test.Node.Client.EnqueueAsync(new PlainJob("b", 2), new EnqueueOptions { UniqueKey = key }, Ct);

        test.Store.Job(first.JobId).UniqueKey.Should().Be(key);
        second.Should().Be(new EnqueueResult(first.JobId, WasDuplicate: true));
    }

    [Theory]
    [Trait("Req", "TECH-20")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndefinedPolicy_IsRejected_AndNothingIsStoredOrLogged(bool withKey)
    {
        await using var test = await KeyTest.StartAsync();
        var options = new EnqueueOptions { UniqueKey = withKey ? _key : null, DuplicatePolicy = (DuplicatePolicy)42 };

        foreach (var call in EnqueueTests.CreatingCalls(test.Node.Client, options))
        {
            await FluentActions.Awaiting(call).Should().ThrowAsync<ArgumentOutOfRangeException>()
                .WithMessage("EnqueueOptions.DuplicatePolicy is not a defined value, so nothing was stored.*");
        }

        (await test.JobCountAsync()).Should().Be(0);
        test.Node.Logs.Entries.Should().NotContain(e => e.EventId.Id >= 2000);
    }

    [Fact]
    [Trait("Req", "TECH-20")]
    public void NewJob_RejectsAnUndefinedPolicy()
    {
        FluentActions.Invoking(() => new NewJob("PlainJob", "{}", "default", uniqueKey: _key, duplicatePolicy: (DuplicatePolicy)42))
            .Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("duplicatePolicy");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-120")]
    public async Task StoreThatCannotKeepTheJob_IsARejection_ThrownWithoutTheMayHaveBeenStoredEntry()
    {
        var refusal = new NotSupportedException("this store cannot keep unique keys");
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(KeyTest.StoreStart))) { CreateFailure = refusal };
        await using var node = await JobNode.StartAsync(store);

        foreach (var call in EnqueueTests.CreatingCalls(node.Client, new EnqueueOptions { UniqueKey = _key }))
        {
            (await FluentActions.Awaiting(call).Should().ThrowAsync<NotSupportedException>()).Which.Should().BeSameAs(refusal);
        }

        node.Logged("JobCreationFailed").Should().BeEmpty("the store says it stored nothing, so 2001's 'may have been stored' would mislead");
    }

    [Fact]
    [Trait("Req", "TECH-31")]
    public async Task StoreReportingADuplicateForAJobWithoutAKey_BreaksTheContract_AndIsAFailure()
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(KeyTest.StoreStart)))
        {
            ChangeCreation = creation => new JobCreation(creation.JobId, JobCreationOutcome.Duplicate),
        };
        await using var node = await JobNode.StartAsync(store);

        await FluentActions.Awaiting(() => node.Client.EnqueueAsync(new PlainJob("a", 1), ct: Ct))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"The store {typeof(ObservedStore).FullName} reported job * as holding the unique key of a job that has none*");
    }

    public static TheoryData<string> CallsThatCannotReschedule => new(
        "schedule under Error", "schedule after a delay under Ignore", "enqueue under ReplaceSchedule");

    [Theory]
    [Trait("Req", "TECH-31")]
    [Trait("Req", "REQ-151")]
    [Trait("Req", "REQ-152")]
    [MemberData(nameof(CallsThatCannotReschedule))]
    public async Task StoreReportingARescheduleForACallThatCannotReschedule_BreaksTheContract_AndIsAFailure(string call)
    {
        var store = new ObservedStore(new InMemoryJobStore(new ManualClock(KeyTest.StoreStart)))
        {
            ChangeCreation = creation => new JobCreation(creation.JobId, JobCreationOutcome.Rescheduled),
        };
        await using var node = await JobNode.StartAsync(store);
        var client = node.Client;
        var job = new PlainJob("a", 1);

        Func<Task<EnqueueResult>> create = call switch
        {
            "schedule under Error" => () => client.ScheduleAsync(
                job, KeyTest.StoreStart.AddHours(1), new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = DuplicatePolicy.Error }, Ct),
            "schedule after a delay under Ignore" => () => client.ScheduleAsync(
                job, TimeSpan.FromHours(1), new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = DuplicatePolicy.Ignore }, Ct),
            _ => () => client.EnqueueAsync(job, new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = DuplicatePolicy.ReplaceSchedule }, Ct),
        };

        await FluentActions.Awaiting(create).Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"The store {typeof(ObservedStore).FullName} reported job * as rescheduled for a call that cannot move a job's time*");
        node.Logged("DuplicateJobRescheduled").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "REQ-151")]
    public async Task CallWithACancelledToken_IsCancelled_AndLeavesTheHolderAsItWas()
    {
        await using var test = await KeyTest.StartAsync();
        var holder = await test.HolderAsync(JobState.Scheduled);
        var before = test.Snapshot(holder);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => test.Node.Client.ScheduleAsync(
                new PlainJob("p2", 2), KeyTest.StoreStart.AddHours(3), new EnqueueOptions { UniqueKey = _key, DuplicatePolicy = DuplicatePolicy.ReplaceSchedule }, cancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        test.Snapshot(holder).Should().BeEquivalentTo(before);
        test.Node.Logs.Entries.Should().NotContain(e => e.EventId.Id >= 2000);
    }
}
