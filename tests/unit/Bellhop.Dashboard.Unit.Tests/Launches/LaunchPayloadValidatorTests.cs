using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Dashboard.Launches;
using Bellhop.Tests.TestSupport;

namespace Bellhop.Dashboard.Tests.Launches;

/// <summary>
/// The launch form's server-side rules over the conformance record <see cref="LaunchForm"/>, under reflection and under
/// source-generated metadata: values that pass read back as entered, and each broken rule is an error at its field's
/// path, never quoting a value.
/// </summary>
public sealed class LaunchPayloadValidatorTests
{
    public static TheoryData<string> Kinds => LaunchMetadata.Kinds;

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "TECH-95")]
    [Trait("Req", "REQ-319")]
    public void ValuesThatPassEveryRule_ReadBackAsEntered_AndHaveNoError(string kind)
    {
        var form = Read(kind, LaunchForm.ValidJson);

        form.Title.Should().Be("Monthly sales");
        form.Day.Should().Be(12);
        form.Frequency.Should().Be(ReportFrequency.Monthly);
        form.Format.Should().Be(ReportFormat.Csv);
        form.SendAt.Should().Be(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.FromHours(1)));
        form.SendAt.Offset.Should().Be(TimeSpan.FromHours(1));
        form.CutOff.Should().Be(new DateTime(2026, 12, 23, 18, 30, 0));
        form.CutOff.Kind.Should().Be(DateTimeKind.Unspecified);
        form.NotBefore.Should().BeNull();
        form.Copies.Should().Be(2);
        form.Recipient.Should().Be(new ReportRecipient("olga@example.com", "Olga"));
        form.Lines.Should().Equal(new ReportLine { Label = "North", Quantity = 3 }, new ReportLine { Label = "South", Quantity = 4 });
        form.Extras.Should().ContainKey("east").WhoseValue.Should().Be(new ReportLine { Label = "East", Quantity = 1 });
        form.ApiToken.Should().Be(SecretScan.CanaryPassword);
        form.Notes.Should().Be("First line\nSecond line");
        form.Channels.Should().Equal("email");
        form.Link.Should().Be("https://reports.example/sales");
        form.Ratio.Should().Be(2.5);
        form.Until.Should().Be(new DateTime(2027, 1, 31));
        form.At.Should().Be("09:00");
        Validator(kind).Validate(form, typeof(LaunchForm)).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-319")]
    [Trait("Req", "TECH-95")]
    public void EachBrokenRule_IsAnErrorAtItsFieldsPath_InNestedRecordsAndCollectionsToo(string kind)
    {
        var json = Change(LaunchForm.ValidJson, form =>
        {
            form["title"] = "";
            form["day"] = 40;
            form["recipient"]!["email"] = "not-an-email";
            form["lines"]![0]!["quantity"] = 0;
            form["lines"]![1]!["label"] = "x";
            form["extras"]!["east"]!["label"] = "";
            form["apiToken"] = "";
            form["notes"] = new string('n', 501);
            form["channels"] = new JsonArray("a", "b", "c", "d");
            form["link"] = "not a url";
            form["ratio"] = 100;
        });

        var errors = Validator(kind).Validate(Read(kind, json), typeof(LaunchForm));

        errors.Keys.Should().BeEquivalentTo(
            "title", "day", "recipient.email", "lines[0].quantity", "lines[1].label", "extras", "apiToken", "notes", "channels", "link", "ratio");
        errors["title"].Should().Contain(m => m.Contains("Report title", StringComparison.Ordinal), "a message names the field by its label");
        errors["day"].Should().ContainSingle().Which.Should().Contain("1").And.Contain("31");
        errors.Values.SelectMany(m => m).Should().OnlyContain(m => m.Length > 0);

        // An empty collection breaks [MinLength] as well.
        var empty = Validator(kind).Validate(Read(kind, Change(LaunchForm.ValidJson, f => f["channels"] = new JsonArray())), typeof(LaunchForm));
        empty.Keys.Should().Equal("channels");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-319")]
    public void ARuleThatQuotesTheValue_IsShownAsItsTemplate_NeverEchoingTheValue_OfASensitiveMemberOrAnother(string kind)
    {
        var secret = "bad-" + SecretScan.CanaryPassword;
        var payload = (QuotedSecret)LaunchMetadata.Serializer(kind).Deserialize(
            JsonSerializer.Serialize(new { token = secret, open = "bad-open-value" }), typeof(QuotedSecret))!;

        var errors = Validator(kind).Validate(payload, typeof(QuotedSecret));

        // Named as the form names a field without a label: by its JSON name.
        errors["token"].Should().Equal("The token field is refused by the quoting rule.");
        errors["open"].Should().Equal("The open field is refused by the quoting rule.");
        var messages = string.Join(" ", errors.Values.SelectMany(m => m));
        messages.Should().NotContain("bad-open-value", "a member that is not [Sensitive] is not echoed either");
        SecretScan.Find(messages).Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-319")]
    public void ARuleThatThrows_AndAMemberThatCannotBeRead_RefuseTheirFieldsWithFixedTexts(string kind)
    {
        var errors = Validator(kind).Validate(new Faulty("value"), typeof(Faulty));

        errors.Should().HaveCount(2);
        errors["ruled"].Should().Equal(LaunchPayloadValidator.AttributeFailed);
        errors["broken"].Should().Equal(LaunchPayloadValidator.Unreadable);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-319")]
    public void AValueNestedPastTheDepthLimit_IsRefusedAtItsPath_RatherThanAcceptedUnchecked(string kind)
    {
        var root = new ChainLink();
        var last = root;
        for (var i = 0; i < LaunchPayloadValidator.MaxDepth + 5; i++)
        {
            last.Next = new ChainLink();
            last = last.Next;
        }

        var errors = Validator(kind).Validate(root, typeof(ChainLink));

        var error = errors.Should().ContainSingle().Subject;
        error.Key.Should().Be(string.Join(".", Enumerable.Repeat("next", LaunchPayloadValidator.MaxDepth + 1)));
        error.Value.Should().Equal(LaunchPayloadValidator.TooDeep);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-319")]
    public void AGetterThatMakesANewObjectOnEveryRead_EndsAtTheDepthLimit_WithAnError(string kind)
    {
        var errors = Validator(kind).Validate(new EndlessLink(), typeof(EndlessLink));

        errors.Should().ContainSingle().Which.Value.Should().Equal(LaunchPayloadValidator.TooDeep);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-319")]
    public void AnObjectThatRefersToItself_IsCheckedOnce(string kind)
    {
        var self = new SelfLink { Count = 0 };
        self.Self = self;

        var errors = Validator(kind).Validate(self, typeof(SelfLink));

        errors.Keys.Should().Equal(["count"], "the object met again is the one being checked");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-319")]
    public void ADictionaryThatIsNotANonGenericIDictionary_IsRefusedAtItsPath_RatherThanSkipped(string kind)
    {
        var lines = new LineDictionary(new Dictionary<string, ReportLine> { ["east"] = new() { Label = "East", Quantity = 0 } });

        var errors = Validator(kind).Validate(new LineHolder(lines), typeof(LineHolder));

        var error = errors.Should().ContainSingle("a line breaks its rule, but no value of this dictionary can be read").Subject;
        (error.Key, error.Value.Single()).Should().Be(("lines", LaunchPayloadValidator.Unreadable));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "REQ-319")]
    public void AValueThatCannotBeRead_IsPlacedAtItsFieldsPath_StoppingBeforeADictionarysKey(string kind)
    {
        var validator = Validator(kind);

        PathOf(kind, validator, Change(LaunchForm.ValidJson, f => f["lines"]![1]!["quantity"] = "many")).Should().Be("lines[1].quantity");
        PathOf(kind, validator, Change(LaunchForm.ValidJson, f => f["recipient"] = 5)).Should().Be("recipient");
        PathOf(kind, validator, Change(LaunchForm.ValidJson, f => f["extras"]!["secret-key"] = new JsonObject { ["quantity"] = "x" }))
            .Should().Be("extras", "a dictionary's key is a value the request sent");
        PathOf(kind, validator, Change(LaunchForm.ValidJson, f => f["frequency"] = "often")).Should().Be("frequency");
        PathOf(kind, validator, "[]").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-319")]
    public void WithoutMetadata_OnlyReadingThePayloadChecksIt()
    {
        var validator = new LaunchPayloadValidator(null);
        var form = Read(LaunchMetadata.Reflection, Change(LaunchForm.ValidJson, f => f["title"] = ""));

        validator.Validate(form, typeof(LaunchForm)).Should().BeEmpty();
        validator.PathOf(new JsonException("x", "$.title", 1, 1), typeof(LaunchForm)).Should().BeEmpty();
    }

    private static LaunchPayloadValidator Validator(string kind) => new(LaunchMetadata.Options(kind));

    private static LaunchForm Read(string kind, string json) =>
        (LaunchForm)LaunchMetadata.Serializer(kind).Deserialize(json, typeof(LaunchForm))!;

    private static string PathOf(string kind, LaunchPayloadValidator validator, string json)
    {
        var read = () => LaunchMetadata.Serializer(kind).Deserialize(json, typeof(LaunchForm));
        var exception = read.Should().Throw<JsonException>().Which;
        return validator.PathOf(exception, typeof(LaunchForm));
    }

    private static string Change(string json, Action<JsonObject> change)
    {
        var form = JsonNode.Parse(json)!.AsObject();
        change(form);
        return form.ToJsonString();
    }
}
