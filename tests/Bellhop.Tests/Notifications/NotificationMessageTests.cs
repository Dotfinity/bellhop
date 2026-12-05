using Bellhop.Notifications;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// A delivery's message, rendered from its rule's template: the placeholders <c>{rule}</c>, <c>{trigger}</c>,
/// <c>{subject}</c>, <c>{deliveryId}</c> and <c>{createdAt}</c>, everything else literal, unknown placeholders included;
/// the default messages; the <c>[Test] </c> prefix of a test delivery with a template; and every placed value
/// neutralized, so it carries no control, format or separator character. Also a digest's fixed message, which never uses
/// the template: its counts, and its subjects in order, placed as values, within the budget.
/// </summary>
public sealed class NotificationMessageTests
{
    private const char _backslash = (char)92;

    private const string _digestOpening = "Bellhop alert digest: notification rule dead-letters (deadLettered) suppressed ";

    private static readonly DateTimeOffset _created = new(2026, 11, 10, 9, 30, 5, TimeSpan.Zero);

    public static TheoryData<NotificationTrigger> Triggers => [.. Enum.GetValues<NotificationTrigger>()];

    private static NotificationDelivery Delivery(string rule = "dead-letters", string subject = "job-42", bool isTest = false, DateTimeOffset? createdAt = null) => new()
    {
        Id = 42,
        Rule = rule,
        Subject = subject,
        State = NotificationDeliveryState.Pending,
        IsTest = isTest,
        CreatedAt = createdAt ?? _created,
        UpdatedAt = createdAt ?? _created,
        Node = "node-1",
    };

    private static NotificationRule Rule(string? template, NotificationTrigger trigger = NotificationTrigger.DeadLettered) =>
        NotificationStoreChecks.Rule("dead-letters", trigger) with { Template = template };

    private static string Render(NotificationRule rule, NotificationDelivery delivery) => NotificationMessage.Render(rule, delivery, static v => v);

    [Fact]
    [Trait("Req", "TECH-115")]
    public void EveryPlaceholder_IsReplacedByItsValue_AndTheLiteralTextAroundThemIsKeptAsWritten()
    {
        var rendered = Render(
            Rule("Rule={rule}; trigger={trigger}; subject={subject}; id={deliveryId}; at={createdAt}. <b>Runbook</b>: https://ops.example/r?a=1&b=2", NotificationTrigger.QueueDepth),
            Delivery());

        rendered.Should().Be("Rule=dead-letters; trigger=queueDepth; subject=job-42; id=42; at=2026-11-10T09:30:05Z. <b>Runbook</b>: https://ops.example/r?a=1&b=2");
    }

    [Theory]
    [Trait("Req", "TECH-115")]
    [MemberData(nameof(Triggers))]
    public void TheTriggerPlaceholder_IsTheTriggersCamelCaseName(NotificationTrigger trigger)
    {
        var name = trigger.ToString();

        Render(Rule("{trigger}", trigger), Delivery()).Should().Be(char.ToLowerInvariant(name[0]) + name[1..]);
    }

