using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.RecurringTesting;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// An operator adds recurring jobs at runtime through <see cref="IRecurringJobManager"/>. The store's clock is set apart
/// from the node's, so nextRunAt shows which clock decided it.
/// </summary>
public sealed class RecurringAddTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 10, 12, 30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-208")]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "REQ-201")]
    [Trait("Req", "TECH-21")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddingANewName_StoresAnActiveRuntimeJob_WithItsPayloadDefaultPolicies_AndNextRunAtByTheStoreClock(bool strict)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        if (strict)
        {
            await op.Manager.AddAsync("tenant-7-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        }
        else
        {
            (await op.Manager.AddOrUpdateAsync("tenant-7-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct))
                .Should().BeTrue("no job had the name, so it was added");
        }

        var job = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        job.Should().BeEquivalentTo(new
        {
            Name = "tenant-7-export",
            Origin = RecurringJobOrigin.Runtime,
            State = RecurringJobState.Active,
            StateBeforeOrphan = (RecurringJobState?)null,
            JobName = PlainJobName,
            Schedule = "0 * * * *",
            TimeMode = TimeMode.Utc,
            TimeZone = (string?)null,
            MisfirePolicy = MisfirePolicy.RunOnce,
            OverlapPolicy = OverlapPolicy.Skip,
            OrphanPolicy = OrphanPolicy.Orphan,
            AllowRuntimeOverride = false,
            Payload = PayloadOf(new PlainJob("tenant-7", 7)),
            DefinitionHash = (string?)null,
            NextRunAt = (DateTimeOffset?)At(2026, 11, 10, 13),
        });
        var added = op.Node.Logged("RecurringJobAdded").Should().ContainSingle().Subject;
        (added.Level, added.EventId.Id).Should().Be((LogLevel.Information, 2110));
        added.Message.Should().Contain("\"tenant-7-export\"").And.NotContain("tenant-7\"", "a log never prints the payload");
    }

    [Fact]
    [Trait("Req", "REQ-208")]
    [Trait("Req", "REQ-209")]
    [Trait("Req", "REQ-201")]
    public async Task AddingWithLocalTimeAZoneAndPolicies_StoresThem_AndComputesNextRunAtInThatZone()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var options = new RecurringJobOptions
        {
            TimeMode = TimeMode.Local,
            TimeZone = "Europe/Berlin",
            MisfirePolicy = MisfirePolicy.Skip,
            OverlapPolicy = OverlapPolicy.Queue,
        };

        await op.Manager.AddAsync<PlainJob>("berlin-nightly", "0 3 * * *", options: options, ct: Ct);

        var job = (await op.Memory.RecurringAsync("berlin-nightly"))!;
        (job.TimeMode, job.TimeZone, job.MisfirePolicy, job.OverlapPolicy, job.Payload)
            .Should().Be((TimeMode.Local, "Europe/Berlin", MisfirePolicy.Skip, OverlapPolicy.Queue, (string?)null));
        job.NextRunAt.Should().Be(At(2026, 11, 11, 2), "03:00 in Berlin is 02:00 UTC in November");
    }

    [Fact]
    [Trait("Req", "REQ-208")]
    [Trait("Req", "REQ-233")]
    public async Task AddingUnderQueue_StoresItsMaximum_AndOneWhenNoneIsGiven()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        await op.Manager.AddAsync<PlainJob>("queue-3", "0 * * * *", options: new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 3 }, ct: Ct);
        await op.Manager.AddAsync<PlainJob>("plain-queue", "0 * * * *", options: new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Queue }, ct: Ct);

        (await op.StoredAsync()).Select(j => (j.Name, j.OverlapPolicy, j.MaxQueuedOccurrences)).Should().Equal(
            ("plain-queue", OverlapPolicy.Queue, 1), ("queue-3", OverlapPolicy.Queue, 3));
    }

    [Theory]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "REQ-209")]
    [InlineData(OverlapPolicy.Queue, 0, "MaxQueuedOccurrences 0 is less than 1")]
    [InlineData(OverlapPolicy.Queue, -2, "MaxQueuedOccurrences -2 is less than 1")]
    [InlineData(OverlapPolicy.Skip, 2, "the OverlapPolicy is Skip")]
    [InlineData(OverlapPolicy.Allow, 3, "the OverlapPolicy is Allow")]
    [InlineData(OverlapPolicy.CancelPrevious, 2, "the OverlapPolicy is CancelPrevious")]
    public async Task AddingWithAQueueMaximumThatDoesNotFitThePolicy_IsRejectedSayingWhy_AndStoresNothing(OverlapPolicy policy, int max, string problem)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var options = new RecurringJobOptions { OverlapPolicy = policy, MaxQueuedOccurrences = max };

        foreach (var add in new Func<Task>[]
        {
            () => op.Manager.AddAsync<PlainJob>("tenant-7-export", "0 * * * *", options: options, ct: Ct),
            () => op.Manager.AddOrUpdateAsync<PlainJob>("tenant-7-export", "0 * * * *", options: options, ct: Ct),
        })
        {
            var rejection = (await add.Should().ThrowAsync<ArgumentException>()).Which;
            rejection.ParamName.Should().Be("options");
            rejection.Message.Should().Contain("\"tenant-7-export\"").And.Contain(problem).And.Contain("nothing was stored");
        }

        (await op.StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-208")]
    public async Task AddingWithOrphanPolicyOrAllowRuntimeOverride_StoresTheDefaults_WhichOnlyCodeDefinedJobsUse()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        await op.Manager.AddAsync<PlainJob>(
            "tenant-7-export", "0 * * * *", options: new RecurringJobOptions { OrphanPolicy = OrphanPolicy.Delete, AllowRuntimeOverride = true }, ct: Ct);

        var job = (await op.Memory.RecurringAsync("tenant-7-export"))!;
        (job.OrphanPolicy, job.AllowRuntimeOverride).Should().Be((OrphanPolicy.Orphan, false));
    }

    [Fact]
    [Trait("Req", "REQ-208")]
    public async Task TwoJobsOfOneJobType_WithDifferentNamesAndPayloads_AreBothStored_EachWithItsOwnPayload()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);

        await op.Manager.AddAsync("tenant-7-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        await op.Manager.AddAsync("tenant-8-export", "0 * * * *", new PlainJob("tenant-8", 8), ct: Ct);

        (await op.StoredAsync()).Select(j => (j.Name, j.JobName, j.Payload)).Should().Equal(
            ("tenant-7-export", PlainJobName, PayloadOf(new PlainJob("tenant-7", 7))),
            ("tenant-8-export", PlainJobName, PayloadOf(new PlainJob("tenant-8", 8))));
    }

    public static TheoryData<RecurringJobOrigin, RecurringJobState, bool> StoredJobs() => new()
    {
        { RecurringJobOrigin.Code, RecurringJobState.Active, false },
        { RecurringJobOrigin.Code, RecurringJobState.Active, true },
        { RecurringJobOrigin.Code, RecurringJobState.Paused, false },
        { RecurringJobOrigin.Code, RecurringJobState.Orphaned, false },
        { RecurringJobOrigin.Configuration, RecurringJobState.Active, false },
        { RecurringJobOrigin.Runtime, RecurringJobState.Active, false },
        { RecurringJobOrigin.Runtime, RecurringJobState.Paused, false },
    };

    [Theory]
    [Trait("Req", "INV-211")]
    [Trait("Req", "SCN-214")]
    [Trait("Req", "REQ-208")]
    [MemberData(nameof(StoredJobs))]
    public async Task AddingAStoredName_OfAnyOrigin_IsRejectedNamingTheJobAndItsOrigin_AndChangesNothing(
        RecurringJobOrigin origin, RecurringJobState state, bool allowRuntimeOverride)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        await op.Memory.AddDirectlyAsync(Declared("nightly-export", _storeNow, "0 2 * * *", options: new RecurringJobOptions { AllowRuntimeOverride = allowRuntimeOverride }) with
        {
            Origin = origin,
            State = state,
            StateBeforeOrphan = state == RecurringJobState.Orphaned ? RecurringJobState.Active : null,
            DefinitionHash = origin == RecurringJobOrigin.Runtime ? null : "some-release",
        });
        var before = await op.StoredAsync();

        var act = () => op.Manager.AddAsync("nightly-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);

        var rejection = (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which;
        (rejection.Reason, rejection.RecurringJobName, rejection.Origin)
            .Should().Be((RecurringJobRejection.NameTaken, "nightly-export", (RecurringJobOrigin?)origin));
        rejection.Message.Should().Contain("\"nightly-export\"").And.Contain($"origin {origin}");
        (await op.StoredAsync()).Should().Equal(before, "a rejected add stores and changes nothing");
    }

    public static TheoryData<string, TimeMode, string?, string> InvalidSchedules() => new()
    {
        { "0 3 * *", TimeMode.Utc, null, "4 fields" },
        { "61 * * * *", TimeMode.Utc, null, "61" },
        { "@every 15", TimeMode.Utc, null, "@every 15" },
        { "0 3 * * *", TimeMode.Local, null, "IANA time zone" },
        { "0 3 * * *", TimeMode.Local, "Mars/Olympus_Mons", "Mars/Olympus_Mons" },
        { "0 3 * * *", TimeMode.Utc, "Europe/Berlin", "Europe/Berlin" },
    };

    [Theory]
    [Trait("Req", "REQ-209")]
    [Trait("Req", "REQ-208")]
    [MemberData(nameof(InvalidSchedules))]
    public async Task AddingAnInvalidScheduleOrZone_IsRejectedSayingWhatIsWrong_AndStoresNothing(string schedule, TimeMode mode, string? zone, string problem)
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var options = new RecurringJobOptions { TimeMode = mode, TimeZone = zone };

        foreach (var add in new Func<Task>[]
        {
            () => op.Manager.AddAsync<PlainJob>("tenant-7-export", schedule, options: options, ct: Ct),
            () => op.Manager.AddOrUpdateAsync<PlainJob>("tenant-7-export", schedule, options: options, ct: Ct),
        })
        {
            (await add.Should().ThrowAsync<ArgumentException>()).Which.Message
                .Should().Contain("\"tenant-7-export\"").And.Contain(problem).And.Contain("nothing was stored");
        }

        (await op.StoredAsync()).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-211")]
    [Trait("Req", "REQ-208")]
    public async Task AnAddThatLosesToAnotherAddOfTheName_IsRejectedNamingTheRuntimeOrigin_AndTheWinnerStays()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        op.Store.BeforeRecurringWrite = async _ =>
        {
            op.Store.BeforeRecurringWrite = null;
            await op.Manager.AddAsync("tenant-7-export", "30 * * * *", new PlainJob("winner", 1), ct: Ct);
        };

        var act = () => op.Manager.AddAsync("tenant-7-export", "0 * * * *", new PlainJob("loser", 2), ct: Ct);

        (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which.Should().BeEquivalentTo(new
        {
            Reason = RecurringJobRejection.NameTaken,
            Origin = (RecurringJobOrigin?)RecurringJobOrigin.Runtime,
        });
        var stored = (await op.StoredAsync()).Should().ContainSingle().Subject;
        (stored.Schedule, stored.Payload).Should().Be(("30 * * * *", PayloadOf(new PlainJob("winner", 1))));
        op.Node.Logged("RecurringWriteLost").Should().ContainSingle().Which.EventId.Id.Should().Be(2106);
    }

    [Fact]
    [Trait("Req", "INV-211")]
    [Trait("Req", "REQ-208")]
    public async Task SeveralAddsOfOneNewNameAtOnce_StoreExactlyOneDefinition_AndEveryOtherAddGetsTheNameTakenError()
    {
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        const int adds = 8;

        var outcomes = await Task.WhenAll(Enumerable.Range(1, adds).Select(i => Task.Run(
            async () =>
            {
                try
                {
                    await op.Manager.AddAsync("tenant-7-export", "0 * * * *", new PlainJob("tenant", i), ct: Ct);
                    return (Add: i, Failure: (Exception?)null);
                }
                catch (RecurringJobRejectedException exception)
                {
                    return (Add: i, Failure: exception);
                }
            },
            Ct)));

        var winner = outcomes.Where(o => o.Failure is null).Should().ContainSingle().Subject.Add;
        outcomes.Where(o => o.Failure is not null).Select(o => ((RecurringJobRejectedException)o.Failure!).Reason)
            .Should().HaveCount(adds - 1).And.AllBeEquivalentTo(RecurringJobRejection.NameTaken);
        (await op.StoredAsync()).Should().ContainSingle().Which.Payload.Should().Be(PayloadOf(new PlainJob("tenant", winner)));
    }

    [Fact]
    [Trait("Req", "INV-211")]
    [Trait("Req", "REQ-208")]
    [Trait("Req", "REQ-203")]
    public async Task AnAddThatLosesToANodeStartCreatingTheName_IsRejectedNamingTheCodeOrigin_AndStoresNothing()
    {
        var release = new Release(("nightly-export", Cron.Daily(2), new PlainJob("ops", 1), null));
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        op.Store.BeforeRecurringWrite = async _ =>
        {
            op.Store.BeforeRecurringWrite = null;
            await release.Reconciler().ReconcileAtStartAsync(op.Memory, Ct);
        };

        var act = () => op.Manager.AddAsync("nightly-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);

        (await act.Should().ThrowAsync<RecurringJobRejectedException>()).Which.Should().BeEquivalentTo(new
        {
            Reason = RecurringJobRejection.NameTaken,
            RecurringJobName = "nightly-export",
            Origin = (RecurringJobOrigin?)RecurringJobOrigin.Code,
        });
        var stored = (await op.StoredAsync()).Should().ContainSingle().Subject;
        stored.Should().BeEquivalentTo(release["nightly-export"].Create(_storeNow), o => o.Excluding(j => j.Version));
    }

    [Fact]
    [Trait("Req", "INV-211")]
    [Trait("Req", "REQ-203")]
    [Trait("Req", "REQ-208")]
    public async Task ANodeStartWhoseCreateLosesToAnAdd_StoresNothing_AndTheRuntimeJobStays()
    {
        var release = new Release(("nightly-export", Cron.Daily(2), new PlainJob("ops", 1), null));
        await using var op = await RecurringOperator.StartAsync(_storeNow);
        var starting = new ObservedStore(op.Memory);
        starting.BeforeRecurringWrite = async _ =>
        {
            starting.BeforeRecurringWrite = null;
            await op.Manager.AddAsync("nightly-export", "0 * * * *", new PlainJob("tenant-7", 7), ct: Ct);
        };

        await release.Reconciler().ReconcileAtStartAsync(starting, Ct);

        var stored = (await op.StoredAsync()).Should().ContainSingle().Subject;
        (stored.Origin, stored.Schedule, stored.Payload)
            .Should().Be((RecurringJobOrigin.Runtime, "0 * * * *", PayloadOf(new PlainJob("tenant-7", 7))));
    }
}
