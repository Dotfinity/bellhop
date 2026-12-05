using Bellhop.Hosting;
using Bellhop.Notifications;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// Notification rules as code and configuration define them: which settings each trigger takes, how an entry of
/// <c>Bellhop:Notifications:Rules</c> is read, and how the two sources merge, the code's definition winning as a whole.
/// </summary>
public sealed class NotificationRuleTests
{
    private const string _section = "Bellhop:Notifications:Rules:";

    public static TheoryData<NotificationTrigger> Triggers => new(Enum.GetValues<NotificationTrigger>());

    [Theory]
    [Trait("Req", "REQ-410")]
    [MemberData(nameof(Triggers))]
    public void EachTrigger_TakesExactlyTheSettingsItReads(NotificationTrigger trigger)
    {
        var valid = NotificationStoreChecks.Rule("r", trigger);

        valid.FindProblem().Should().BeNull();
        (valid.Threshold.HasValue, valid.Window.HasValue, valid.Tolerance.HasValue).Should().Be(trigger switch
        {
            NotificationTrigger.RepeatedFailures or NotificationTrigger.QueueDepth => (true, false, false),
            NotificationTrigger.FailureRate => (true, true, false),
            NotificationTrigger.RecurringLate or NotificationTrigger.ThrottleStarved => (false, false, true),
            _ => (false, false, false),
        });
        (valid with { Threshold = valid.Threshold.HasValue ? null : 1 }).FindProblem().Should().Contain("threshold");
        (valid with { Window = valid.Window.HasValue ? null : TimeSpan.FromMinutes(1) }).FindProblem().Should().Contain("window");
        (valid with { Tolerance = valid.Tolerance.HasValue ? null : TimeSpan.FromMinutes(1) }).FindProblem().Should().Contain("tolerance");
    }

    [Theory]
    [Trait("Req", "REQ-410")]
    [InlineData(NotificationTrigger.RepeatedFailures, 0.0, "a whole number of at least 1")]
    [InlineData(NotificationTrigger.RepeatedFailures, 2.5, "a whole number of at least 1")]
    [InlineData(NotificationTrigger.QueueDepth, -1.0, "a whole number of at least 0")]
    [InlineData(NotificationTrigger.FailureRate, 1.0, "a fraction from 0 up to, not including, 1")]
    [InlineData(NotificationTrigger.FailureRate, double.NaN, "a fraction")]
    public void AThresholdOutsideItsTriggersRange_IsAProblem(NotificationTrigger trigger, double threshold, string expected) =>
        (NotificationStoreChecks.Rule("r", trigger) with { Threshold = threshold }).FindProblem().Should().Contain(expected);

