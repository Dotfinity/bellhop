using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Tests.Scheduling;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps recurring jobs keyed by name, and every write that changes one is a compare-and-set on the
/// job as it was read.
/// </summary>
public sealed class RecurringStoreTests
{
    private static readonly DateTimeOffset _now = ConformanceTime.Start;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> WritesAndChanges()
    {
        var data = new TheoryData<string, string>();
        foreach (var write in _writes.Keys)
        {
            foreach (var change in _changes.Keys)
            {
                data.Add(write, change);
            }
        }

        return data;
    }

    // Each write this story makes, from the job as read; null removes it.
    private static readonly Dictionary<string, (RecurringJobState From, Func<RecurringJobRecord, RecurringJobRecord?> Write)> _writes = new()
    {
        ["definition update"] = (RecurringJobState.Active, j => j with { Payload = "{\"To\":\"ops\",\"Count\":2}", DefinitionHash = "h2" }),
        ["orphaning"] = (RecurringJobState.Paused, j => j with { State = RecurringJobState.Orphaned, StateBeforeOrphan = j.State }),
        ["restore"] = (RecurringJobState.Orphaned, j => j with { State = j.StateBeforeOrphan!.Value, StateBeforeOrphan = null, NextRunAt = _now.AddHours(5) }),
        ["removal"] = (RecurringJobState.Active, _ => null),
    };

    // What another writer changes after the read, one at a time.
    private static readonly Dictionary<string, Func<RecurringJobRecord, RecurringJobRecord>> _changes = new()
    {
        ["state"] = j => j.State == RecurringJobState.Orphaned
            ? j with { State = RecurringJobState.Active, StateBeforeOrphan = null }
            : j with { State = j.State == RecurringJobState.Active ? RecurringJobState.Paused : RecurringJobState.Active },
        ["next run"] = j => j with { NextRunAt = j.NextRunAt!.Value.AddHours(1) },
        ["definition"] = j => j with { Schedule = "30 * * * *" },
    };

    [Theory]
    [Trait("Req", "TECH-45")]
    [MemberData(nameof(WritesAndChanges))]
    public async Task Write_AfterAnotherWriteChangedOneOfStateNextRunAtOrDefinition_ChangesNothingAndLoses(string write, string change)
    {
        var (from, prepare) = _writes[write];
        var store = new InMemoryJobStore(new ManualClock(_now));
        var read = await store.AddDirectlyAsync(Job(state: from));
        var other = await store.EditDirectlyAsync(read.Name, _changes[change]);

        var landed = await ((IJobStore)store).ReplaceRecurringAsync(read, prepare(read), Ct);

        landed.Should().BeFalse($"the {change} changed after the {write} read the job");
        (await store.RecurringAsync(read.Name)).Should().Be(other, "the losing write changes nothing");
    }

    [Theory]
    [Trait("Req", "TECH-45")]
    [InlineData("definition update")]
    [InlineData("orphaning")]
    [InlineData("restore")]
    [InlineData("removal")]
    public async Task Write_FromACurrentRead_Lands_AndGivesTheJobANewVersion(string write)
    {
        var (from, prepare) = _writes[write];
        var store = new InMemoryJobStore(new ManualClock(_now));
        var read = await store.AddDirectlyAsync(Job(state: from));
        var replacement = prepare(read);

        var landed = await ((IJobStore)store).ReplaceRecurringAsync(read, replacement, Ct);

        landed.Should().BeTrue();
        var stored = await store.RecurringAsync(read.Name);
        if (replacement is null)
        {
            stored.Should().BeNull();
        }
        else
        {
            stored.Should().BeEquivalentTo(replacement, o => o.Excluding(j => j.Version));
            stored!.Version.Should().BeGreaterThan(read.Version, "every write gives the job a new version");
        }
    }

