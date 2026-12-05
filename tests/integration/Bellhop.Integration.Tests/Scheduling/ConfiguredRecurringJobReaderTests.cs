using Bellhop.Scheduling;
using static Bellhop.Tests.Scheduling.RecurringConfiguration;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// How an entry of configuration section Bellhop:RecurringJobs is read: as text, through the configuration source the
/// node registers, into the definition it stores, or a problem that names the job and says what is wrong.
/// </summary>
public sealed class ConfiguredRecurringJobReaderTests
{
    private static readonly DateTimeOffset _storeNow = At(2026, 11, 20, 12, 30);

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-202")]
    [Trait("Req", "INV-209")]
    public void AnEntryWithOnlyJobAndSchedule_IsAnActiveConfigurationJob_WithTheDefaultsOfCode()
    {
        var job = Valid(Plain("nightly-export", "0 3 * * *"), "nightly-export");

        var created = job.Create(_storeNow);

        created.Should().BeEquivalentTo(new
        {
            Name = "nightly-export",
            Origin = RecurringJobOrigin.Configuration,
            State = RecurringJobState.Active,
            JobName = "PlainJob",
            Schedule = "0 3 * * *",
            TimeMode = TimeMode.Utc,
            TimeZone = (string?)null,
            MisfirePolicy = MisfirePolicy.RunOnce,
            MaxRunAllOccurrences = 1,
            OverlapPolicy = OverlapPolicy.Skip,
            MaxQueuedOccurrences = 1,
            OrphanPolicy = OrphanPolicy.Orphan,
            AllowRuntimeOverride = false,
            ActiveFrom = (DateTimeOffset?)null,
            ActiveUntil = (DateTimeOffset?)null,
            Payload = (string?)null,
            NextRunAt = (DateTimeOffset?)At(2026, 11, 21, 3),
        });
        created.DefinitionHash.Should().MatchRegex("^configuration:[0-9a-f]{64}$");
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-233")]
    public void EverySetting_IsReadIntoTheDefinition()
    {
        var job = Valid(
            Plain(
                "nightly-export",
                "0 3 * * *",
                ("TimeMode", "Local"),
                ("TimeZone", "Europe/Berlin"),
                ("MisfirePolicy", "RunAll"),
                ("MaxRunAllOccurrences", "3"),
                ("OverlapPolicy", "Queue"),
                ("MaxQueuedOccurrences", "2"),
                ("OrphanPolicy", "Delete"),
                ("AllowRuntimeOverride", "true"),
                ("ActiveFrom", "2026-12-01T00:00:00Z"),
                ("ActiveUntil", "2026-12-31T23:59:59+01:00"),
                Payload(new PlainJob("ops", 7))),
            "nightly-export");

        job.Definition.Should().BeEquivalentTo(new
        {
            TimeMode = TimeMode.Local,
            TimeZone = "Europe/Berlin",
            MisfirePolicy = MisfirePolicy.RunAll,
            MaxRunAllOccurrences = 3,
            OverlapPolicy = OverlapPolicy.Queue,
            MaxQueuedOccurrences = 2,
            OrphanPolicy = OrphanPolicy.Delete,
            AllowRuntimeOverride = true,
            Payload = RecurringTesting.PayloadOf(new PlainJob("ops", 7)),
        });
        (job.Definition.ActiveFrom, job.Definition.ActiveUntil).Should().Be(((DateTimeOffset?)At(2026, 12, 1), (DateTimeOffset?)At(2026, 12, 31, 22, 59, 59)));
        job.Zone.Should().Be(Berlin);
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    public void KeysAndEnumNames_IgnoreCase_AsConfigurationKeysDo()
    {
        var settings = Entry("nightly-export", ("job", "PlainJob"), ("SCHEDULE", "@every 00:15:00"), ("misfirepolicy", "skip"), ("allowRuntimeOverride", "True"));

        var job = Valid(settings, "nightly-export");

        (job.Definition.Schedule, job.Definition.MisfirePolicy, job.Definition.AllowRuntimeOverride).Should().Be(("@every 00:15:00", MisfirePolicy.Skip, true));
    }

    [Theory]
    [Trait("Req", "REQ-232")]
    [InlineData("send-welcome-email")]
    [InlineData("welcome-email")]
    [InlineData("SendWelcome")]
    public void TheJob_IsNamedByTheJobNameOrAnAlias_AndStoredAsTheJobName(string named)
    {
        var job = Valid(Entry("welcome", ("Job", named), ("Schedule", "0 9 * * *"), ("Payload", "{\"Email\":\"new@example.com\"}")), "welcome");

        job.Definition.JobName.Should().Be("send-welcome-email");
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-204")]
    public void ThePayload_IsStoredAsTheSerializersOwnText_SoTheHashDoesNotDependOnHowItIsWritten()
    {
        var spaced = Valid(Plain("r1", "0 3 * * *", ("Payload", "{ \"Count\" : 7,  \"To\" : \"ops\" }")), "r1");
        var compact = Valid(Plain("r1", "0 3 * * *", Payload(new PlainJob("ops", 7))), "r1");

        spaced.Definition.Payload.Should().Be(RecurringTesting.PayloadOf(new PlainJob("ops", 7)));
        spaced.DefinitionHash.Should().Be(compact.DefinitionHash);
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "INV-209")]
    public void AnEntry_HashesAsTheSameDefinitionInCode_UnderTheConfigurationPrefix()
    {
        var options = new RecurringJobOptions { MisfirePolicy = MisfirePolicy.Skip, OrphanPolicy = OrphanPolicy.Delete, ActiveUntil = At(2026, 12, 24) };
        var code = new Release(("r1", Schedule.Parse("0 3 * * *"), new PlainJob("ops", 7), options))["r1"];

        var configured = Valid(
            Plain("r1", "0 3 * * *", ("MisfirePolicy", "Skip"), ("OrphanPolicy", "Delete"), ("ActiveUntil", "2026-12-24T00:00:00Z"), Payload(new PlainJob("ops", 7))),
            "r1");

        configured.DefinitionHash.Should().Be(DeclaredRecurringJob.ConfigurationHashPrefix + code.DefinitionHash, "only the origin differs");
        configured.Definition.Should().BeEquivalentTo(code.Definition, o => o.Excluding(j => j.Origin).Excluding(j => j.DefinitionHash));
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    public void EmptyValues_CountAsNotSet()
    {
        var job = Valid(Plain("r1", "0 3 * * *", ("TimeZone", ""), ("MisfirePolicy", ""), ("Payload", "")), "r1");

        (job.Definition.TimeZone, job.Definition.MisfirePolicy, job.Definition.Payload).Should().Be(((string?)null, MisfirePolicy.RunOnce, (string?)null));
    }

    public static TheoryData<string, Dictionary<string, string?>, string> Problems => new()
    {
        { "no job", Entry("r1", ("Schedule", "0 3 * * *")), "has no Job" },
        { "an empty job", Entry("r1", ("Job", ""), ("Schedule", "0 3 * * *")), "has no Job" },
        { "a job not registered", Entry("r1", ("Job", "Bellhop.Tests.PlainJob"), ("Schedule", "0 3 * * *")), "\"Bellhop.Tests.PlainJob\", which is not the job name or alias" },
        { "no schedule", Entry("r1", ("Job", "PlainJob")), "has no Schedule" },
        { "a schedule of four fields", Plain("r1", "0 3 * *"), "has an invalid schedule" },
        { "an unknown setting", Plain("r1", "0 3 * * *", ("MisfirePolciy", "Skip")), "\"MisfirePolciy\", which Bellhop does not read" },
        { "a setting nested in the payload", Plain("r1", "0 3 * * *", ("Payload:To", "ops")), "\"Payload:To\", which Bellhop does not read" },
        { "a time mode by number", Plain("r1", "0 3 * * *", ("TimeMode", "1")), "has the TimeMode \"1\", which is not one of Utc, Local" },
        { "an undefined policy", Plain("r1", "0 3 * * *", ("OverlapPolicy", "Sometimes")), "has the OverlapPolicy \"Sometimes\"" },
        { "two time modes, as a list of names", Plain("r1", "0 3 * * *", ("TimeMode", "Utc,Local")), "has the TimeMode \"Utc,Local\", which is not one of Utc, Local" },
        { "two policies, as a list of names", Plain("r1", "0 3 * * *", ("MisfirePolicy", "Skip, RunAll")), "has the MisfirePolicy \"Skip, RunAll\", which is not one of" },
        { "a maximum that is not a number", Plain("r1", "0 3 * * *", ("MaxQueuedOccurrences", "two")), "\"two\", which is not a whole number" },
        { "a flag that is not true or false", Plain("r1", "0 3 * * *", ("AllowRuntimeOverride", "yes")), "\"yes\", which is not true or false" },
        { "a start without an offset", Plain("r1", "0 3 * * *", ("ActiveFrom", "2026-12-01T00:00:00")), "ActiveFrom \"2026-12-01T00:00:00\", which is not an instant with its offset" },
        { "an end that is no instant", Plain("r1", "0 3 * * *", ("ActiveUntil", "next week")), "ActiveUntil \"next week\", which is not an instant" },
        { "an end before the start", Plain("r1", "0 3 * * *", ("ActiveFrom", "2026-12-02T00:00:00Z"), ("ActiveUntil", "2026-12-01T00:00:00Z")), "is before the ActiveFrom" },
        { "a start within a second", Plain("r1", "0 3 * * *", ("ActiveFrom", "2026-12-01T00:00:00.5Z")), "is not a whole number of seconds" },
        { "Local without a zone", Plain("r1", "0 3 * * *", ("TimeMode", "Local")), "has invalid options" },
        { "Local with a zone that is not IANA", Plain("r1", "0 3 * * *", ("TimeMode", "Local"), ("TimeZone", "Mars/Olympus_Mons")), "Mars/Olympus_Mons" },
        { "a zone in Utc", Plain("r1", "0 3 * * *", ("TimeZone", "Europe/Berlin")), "has invalid options" },
        { "a queue maximum under Skip", Plain("r1", "0 3 * * *", ("MaxQueuedOccurrences", "2")), "the OverlapPolicy is Skip" },
        { "a payload of another job", Plain("r1", "0 3 * * *", ("Payload", "[1, 2]")), "has a Payload that is not a PlainJob job" },
    };

    [Theory]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-210")]
    [MemberData(nameof(Problems))]
    public void AnEntryThatIsNotValid_IsAProblem_NamingTheJobAndWhatIsWrong(string entry, Dictionary<string, string?> settings, string problem)
    {
        var (job, found) = Build(settings, "r1");

        job.Should().BeNull(entry);
        found.Should().StartWith($"The recurring job \"r1\" in configuration section {Section} ", entry).And.Contain(problem, entry);
    }

    public static TheoryData<string, string, string, string> ControlCharacters => new()
    {
        { "a newline in the schedule", "Schedule", "0 3 * * *\nForged: entry", "\"0 3 * * *\\u000aForged: entry\"" },
        { "a tab in the schedule", "Schedule", "0\t3 * * *", "\"0\\u00093 * * *\"" },
        { "an escape in the zone", "TimeZone", "Europe/Berlin\u001b[2J", "\"Europe/Berlin\\u001b[2J\"" },
    };

    [Theory]
    [Trait("Req", "REQ-232")]
    [Trait("Req", "REQ-210")]
    [MemberData(nameof(ControlCharacters))]
    public void AScheduleOrZoneHoldingAControlCharacter_IsRefusedBeforeItIsRead_QuotingItEscaped(string entry, string key, string value, string quoted)
    {
        var settings = key == "Schedule"
            ? Plain("r1", value)
            : Plain("r1", "0 3 * * *", ("TimeMode", "Local"), (key, value));

        var (job, problem) = Build(settings, "r1");

        job.Should().BeNull(entry);
        problem.Should().Contain($"has the {key} {quoted}, which holds a control character.", entry);
        problem!.Any(char.IsControl).Should().BeFalse("{0}: no control character reaches the log", entry);
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    public void AName_NoStoreCanKeep_IsAProblem()
    {
        var name = new string('n', Bellhop.Storage.NewJob.MaxNameLength + 1);

        Build(Plain(name, "0 3 * * *"), name).Problem.Should().Contain("has a name no store can keep");
    }

    [Fact]
    [Trait("Req", "REQ-232")]
    public void AProblem_EscapesTheControlCharactersOfWhatItQuotes_SoTheyNeverReachTheLog()
    {
        var problem = Build(Plain("r1", "0 3 * * *", ("TimeMode", "Local\nForged: entry")), "r1").Problem;

        problem.Should().Contain("\"Local\\u000aForged: entry\"").And.NotContain("\n");
    }

    [Fact]
    [Trait("Req", "TECH-120")]
    [Trait("Req", "REQ-232")]
    public void TheSection_IsReadAsOneEntryPerChild_InTheOrderConfigurationListsThem_WithEveryValueAsText()
    {
        var read = Read(Of(Plain("b-job", "0 3 * * *", ("MaxQueuedOccurrences", "x")), Plain("a-job", "0 4 * * *"), Entry("c-job", ("Payload:To", "ops"))));

        read.Entries.Select(e => e.Name).Should().Equal("a-job", "b-job", "c-job");
        read.Entries[1].Settings.Should().Contain("maxqueuedoccurrences", "x");
        read.Entries[2].Settings.Keys.Should().Equal("Payload:To");
    }

    /// <summary>The job of the entry, which must be valid.</summary>
    private static DeclaredRecurringJob Valid(Dictionary<string, string?> settings, string name)
    {
        var (job, problem) = Build(settings, name);
        problem.Should().BeNull();
        return job!;
    }

    private static (DeclaredRecurringJob? Job, string? Problem) Build(Dictionary<string, string?> settings, string name)
    {
        var entry = Read(settings).Entries.Should().ContainSingle(e => e.Name == name).Subject;
        ConfiguredRecurringJobReader.TryBuild(entry, Registry(), Payloads(), out var job, out var problem);
        return (job, problem);
    }
}
