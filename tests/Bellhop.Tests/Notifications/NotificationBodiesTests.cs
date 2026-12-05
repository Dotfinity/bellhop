using System.Globalization;
using System.Text;
using System.Text.Json;
using Bellhop.Notifications;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The bodies the webhook channels post, as each receiver reads them: no value placed in a message can become markup, a
/// mention or a link, nor break out of its JSON string. Slack's text escapes &amp;, &lt; and &gt; and defangs every value
/// with a zero-width space after each '.', ':' and '@'; Teams' one TextRun reads no Markdown and its values are defanged
/// too; the generic webhook's envelope round-trips the stored rule and subject and carries the message neutralized.
/// The template's literal text is the operator's and is kept.
/// </summary>
public sealed class NotificationBodiesTests
{
    private const char _zwsp = (char)0x200B;
    private const string _template = "A {subject} B {rule} C";

    // Pieces a hostile value is built from: Slack control sequences, mentions, links, Markdown, JSON breakers, control,
    // bidirectional and zero-width characters, separators, a placeholder and a surrogate pair.
    private static readonly string[] _pieces =
    [
        "<", ">", "&", "&amp;", "&lt;", "|", "<!channel>", "<!here>", "<@U123>", "<#C123>", "<https://evil.example|click>", "@here", "@channel",
        "@", ".", ":", "//", "https://evil.example", "evil.example", "a@b.example", "mailto:x@y.example", "*bold*", "_it_", "~s~", "`code`",
        "[x](https://e)", "**", "#", "\"", "\\", "}", "{", "{rule}", "]", "\n", "\r", "\t", ((char)0).ToString(), ((char)7).ToString(),
        ((char)0x1B).ToString(), ((char)0x7F).ToString(), ((char)0x85).ToString(), ((char)0x202E).ToString(), ((char)0x202D).ToString(),
        ((char)0x2066).ToString(), ((char)0x200B).ToString(), ((char)0x200D).ToString(), ((char)0xFEFF).ToString(), ((char)0x2028).ToString(),
        ((char)0x2029).ToString(), char.ConvertFromUtf32(0x1F680), "é", "ok", "job-42", " ",
    ];

    public static TheoryData<string> HostileValues =>
    [
        "<!channel>", "<!here|here>", "<@U123>", "<https://evil.example|click>", "@here", "@channel", "*bold*", "https://evil.example",
        "evil.example", "a@b.example", "\"}, \"text\": \"injected", "\\", "}", "[x](https://e)", "line\nbreak", "bell" + (char)7,
        "rlo" + (char)0x202E + "gnp.exe", "zero" + _zwsp + "width" + (char)0xFEFF, "sep" + (char)0x2028, "&lt;!channel&gt;",
    ];

