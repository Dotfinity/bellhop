using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>A recurring job as code declares it: the definition it stores, its hash, and nextRunAt when it is applied.</summary>
public sealed class DeclaredRecurringJobTests
{
    private static readonly DateTimeOffset NineThirty = At(2026, 11, 10, 9, 30);

    [Fact]
    [Trait("Req", "REQ-201")]
    [Trait("Req", "REQ-202")]
    public void Create_WithNoOptions_IsActiveCodeDefined_WithRunOnceSkipAndOrphan()
    {
        var job = Code(options: new RecurringJobOptions());

        var created = job.Create(NineThirty);

        created.Origin.Should().Be(RecurringJobOrigin.Code);
        created.State.Should().Be(RecurringJobState.Active);
        (created.MisfirePolicy, created.OverlapPolicy, created.OrphanPolicy).Should().Be((MisfirePolicy.RunOnce, OverlapPolicy.Skip, OrphanPolicy.Orphan));
        created.AllowRuntimeOverride.Should().BeFalse();
        (created.TimeMode, created.TimeZone).Should().Be((TimeMode.Utc, null));
        created.StateBeforeOrphan.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-201")]
    [Trait("Req", "REQ-203")]
    public void Create_KeepsEveryPartOfTheCodeDefinition_AndNextRunAtFromNow()
    {
        var options = new RecurringJobOptions
        {
            TimeMode = TimeMode.Local,
            TimeZone = "Europe/Berlin",
            MisfirePolicy = MisfirePolicy.Skip,
            OverlapPolicy = OverlapPolicy.Queue,
            OrphanPolicy = OrphanPolicy.Delete,
            AllowRuntimeOverride = true,
        };
        var job = Code(schedule: Cron.Daily(3), options: options, payload: "{\"To\":\"ops\"}");

        var created = job.Create(NineThirty);

        created.Should().BeEquivalentTo(new
        {
            Name = "nightly-cleanup",
            JobName = "plain-job",
            Schedule = "0 3 * * *",
            TimeMode = TimeMode.Local,
            TimeZone = "Europe/Berlin",
            MisfirePolicy = MisfirePolicy.Skip,
            OverlapPolicy = OverlapPolicy.Queue,
            OrphanPolicy = OrphanPolicy.Delete,
            AllowRuntimeOverride = true,
            Payload = "{\"To\":\"ops\"}",
            DefinitionHash = job.DefinitionHash,
            NextRunAt = (DateTimeOffset?)At(2026, 11, 11, 2),
        });
        job.DefinitionHash.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    [Trait("Req", "REQ-204")]
    public void Hash_OfEqualCode_IsEqual_HoweverOftenItIsBuilt()
    {
        var first = Code(schedule: Schedule.Parse("0 * * * *"), payload: "{}");
        var second = Code(schedule: Cron.Hourly(), payload: "{}");

        second.DefinitionHash.Should().Be(first.DefinitionHash, "two nodes with identical code compute the same hash");
    }

    private static readonly Dictionary<string, Func<DeclaredRecurringJob>> ChangedCode = new()
    {
        ["job type"] = () => new DeclaredRecurringJob("nightly-cleanup", "other-job", Cron.Hourly(), TimeZoneInfo.Utc, new RecurringJobOptions(), null),
        ["schedule"] = () => Code(schedule: Cron.Hourly(30)),
        ["time mode and zone"] = () => Code(options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" }),
        ["misfire policy"] = () => Code(options: new RecurringJobOptions { MisfirePolicy = MisfirePolicy.Skip }),
        ["overlap policy"] = () => Code(options: new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Allow }),
        ["orphan policy"] = () => Code(options: new RecurringJobOptions { OrphanPolicy = OrphanPolicy.Delete }),
        ["runtime override"] = () => Code(options: new RecurringJobOptions { AllowRuntimeOverride = true }),
        ["payload"] = () => Code(payload: "{}"),
    };

    public static TheoryData<string> ChangedParts() => [.. ChangedCode.Keys];

    [Theory]
    [Trait("Req", "REQ-204")]
    [MemberData(nameof(ChangedParts))]
    public void Hash_DiffersWhenAnyPartOfTheCodeDefinitionChanges(string part)
    {
        var original = Code();

        var changed = ChangedCode[part]();

        changed.DefinitionHash.Should().NotBe(original.DefinitionHash, $"the {part} is part of the code definition");
    }

    [Fact]
    [Trait("Req", "REQ-204")]
    public void Hash_TellsZonesApart_AndAPayloadFromNone()
    {
        Code(options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" }).DefinitionHash
            .Should().NotBe(Code(options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/London" }).DefinitionHash);
        Code(payload: "").DefinitionHash.Should().NotBe(Code(payload: null).DefinitionHash, "an empty payload is not no payload");
    }

    [Fact]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-233")]
    public void Create_KeepsTheQueuesMaximum_WhichTheHashCovers()
    {
        var plain = Code(options: new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Queue });
        var three = Code(options: new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 3 });

        (plain.Create(NineThirty).MaxQueuedOccurrences, three.Create(NineThirty).MaxQueuedOccurrences).Should().Be((1, 3));
        three.DefinitionHash.Should().NotBe(plain.DefinitionHash, "the maximum is part of the code definition");
    }

    [Theory]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-202")]
    [InlineData(RecurringJobState.Active)]
    [InlineData(RecurringJobState.Paused)]
    public void ApplyTo_WithTheSameSchedule_TakesTheCode_KeepsOriginStateAndNextRunAt(RecurringJobState state)
    {
        var stored = Code(payload: "{\"Count\":1}").Create(At(2026, 11, 10, 9)) with { State = state, Version = 7 };
        var changed = Code(payload: "{\"Count\":2}");

        var applied = changed.ApplyTo(stored, NineThirty);

        applied.Payload.Should().Be("{\"Count\":2}");
        applied.DefinitionHash.Should().Be(changed.DefinitionHash);
        (applied.Origin, applied.State).Should().Be((RecurringJobOrigin.Code, state));
        applied.NextRunAt.Should().Be(At(2026, 11, 10, 10), "the schedule did not change");
    }

    [Theory]
    [Trait("Req", "REQ-227")]
    [Trait("Req", "SCN-203")]
    [InlineData(RecurringJobState.Active)]
    [InlineData(RecurringJobState.Paused)]
    public void ApplyTo_HourlyChangedToDailyAt8At0930_NextRunsTomorrowAt8_WithNoCatchUp(RecurringJobState state)
    {
        // Ran at 09:00, so it was next due at 10:00 when the change came at 09:30.
        var stored = Code(schedule: Cron.Hourly()).Create(At(2026, 11, 10, 9)) with { State = state };
        stored.NextRunAt.Should().Be(At(2026, 11, 10, 10));

        var applied = Code(schedule: Cron.Daily(8)).ApplyTo(stored, NineThirty);

        applied.NextRunAt.Should().Be(At(2026, 11, 11, 8), "nextRunAt is computed from now: neither 08:00 today nor 10:00");
        applied.State.Should().Be(state);
    }

    [Fact]
    [Trait("Req", "REQ-227")]
    public void ApplyTo_ScheduleChangedLongAfterTheLastRun_CountsFromNow_NotFromTheLastRun()
    {
        var stored = Code(schedule: Cron.Weekly(DayOfWeek.Monday, 6)).Create(At(2026, 1, 1));

        var applied = Code(schedule: Schedule.Every(TimeSpan.FromDays(10))).ApplyTo(stored, NineThirty);

        applied.NextRunAt.Should().BeAfter(NineThirty);
        applied.NextRunAt.Should().Be(Schedule.NextOccurrence(Schedule.Every(TimeSpan.FromDays(10)), NineThirty, TimeZoneInfo.Utc));
    }

    [Fact]
    [Trait("Req", "REQ-227")]
    public void ApplyTo_ZoneChangedAlone_CountsAsAScheduleChange()
    {
        var stored = Code(schedule: Cron.Daily(3)).Create(At(2026, 11, 10, 1)) with { NextRunAt = At(2026, 11, 10, 3) };

        var applied = Code(schedule: Cron.Daily(3), options: new RecurringJobOptions { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" })
            .ApplyTo(stored, NineThirty);

        applied.NextRunAt.Should().Be(At(2026, 11, 11, 2), "03:00 in Berlin, never left at an instant of the old zone");
    }

    private static DeclaredRecurringJob Code(ISchedule? schedule = null, RecurringJobOptions? options = null, string? payload = null)
    {
        options ??= new RecurringJobOptions();
        return new DeclaredRecurringJob("nightly-cleanup", "plain-job", schedule ?? Cron.Hourly(), options.Validate(), options, payload);
    }
}