    [Theory]
    [Trait("Req", "TECH-115")]
    [InlineData(0, "2026-11-10T09:30:05Z")]
    [InlineData(2, "2026-11-10T07:30:05Z")]
    [InlineData(-5, "2026-11-10T14:30:05Z")]
    public void TheCreatedAtPlaceholder_IsUtcToTheSecond_WhateverTheOffsetItWasReadWith(int offsetHours, string expected)
    {
        var at = new DateTimeOffset(2026, 11, 10, 9, 30, 5, TimeSpan.FromHours(offsetHours)).AddTicks(9_999_999);

        Render(Rule("{createdAt}"), Delivery(createdAt: at)).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-115")]
    [InlineData("{Rule} {SUBJECT} { rule } {rule } {severity} {} {0}", "{Rule} {SUBJECT} { rule } {rule } {severity} {} {0}")]
    [InlineData("{rule", "{rule")]
    [InlineData("rule}", "rule}")]
    [InlineData("{{rule}}", "{dead-letters}")]
    [InlineData("}{rule}{", "}dead-letters{")]
    [InlineData("{unknown{rule}}", "{unknowndead-letters}")]
    [InlineData("{{subject}", "{job-42")]
    [InlineData("", "")]
    public void AnythingThatIsNotAPlaceholder_IsLiteralText_UnknownPlaceholdersIncluded(string template, string expected)
    {
        Render(Rule(template), Delivery()).Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "TECH-115")]
    [InlineData("{rule}")]
    [InlineData("{subject}{deliveryId}")]
    [InlineData("{createdAt}")]
    public void APlaceholderInAValue_IsNotExpandedAgain(string subject)
    {
        Render(Rule("{subject} / {rule}"), Delivery(subject: subject)).Should().Be($"{subject} / dead-letters");
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "TECH-117")]
    [Trait("Req", "TECH-118")]
    public void ARuleWithoutATemplate_GetsTheDefaultMessage()
    {
        Render(Rule(null, NotificationTrigger.QueueDepth), Delivery(subject: "emails"))
            .Should().Be("Bellhop alert: notification rule dead-letters (queueDepth) fired for emails.");
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    public void ATestDeliveryOfARuleWithoutATemplate_GetsTheDefaultTestMessage_WithoutThePrefix()
    {
        Render(Rule(null), Delivery(subject: NotificationDelivery.TestSubject, isTest: true))
            .Should().Be("Bellhop test alert for notification rule dead-letters (deadLettered), sent with 'send test' on the dashboard.");
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    public void ATestDeliveryOfARuleWithATemplate_IsTheRenderedTemplate_AfterTheTestPrefix_AndARealOneHasNoPrefix()
    {
        var rule = Rule("{rule} fired for {subject}");

        Render(rule, Delivery(subject: NotificationDelivery.TestSubject, isTest: true)).Should().Be("[Test] dead-letters fired for test");
        Render(rule, Delivery(subject: "job-42")).Should().Be("dead-letters fired for job-42");
    }

    [Theory]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "NFR-41")]
    [InlineData("line\nbreak", "line\\u000abreak")]
    [InlineData("cr\r\nlf", "cr\\u000d\\u000alf")]
    [InlineData("tab\tbell\u0007esc\u001b[31m", "tab\\u0009bell\\u0007esc\\u001b[31m")]
    [InlineData("del\u007fc1\u0085", "del\\u007fc1\\u0085")]
    [InlineData("rlo\u202Egnp.exe", "rlo\\u202egnp.exe")]
    [InlineData("zero\u200Bwidth\u200C\u200D\u2060\uFEFF", "zero\\u200bwidth\\u200c\\u200d\\u2060\\ufeff")]
    [InlineData("isolates\u2066\u2067\u2068\u2069", "isolates\\u2066\\u2067\\u2068\\u2069")]
    [InlineData("separators\u2028\u2029", "separators\\u2028\\u2029")]
    [InlineData("emoji \U0001F680 and é", "emoji \U0001F680 and é")]
    public void EveryPlacedValue_IsNeutralized_EachControlFormatAndSeparatorCharacterWrittenAsAnEscape(string subject, string expected)
    {
        Render(Rule("[{subject}]"), Delivery(subject: subject)).Should().Be($"[{expected}]");
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    public void TheTransform_IsAppliedToEachNeutralizedValue_AndNeverToTheLiteralText()
    {
        var seen = new List<string>();

        var rendered = NotificationMessage.Render(Rule("a.b {subject} c.d {rule}"), Delivery(subject: "x\ny"), v =>
        {
            seen.Add(v);
            return $"<{v}>";
        });

        rendered.Should().Be("a.b <x\\u000ay> c.d <dead-letters>");
        seen.Should().Equal("x\\u000ay", "dead-letters");
    }

    [Theory]
    [Trait("Req", "REQ-414")]
    [InlineData(1, 1, "job-1", "1 delivery over its cap during its cooldown, for 1 subject: job-1.")]
    [InlineData(2, 1, "job-1", "2 deliveries over its cap during its cooldown, for 1 subject: job-1.")]
    [InlineData(6, 5, "s11,s12,s13,s14,s15", "6 deliveries over its cap during its cooldown, for 5 subjects: s11, s12, s13, s14, s15.")]
    [InlineData(40, 40, "s11,s12", "40 deliveries over its cap during its cooldown, for 40 subjects: s11, s12 and 38 more.")]
    public void ADigestsMessage_SaysHowManyDeliveriesForHowManySubjects_AndListsThemInOrder(int deliveries, int subjectCount, string subjects, string expectedEnd)
    {
        Render(Rule(null), Digest(new() { SuppressedDeliveries = deliveries, SuppressedSubjects = subjectCount, Subjects = subjects.Split(',') }))
            .Should().Be(_digestOpening + expectedEnd);
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    public void ADigest_NeverUsesItsRulesTemplate_NorTheTestPrefix_AndNamesTheRuleAndTrigger()
    {
        var rule = NotificationStoreChecks.Rule("backlog", NotificationTrigger.QueueDepth) with { Template = "Queue {subject} is over: {rule}" };

        Render(rule, Digest(Said(1, 1, "emails"), rule: "backlog")).Should().Be(
            "Bellhop alert digest: notification rule backlog (queueDepth) suppressed 1 delivery over its cap during its cooldown, for 1 subject: emails.");
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    public void ADigestWithoutCounts_SaysOnlyThatTheCapSuppressedDeliveries()
    {
        Render(Rule("{subject}"), Digest(null)).Should().Be(_digestOpening + "deliveries over its cap during its cooldown.");
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    public void ADigestsSubjects_AreListedUpToTheBudgetExactly_AndTheRestCountedAsMore_EvenWhenALaterOneWouldFit()
    {
        // 100 + 28 * (2 + 100) + (2 + 42) is exactly the budget; the next, of one character, would go past it.
        var subjects = Enumerable.Range(0, 29).Select(i => $"{i:D2}" + new string('x', 98)).Append(new string('y', 42)).Append("z").Append("w").ToList();
        var listed = subjects.Take(30).ToList();
        (listed.Sum(s => s.Length) + (2 * 29)).Should().Be(NotificationMessage.MaxDigestSubjectsLength);

        var rendered = Render(Rule(null), Digest(Said(40, subjects.Count, [.. subjects])));

        rendered.Should().Be(_digestOpening + $"40 deliveries over its cap during its cooldown, for 32 subjects: {string.Join(", ", listed)} and 2 more.");
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    public void ADigestsFirstSubject_IsListedWhole_EvenWhenItAloneIsLongerThanTheBudget()
    {
        var longest = new string('j', NotificationMessage.MaxDigestSubjectsLength + 500);

        Render(Rule(null), Digest(Said(3, 3, longest, "b", "c"))).Should().Be(
            _digestOpening + $"3 deliveries over its cap during its cooldown, for 3 subjects: {longest} and 2 more.");
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-115")]
    public void ADigestsSubjects_AreNeutralizedAndTransformedLikeAnyValue_AndTheBudgetCountsWhatIsPlaced()
    {
        var seen = new List<string>();
        var rendered = NotificationMessage.Render(Rule(null), Digest(Said(2, 2, "line\nbreak", "a.b")), v =>
        {
            seen.Add(v);
            return $"<{v}>";
        });

        rendered.Should().Be($"Bellhop alert digest: notification rule <dead-letters> (<deadLettered>) suppressed 2 deliveries over its cap during its cooldown, for 2 subjects: <line{_backslash}u000abreak>, <a.b>.");
        seen.Should().Equal("dead-letters", "deadLettered", $"line{_backslash}u000abreak", "a.b");

        // 49 dots in each 100-character subject: defanged, each places 149 characters, so fewer fit the budget.
        var dotted = Enumerable.Range(0, 40).Select(i => $"{i:D2}" + string.Concat(Enumerable.Repeat("x.", 49))).ToList();
        dotted.Should().OnlyContain(s => s.Length == 100);
        var plain = NotificationMessage.Render(Rule(null), Digest(Said(40, 40, [.. dotted])), static v => v);
        var defanged = NotificationMessage.Render(Rule(null), Digest(Said(40, 40, [.. dotted])), NotificationMessage.Defang);

        plain.Should().EndWith(" and 11 more.", "100 + 28 * 102 characters fit: 29 subjects");
        defanged.Should().EndWith(" and 21 more.", "149 + 18 * 151 characters fit: 19 subjects");
    }

    private static NotificationDigest Said(int deliveries, int subjectCount, params string[] subjects) =>
        new() { SuppressedDeliveries = deliveries, SuppressedSubjects = subjectCount, Subjects = subjects };

    private static NotificationDelivery Digest(NotificationDigest? digest, string rule = "dead-letters") => new()
    {
        Id = 43,
        Rule = rule,
        Subject = NotificationDelivery.DigestSubject,
        State = NotificationDeliveryState.Pending,
        IsDigest = true,
        Digest = digest,
        CreatedAt = _created,
        UpdatedAt = _created,
        Node = "node-1",
    };
}