    [Theory]
    [Trait("Req", "TECH-45")]
    [InlineData("definition update")]
    [InlineData("orphaning")]
    [InlineData("restore")]
    [InlineData("removal")]
    public async Task Write_AfterTheJobWasRemoved_ChangesNothing_AndDoesNotBringItBack(string write)
    {
        var (from, prepare) = _writes[write];
        var store = new InMemoryJobStore(new ManualClock(_now));
        var read = await store.AddDirectlyAsync(Job(state: from));
        await store.EditDirectlyAsync(read.Name, _ => null);

        var landed = await ((IJobStore)store).ReplaceRecurringAsync(read, prepare(read), Ct);

        landed.Should().BeFalse();
        (await store.RecurringAsync(read.Name)).Should().BeNull("a removed job is never brought back by a stale write");
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    public async Task Write_FromAReadOfAJobRemovedAndAddedAgainUnchanged_StillLoses()
    {
        var store = new InMemoryJobStore(new ManualClock(_now));
        var read = await store.AddDirectlyAsync(Job());
        await store.EditDirectlyAsync(read.Name, _ => null);
        var again = await store.AddDirectlyAsync(Job());

        var landed = await ((IJobStore)store).ReplaceRecurringAsync(read, read with { State = RecurringJobState.Paused }, Ct);

        landed.Should().BeFalse("the version is never reused for the name, so the read is of a job that no longer exists");
        (await store.RecurringAsync(read.Name)).Should().Be(again);
        again.Version.Should().BeGreaterThan(read.Version);
    }

    [Theory]
    [Trait("Req", "TECH-45")]
    [InlineData("definition update")]
    [InlineData("orphaning")]
    [InlineData("restore")]
    [InlineData("removal")]
    public async Task TwoWrites_PreparedFromTheSameRead_ExactlyOneLands(string write)
    {
        var (from, prepare) = _writes[write];
        var store = new InMemoryJobStore(new ManualClock(_now));
        var read = await store.AddDirectlyAsync(Job(state: from));
        IJobStore contract = store;

        var first = await contract.ReplaceRecurringAsync(read, prepare(read), Ct);
        var second = await contract.ReplaceRecurringAsync(read, read with { NextRunAt = _now.AddDays(1) }, Ct);

        (first, second).Should().Be((true, false));
        var stored = await store.RecurringAsync(read.Name);
        stored?.NextRunAt.Should().NotBe(_now.AddDays(1), "the second write changed nothing");
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-200")]
    public async Task ManyWrites_FromTheSameReadAtOnce_ExactlyOneLands()
    {
        var store = new InMemoryJobStore(new ManualClock(_now));
        var read = await store.AddDirectlyAsync(Job());
        IJobStore contract = store;

        var results = await Task.WhenAll(Enumerable.Range(1, 16).Select(i =>
            Task.Run(() => contract.ReplaceRecurringAsync(read, read with { NextRunAt = _now.AddMinutes(i) }, Ct), Ct)));

        results.Count(landed => landed).Should().Be(1);
        var stored = (await store.RecurringAsync(read.Name))!;
        results.Select((landed, i) => (landed, i)).Single(r => r.landed).i.Should().Be((int)(stored.NextRunAt!.Value - _now).TotalMinutes - 1,
            "the job is what the write that landed made it");
    }

    [Fact]
    [Trait("Req", "INV-200")]
    [Trait("Req", "SCN-207")]
    public async Task ManyAddsOfOneName_AtOnce_StoreExactlyOneJob()
    {
        var store = new InMemoryJobStore(new ManualClock(_now));
        IJobStore contract = store;

        var results = await Task.WhenAll(Enumerable.Range(1, 16).Select(i =>
            Task.Run(() => contract.AddRecurringJobAsync(Job(hash: $"h{i}"), Ct), Ct)));

        results.Count(added => added).Should().Be(1);
        var stored = await contract.GetRecurringJobsAsync(Ct);
        stored.Should().ContainSingle().Which.DefinitionHash.Should().Be($"h{Array.IndexOf(results, true) + 1}");
    }

    [Theory]
    [Trait("Req", "INV-200")]
    [Trait("Req", "REQ-203")]
    [InlineData(RecurringJobOrigin.Code, RecurringJobState.Active)]
    [InlineData(RecurringJobOrigin.Code, RecurringJobState.Orphaned)]
    [InlineData(RecurringJobOrigin.Runtime, RecurringJobState.Paused)]
    [InlineData(RecurringJobOrigin.Configuration, RecurringJobState.Active)]
    public async Task Add_OfANameAlreadyStored_ReturnsFalse_AndLeavesTheStoredJob(RecurringJobOrigin origin, RecurringJobState state)
    {
        var store = new InMemoryJobStore(new ManualClock(_now));
        var stored = await store.AddDirectlyAsync(Job(state: state) with { Origin = origin });

        var added = await ((IJobStore)store).AddRecurringJobAsync(Job(hash: "other"), Ct);

        added.Should().BeFalse();
        (await ((IJobStore)store).GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Should().Be(stored);
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "REQ-202")]
    public async Task Add_KeepsEveryField_AndGivesItsOwnVersion()
    {
        var store = new InMemoryJobStore(new ManualClock(_now));
        var job = Job() with
        {
            Origin = RecurringJobOrigin.Runtime,
            TimeMode = TimeMode.Local,
            TimeZone = "Europe/Berlin",
            MisfirePolicy = MisfirePolicy.RunAll,
            OverlapPolicy = OverlapPolicy.CancelPrevious,
            OrphanPolicy = OrphanPolicy.Delete,
            AllowRuntimeOverride = true,
            Payload = "{\"To\":\"ops\"}",
            Version = 4711,
        };

        var stored = await store.AddDirectlyAsync(job);

        stored.Should().BeEquivalentTo(job, o => o.Excluding(j => j.Version));
        stored.Version.Should().NotBe(4711, "the store ignores the version it is given");
        stored.ToString().Should().NotContain("ops", "printing a job never prints its payload");
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    public async Task GetRecurringJobs_ReturnsEveryJobOrderedByName()
    {
        var store = new InMemoryJobStore(new ManualClock(_now));
        foreach (var name in new[] { "weekly-report", "a-first", "nightly-cleanup" })
        {
            await store.AddDirectlyAsync(Job(name));
        }

        var jobs = await ((IJobStore)store).GetRecurringJobsAsync(Ct);

        jobs.Select(j => j.Name).Should().Equal("a-first", "nightly-cleanup", "weekly-report");
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    public async Task DueIndex_HoldsExactlyTheActiveJobsWithANextRunAt_EarliestFirst_AndFollowsEveryWrite()
    {
        var store = new InMemoryJobStore(new ManualClock(_now));
        await store.AddDirectlyAsync(Job("later", nextRunAt: _now.AddHours(3)));
        await store.AddDirectlyAsync(Job("sooner", nextRunAt: _now.AddHours(1)));
        await store.AddDirectlyAsync(Job("paused", RecurringJobState.Paused, _now.AddMinutes(1)));
        await store.AddDirectlyAsync(Job("orphaned", RecurringJobState.Orphaned, _now.AddMinutes(1)));
        await store.AddDirectlyAsync(Job("never-again") with { NextRunAt = null });
        await store.AddDirectlyAsync(Job("far", nextRunAt: _now.AddDays(30)));

        store.FindDueRecurringJobs(_now.AddHours(3)).Should().Equal("sooner", "later");
        store.FindDueRecurringJobs(_now.AddHours(1).AddTicks(-1)).Should().BeEmpty();

        await store.EditDirectlyAsync("sooner", j => j with { State = RecurringJobState.Paused });
        await store.EditDirectlyAsync("later", j => j with { NextRunAt = _now.AddMinutes(30) });
        await store.EditDirectlyAsync("paused", j => j with { State = RecurringJobState.Active });
        await store.EditDirectlyAsync("far", _ => null);

        store.FindDueRecurringJobs(_now.AddYears(1)).Should().Equal("paused", "later");
    }

    [Theory]
    [Trait("Req", "TECH-45")]
    [MemberData(nameof(InvalidJobs))]
    public async Task InvalidJob_IsRefusedByAddAndReplace_AndNothingChanges(string problem, RecurringJobRecord invalid)
    {
        var store = new InMemoryJobStore(new ManualClock(_now));
        IJobStore contract = store;
        var read = await store.AddDirectlyAsync(Job());

        await FluentActions.Awaiting(() => contract.AddRecurringJobAsync(invalid, Ct)).Should().ThrowAsync<ArgumentException>(problem);
        await FluentActions.Awaiting(() => contract.ReplaceRecurringAsync(read, invalid, Ct)).Should().ThrowAsync<ArgumentException>(problem);

        (await contract.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Should().Be(read);
    }

    public static TheoryData<string, RecurringJobRecord> InvalidJobs() => new()
    {
        { "a padded name", Job(" weekly-report") },
        { "a name longer than every store keeps", Job(new string('a', NewJob.MaxNameLength + 1)) },
        { "a blank schedule", Job() with { Schedule = " " } },
        { "a job name that is not valid", Job() with { JobName = "" } },
        { "an undefined state", Job() with { State = (RecurringJobState)9 } },
        { "an undefined policy", Job() with { OrphanPolicy = (OrphanPolicy)9 } },
        { "a queue maximum below 1", Job() with { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 0 } },
        { "an orphan with no earlier state", Job(state: RecurringJobState.Orphaned) with { StateBeforeOrphan = null } },
        { "an orphan whose earlier state is orphaned", Job(state: RecurringJobState.Orphaned) with { StateBeforeOrphan = RecurringJobState.Orphaned } },
        { "an earlier state on a job that is not orphaned", Job() with { StateBeforeOrphan = RecurringJobState.Paused } },
    };

    [Fact]
    [Trait("Req", "TECH-45")]
    public async Task Replace_WithAnotherName_OrNoRead_IsRefused()
    {
        var store = new InMemoryJobStore(new ManualClock(_now));
        IJobStore contract = store;
        var read = await store.AddDirectlyAsync(Job());

        await FluentActions.Awaiting(() => contract.ReplaceRecurringAsync(read, Job("monthly-report"), Ct))
            .Should().ThrowAsync<ArgumentException>().WithParameterName("replacement");
        await FluentActions.Awaiting(() => contract.ReplaceRecurringAsync(null!, read, Ct)).Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => contract.AddRecurringJobAsync(null!, Ct)).Should().ThrowAsync<ArgumentNullException>();

        (await store.RecurringAsync(read.Name)).Should().Be(read);
        (await store.RecurringAsync("monthly-report")).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-45")]
    public async Task EveryRecurringCall_WithACancelledToken_ThrowsAndChangesNothing()
    {
        var store = new InMemoryJobStore(new ManualClock(_now));
        IJobStore contract = store;
        var read = await store.AddDirectlyAsync(Job());
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await FluentActions.Awaiting(() => contract.GetRecurringJobsAsync(cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => contract.AddRecurringJobAsync(Job("monthly-report"), cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => contract.ReplaceRecurringAsync(read, null, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();

        (await contract.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Which.Should().Be(read);
    }

    private static RecurringJobRecord Job(
        string name = "weekly-report", RecurringJobState state = RecurringJobState.Active, DateTimeOffset? nextRunAt = null, string hash = "h1") => new()
        {
            Name = name,
            Origin = RecurringJobOrigin.Code,
            State = state,
            StateBeforeOrphan = state == RecurringJobState.Orphaned ? RecurringJobState.Paused : null,
            JobName = "plain-job",
            Schedule = "0 * * * *",
            DefinitionHash = hash,
            NextRunAt = nextRunAt ?? _now.AddHours(1),
        };
}