    [Fact]
    [Trait("Req", "REQ-410")]
    public void ANameChannelTemplateOrDurationNoStoreKeeps_IsAProblem_AndNoneIsQuoted()
    {
        var rule = NotificationStoreChecks.Rule("r");

        (rule with { Name = " padded" }).FindProblem().Should().Contain("name");
        (rule with { Name = "bad\u0007name" }).FindProblem().Should().Contain("control character").And.NotContain("\u0007");
        (rule with { Channel = "" }).FindProblem().Should().Contain("channel");
        (rule with { Template = "\0" }).FindProblem().Should().Contain("template");
        (rule with { Cooldown = TimeSpan.Zero }).FindProblem().Should().Contain("cooldown");
        (rule with { Cooldown = TimeSpan.FromDays(31) }).FindProblem().Should().Contain("at most 30.00:00:00");
        (NotificationStoreChecks.Rule("r", NotificationTrigger.ThrottleStarved) with { Tolerance = TimeSpan.Zero }).FindProblem().Should().Contain("more than zero");
        (NotificationStoreChecks.Rule("r", NotificationTrigger.RecurringLate) with { Tolerance = TimeSpan.FromSeconds(-1) }).FindProblem().Should().Contain("at least zero");
        (NotificationStoreChecks.Rule("r", NotificationTrigger.FailureRate) with { Window = TimeSpan.Zero }).FindProblem().Should().Contain("window");
        (rule with { Trigger = (NotificationTrigger)99 }).FindProblem().Should().Contain("99");
        rule.Cooldown.Should().Be(TimeSpan.FromMinutes(10), "a rule that sets no cooldown has the default");
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "TECH-129")]
    public void AddRule_RefusesARuleThatIsNotValid_AndASecondRuleOfTheSameNameIgnoringCase()
    {
        var registration = new BellhopRegistration();
        var alerts = new BellhopAlertsBuilder(registration);
        alerts.AddRule(NotificationStoreChecks.Rule("dead-letters"));

        FluentActions.Invoking(() => alerts.AddRule(NotificationStoreChecks.Rule("Dead-Letters")))
            .Should().Throw<InvalidOperationException>().WithMessage("*\"Dead-Letters\"*unique, ignoring case*");
        FluentActions.Invoking(() => alerts.AddRule(NotificationStoreChecks.Rule("x") with { Threshold = 1 }))
            .Should().Throw<ArgumentException>().WithMessage("The notification rule \"x\" has a threshold, which the trigger DeadLettered does not read*");
        FluentActions.Invoking(() => alerts.AddRule(null!)).Should().Throw<ArgumentNullException>();
        registration.NotificationRules.Select(r => r.Name).Should().Equal("dead-letters");
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public void AnEntry_IsReadWithEverySetting_KeysIgnoringCase_AndUnsetOnesTakingTheirDefaults()
    {
        var rules = Load(new()
        {
            [_section + "slow-rate:trigger"] = "failureRate",
            [_section + "slow-rate:Channel"] = "ops-chat",
            [_section + "slow-rate:THRESHOLD"] = "0.25",
            [_section + "slow-rate:Window"] = "00:15:00",
            [_section + "slow-rate:Template"] = "{rule}: {subject}",
            [_section + "slow-rate:Cooldown"] = "1.02:00:00",
            [_section + "late:Trigger"] = "RecurringLate",
            [_section + "late:Channel"] = "ops",
            [_section + "late:Tolerance"] = "00:00:00",
        });

        rules.Should().Equal(
            new PublishedNotificationRule(
                new NotificationRule { Name = "late", Trigger = NotificationTrigger.RecurringLate, Channel = "ops", Tolerance = TimeSpan.Zero },
                NotificationRuleOrigin.Configuration,
                false),
            new PublishedNotificationRule(
                new NotificationRule
                {
                    Name = "slow-rate",
                    Trigger = NotificationTrigger.FailureRate,
                    Channel = "ops-chat",
                    Threshold = 0.25,
                    Window = TimeSpan.FromMinutes(15),
                    Template = "{rule}: {subject}",
                    Cooldown = new TimeSpan(1, 2, 0, 0),
                },
                NotificationRuleOrigin.Configuration,
                false));
    }

    [Theory]
    [Trait("Req", "REQ-410")]
    [InlineData("Trigger", null, "has no Trigger")]
    [InlineData("Trigger", "Dead", "has the Trigger \"Dead\", which is not one of DeadLettered, RepeatedFailures")]
    [InlineData("Trigger", "0", "has the Trigger \"0\", which is not one of")]
    [InlineData("Trigger", "DeadLettered,NodeLost", "is not one of")]
    [InlineData("Channel", null, "has no Channel")]
    [InlineData("Cooldown", "10", "has the Cooldown \"10\", which is not a duration written as [d.]hh:mm:ss")]
    [InlineData("Cooldown", "ten minutes", "which is not a duration")]
    [InlineData("Threshold", "1,5", "has the Threshold \"1,5\", which is not a number")]
    [InlineData("Threshold", "3", "has a threshold, which the trigger DeadLettered does not read")]
    [InlineData("Severity", "high", "has the setting \"Severity\", which Bellhop does not read")]
    [InlineData("Cooldown", "bad\u001b[31m", "\"bad\\u001b[31m\"")]
    public void AnEntryThatIsNotValid_IsAProblem_NamingTheRuleAndWhatIsWrong(string key, string? value, string expected)
    {
        var settings = new Dictionary<string, string?>
        {
            [_section + "dead-letters:Trigger"] = "DeadLettered",
            [_section + "dead-letters:Channel"] = "ops",
            [_section + "dead-letters:" + key] = value,
        };

        var problem = FluentActions.Invoking(() => Load(settings)).Should().Throw<InvalidOperationException>().Which.Message;

        problem.Should().StartWith("Bellhop's notification rules are not defined correctly: The notification rule \"dead-letters\" in configuration section Bellhop:Notifications:Rules ")
            .And.Contain(expected).And.NotContain("\u001b");
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public void ARuleInBothCodeAndConfiguration_IsTheCodesAsAWhole_ComparingNamesIgnoringCase_AndOthersComeFromEither()
    {
        var code = new NotificationRule { Name = "Backlog", Trigger = NotificationTrigger.QueueDepth, Channel = "pager", Threshold = 50 };

        var rules = Load(
            new()
            {
                [_section + "backlog:Trigger"] = "QueueDepth",
                [_section + "backlog:Channel"] = "ops",
                [_section + "backlog:Threshold"] = "1000",
                [_section + "backlog:Template"] = "from configuration",
                [_section + "nodes:Trigger"] = "NodeLost",
                [_section + "nodes:Channel"] = "ops",
            },
            code,
            NotificationStoreChecks.Rule("dead-letters"));

        rules.Should().Equal(
            new PublishedNotificationRule(code, NotificationRuleOrigin.Code, OverridesConfiguration: true),
            new PublishedNotificationRule(NotificationStoreChecks.Rule("dead-letters"), NotificationRuleOrigin.Code, OverridesConfiguration: false),
            new PublishedNotificationRule(
                new NotificationRule { Name = "nodes", Trigger = NotificationTrigger.NodeLost, Channel = "ops" }, NotificationRuleOrigin.Configuration, false));
        rules[0].Rule.Template.Should().BeNull("the code's rule replaces the configuration's whole, not setting by setting");
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public void WithNoConfigurationAndNoCode_ThereAreNoRules() => Load([]).Should().BeEmpty();

    private static IReadOnlyList<PublishedNotificationRule> Load(Dictionary<string, string?> settings, params NotificationRule[] code)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var read = new NotificationRulesConfiguration();
        new KeyedConfigurationSource<NotificationRulesConfiguration>(configuration, NotificationRulesConfiguration.SectionPath).Configure(read);
        var registration = new BellhopRegistration();
        registration.NotificationRules.AddRange(code);
        using var rules = new NotificationRules(registration, NullLogger<NotificationRules>.Instance, new FakeOptionsMonitor<NotificationRulesConfiguration>(read));
        return rules.Current;
    }
}