    private static NotificationDelivery Delivery(string rule, string subject, bool isTest = false) => new()
    {
        Id = 7,
        Rule = rule,
        Subject = subject,
        State = NotificationDeliveryState.Pending,
        IsTest = isTest,
        CreatedAt = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero),
        UpdatedAt = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero),
        Node = "node-1",
    };

    private static NotificationRule Rule(string? template = _template) => ChannelHarness.Rule("rule", "ops", template);

    [Theory]
    [Trait("Req", "TECH-116")]
    [MemberData(nameof(HostileValues))]
    public void InSlack_AHostileValue_CannotFormAControlSequenceMentionOrLink(string value)
    {
        var text = SlackText(Rule(), Delivery(value, value));

        ExpectInertSlackText(text);
        Unslack(text).Should().Be($"A {Neutralized(value)} B {Neutralized(value)} C");
        text.Should().NotContain("<!").And.NotContain("<@").And.NotContain("<http").And.NotContain("@here").And.NotContain("@channel")
            .And.NotContain("://").And.NotContain("evil.example").And.NotContain("a@b");
    }

    [Theory]
    [Trait("Req", "TECH-117")]
    [MemberData(nameof(HostileValues))]
    public void InTeams_AHostileValue_IsPlainTextInTheOneTextRun_AndCannotFormALinkOrMention(string value)
    {
        var text = TeamsText(Rule(), Delivery(value, value));

        ExpectDefanged(text);
        text.Replace(_zwsp.ToString(), "", StringComparison.Ordinal).Should().Be($"A {Neutralized(value)} B {Neutralized(value)} C");
        text.Should().NotContain("](https://").And.NotContain("@here").And.NotContain("://").And.NotContain("evil.example");
    }

    [Theory]
    [Trait("Req", "TECH-115")]
    [MemberData(nameof(HostileValues))]
    public void InTheWebhookEnvelope_AHostileValue_StaysInsideItsString_TheRuleAndSubjectRoundTrip_AndTheMessageIsNeutralized(string value)
    {
        var body = NotificationBodies.Webhook(Rule(), Delivery(value, value), attempt: 3);

        ExpectWebhookEnvelope(body, value, value, $"A {Neutralized(value)} B {Neutralized(value)} C");
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "TECH-117")]
    public void TheTemplatesLiteralText_IsKept_InSlackEscapedAsItsTextRequires_AndNotDefanged()
    {
        var rule = Rule("<b>Deploy</b> & co: see https://ops.example/runbook @oncall for {subject}");
        var delivery = Delivery("rule", "job.1");

        SlackText(rule, delivery).Should().Be($"&lt;b&gt;Deploy&lt;/b&gt; &amp; co: see https://ops.example/runbook @oncall for job.{_zwsp}1");
        TeamsText(rule, delivery).Should().Be($"<b>Deploy</b> & co: see https://ops.example/runbook @oncall for job.{_zwsp}1");
        Json(NotificationBodies.Webhook(rule, delivery, 1)).GetProperty("message").GetString()
            .Should().Be("<b>Deploy</b> & co: see https://ops.example/runbook @oncall for job.1", "the generic webhook's receiver decides what its message means");
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "TECH-117")]
    [Trait("Req", "REQ-409")]
    public void ATestDeliveryWithATemplate_IsPrefixedInEveryFormat()
    {
        var delivery = Delivery("rule", NotificationDelivery.TestSubject, isTest: true);

        SlackText(Rule("{rule}: {subject}"), delivery).Should().Be("[Test] rule: test");
        TeamsText(Rule("{rule}: {subject}"), delivery).Should().Be("[Test] rule: test");
        var envelope = Json(NotificationBodies.Webhook(Rule("{rule}: {subject}"), delivery, 1));
        (envelope.GetProperty("message").GetString(), envelope.GetProperty("isTest").GetBoolean()).Should().Be(("[Test] rule: test", true));
    }

    [Fact]
    [Trait("Req", "REQ-414")]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "TECH-117")]
    public void ADigest_PlacesItsSubjectsAsValues_InSlackEscapedAndDefanged_InTeamsDefanged_AndTheEnvelopeSaysItIsADigest()
    {
        const string opening = "Bellhop alert digest: notification rule rule (deadLettered) suppressed 3 deliveries over its cap during its cooldown, for 2 subjects: ";
        var digest = Delivery("rule", NotificationDelivery.DigestSubject) with
        {
            IsDigest = true,
            Digest = new() { SuppressedDeliveries = 3, SuppressedSubjects = 2, Subjects = ["<!channel>", "a@evil.example"] },
        };

        SlackText(Rule(), digest).Should().Be(opening + $"&lt;!channel&gt;, a@{_zwsp}evil.{_zwsp}example.", "the digest's literal text is kept, its subjects are values");
        TeamsText(Rule(), digest).Should().Be(opening + $"<!channel>, a@{_zwsp}evil.{_zwsp}example.");
        var envelope = Json(NotificationBodies.Webhook(Rule(), digest, attempt: 2));
        (envelope.GetProperty("isDigest").GetBoolean(), envelope.GetProperty("isTest").GetBoolean(), envelope.GetProperty("subject").GetString())
            .Should().Be((true, false, NotificationDelivery.DigestSubject));
        envelope.GetProperty("message").GetString().Should().Be(opening + "<!channel>, a@evil.example.", "the generic webhook's receiver decides what its message means");
        envelope.EnumerateObject().Should().HaveCount(9);
    }

    [Fact]
    [Trait("Req", "TECH-116")]
    public void SlacksBody_TurnsOffMarkdownParsingMentionsAndUnfurls_WhateverTheMessage()
    {
        var root = Json(NotificationBodies.Slack(Rule(), Delivery("<!channel>", "*bold*")));

        (root.GetProperty("mrkdwn").GetBoolean(), root.GetProperty("parse").GetString(), root.GetProperty("link_names").GetBoolean())
            .Should().Be((false, "none", false));
        (root.GetProperty("unfurl_links").GetBoolean(), root.GetProperty("unfurl_media").GetBoolean()).Should().Be((false, false));
    }

    [Fact]
    [Trait("Req", "TECH-115")]
    [Trait("Req", "TECH-116")]
    [Trait("Req", "TECH-117")]
    public void RandomValues_NeverBreakAnyFormatsInvariants()
    {
        RandomCases.ForAll(500, random =>
        {
            var rule = RandomValue(random);
            var subject = RandomValue(random);
            var expected = $"A {Neutralized(subject)} B {Neutralized(rule)} C";
            var delivery = Delivery(rule, subject, isTest: false);

            var slack = SlackText(Rule(), delivery);
            ExpectInertSlackText(slack);
            Unslack(slack).Should().Be(expected);

            var teams = TeamsText(Rule(), delivery);
            ExpectDefanged(teams);
            teams.Replace(_zwsp.ToString(), "", StringComparison.Ordinal).Should().Be(expected);

            ExpectWebhookEnvelope(NotificationBodies.Webhook(Rule(), delivery, 1), rule, subject, expected);
        });
    }

    private static string RandomValue(Random random)
    {
        var builder = new StringBuilder();
        for (var i = random.Next(1, 12); i > 0; i--)
        {
            builder.Append(random.Next(4) == 0 ? (char)random.Next(0x20, 0x7F) : random.Pick(_pieces));
        }

        return builder.ToString();
    }

    // The neutralization the message contract states: each control, format, line or paragraph separator character as \uXXXX.
    private static string Neutralized(string value)
    {
        var builder = new StringBuilder();
        foreach (var c in value)
        {
            if (char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                builder.Append('\\').Append('u').Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static JsonElement Json(byte[] body)
    {
        Encoding.UTF8.GetString(body).Should().MatchRegex("^[\\x20-\\x7e]*$", "the body is printable ASCII: every other character is escaped");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static string SlackText(NotificationRule rule, NotificationDelivery delivery)
    {
        var root = Json(NotificationBodies.Slack(rule, delivery));
        root.EnumerateObject().Select(p => p.Name).Should().Equal("text", "mrkdwn", "parse", "link_names", "unfurl_links", "unfurl_media");
        return root.GetProperty("text").GetString()!;
    }

    private static string TeamsText(NotificationRule rule, NotificationDelivery delivery)
    {
        var root = Json(NotificationBodies.Teams(rule, delivery));
        var block = root.GetProperty("attachments").EnumerateArray().Single().GetProperty("content").GetProperty("body").EnumerateArray().Single();
        block.GetProperty("type").GetString().Should().Be("RichTextBlock");
        var run = block.GetProperty("inlines").EnumerateArray().Should().ContainSingle().Subject;
        run.EnumerateObject().Select(p => p.Name).Should().Equal(["type", "text"], "a TextRun with no style, link or Markdown of any kind");
        run.GetProperty("type").GetString().Should().Be("TextRun");
        return run.GetProperty("text").GetString()!;
    }

    private static void ExpectWebhookEnvelope(byte[] body, string rule, string subject, string message)
    {
        var root = Json(body);
        (root.GetProperty("rule").GetString(), root.GetProperty("subject").GetString()).Should().Be((rule, subject), "the stored values round-trip");
        root.GetProperty("message").GetString().Should().Be(message);
        (root.GetProperty("isTest").GetBoolean(), root.GetProperty("isDigest").GetBoolean()).Should().Be((false, false));
        root.EnumerateObject().Should().HaveCount(9, "no value added a member");
    }

    // No raw '<' or '>', and every '&' starts one of Slack's three escapes.
    private static void ExpectInertSlackText(string text)
    {
        text.Should().NotContainAny("<", ">");
        for (var i = text.IndexOf('&', StringComparison.Ordinal); i >= 0; i = text.IndexOf('&', i + 1))
        {
            var rest = text[i..];
            (rest.StartsWith("&amp;", StringComparison.Ordinal) || rest.StartsWith("&lt;", StringComparison.Ordinal) || rest.StartsWith("&gt;", StringComparison.Ordinal))
                .Should().BeTrue("the '&' at {0} of \"{1}\" starts an escape", i, text);
        }

        ExpectDefanged(text);
    }

    // The literal text of these templates has no '.', ':' or '@', so every one is a value's, and each is followed by a
    // zero-width space; the only format characters left are those spaces, each after one.
    private static void ExpectDefanged(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '.' or ':' or '@')
            {
                (i + 1 < text.Length && text[i + 1] == _zwsp).Should().BeTrue("'{0}' at {1} of \"{2}\" is defanged", c, i, text);
            }
            else if (c == _zwsp)
            {
                (i > 0 && text[i - 1] is '.' or ':' or '@').Should().BeTrue("a zero-width space is only ever the defanging one");
            }
            else
            {
                (char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                    .Should().BeFalse("no raw control, format or separator character reaches the receiver: {0}", (int)c);
            }
        }
    }

    private static string Unslack(string text) =>
        text.Replace(_zwsp.ToString(), "", StringComparison.Ordinal)
            .Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
}
