using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Dashboard.Launches;
using Bellhop.Jobs;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Launches;

/// <summary>
/// The launch form's JSON schema of the conformance record <see cref="LaunchForm"/>, under reflection and under
/// source-generated metadata: each field with its label and rules, read from positional parameters and properties, enums,
/// dates, nullability, nesting and collections.
/// </summary>
public sealed class LaunchSchemaTests
{
    private const string _dashboardPath = "/jobs";

    public static TheoryData<string> Kinds => LaunchMetadata.Kinds;

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "TECH-95")]
    public void EachField_CarriesTheLabelAndRulesOfItsAnnotations_OnAPositionalParameterOrAProperty(string kind)
    {
        var schema = Schema(kind);
        var fields = schema["properties"]!;

        schema["$schema"]!.GetValue<string>().Should().Be(LaunchSchemas.Draft);
        Text(schema, "type").Should().Be("object");

        // On a positional parameter: [Display], [Required] and [StringLength]; [Range]; [Sensitive] and [DataType].
        Keywords(fields["title"]).Should().BeEquivalentTo(new Dictionary<string, object>
        {
            ["type"] = "string", ["title"] = "Report title", ["description"] = "Shown on the cover.", ["minLength"] = 3, ["maxLength"] = 80,
        });
        Number(fields["day"], "minimum").Should().Be(1);
        Number(fields["day"], "maximum").Should().Be(31);
        Keywords(fields["apiToken"]).Should().BeEquivalentTo(new Dictionary<string, object>
        {
            ["type"] = "string", ["writeOnly"] = true, ["format"] = "password", ["minLength"] = 1,
        });

        // On a property: [Display] and [DataType] with [MaxLength]; [Required] with [MinLength] and [MaxLength] of a
        // collection; [Url]; a [Range] of doubles; [DataType] Date and Time.
        Text(fields["notes"], "title").Should().Be("Notes");
        Text(fields["notes"], "description").Should().Be("Kept with the report.");
        Text(fields["notes"], "format").Should().Be("multiline");
        Number(fields["notes"], "maxLength").Should().Be(500);
        Number(fields["channels"], "minItems").Should().Be(1);
        Number(fields["channels"], "maxItems").Should().Be(3);
        Text(fields["channels"]!["items"], "type").Should().Be("string");
        Text(fields["link"], "format").Should().Be("uri");
        Number(fields["ratio"], "minimum").Should().Be(0.5);
        Number(fields["ratio"], "maximum").Should().Be(99.5);
        Text(fields["until"], "format").Should().Be("date");
        Text(fields["at"], "format").Should().Be("time");

        // Only [Required] members are required: a payload is read tolerantly, so any other may be left out.
        Strings(schema["required"]).Should().Equal("title", "apiToken", "channels");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "TECH-95")]
    public void AnEnumWrittenAsANumber_OffersEachValueWithItsName_AndOneWrittenAsText_ItsNames(string kind)
    {
        var fields = Schema(kind)["properties"]!;

        Text(fields["frequency"], "type").Should().Be("integer");
        fields["frequency"]!["oneOf"]!.AsArray().Select(c => (c!["const"]!.GetValue<decimal>(), c["title"]!.GetValue<string>()))
            .Should().Equal((0m, "Daily"), (1m, "Weekly"), (5m, "Monthly"));
        Strings(fields["format"]!["enum"]).Should().Equal("Pdf", "Csv");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "TECH-95")]
    public void Dates_KeepTheirOffsetOrHaveNone_AndOnlyNullableFieldsTakeNull(string kind)
    {
        var fields = Schema(kind)["properties"]!;

        Text(fields["sendAt"], "format").Should().Be("date-time");
        Types(fields["sendAt"]).Should().Equal("string");
        Text(fields["cutOff"], "format").Should().Be("local-date-time");
        Text(fields["notBefore"], "format").Should().Be("date-time");
        Types(fields["notBefore"]).Should().Contain("null");
        Types(fields["copies"]).Should().Contain(["integer", "null"]);
        Types(fields["notes"]).Should().Contain("null");
        Types(fields["title"]).Should().NotContain("null");
        Types(fields["recipient"]).Should().NotContain("null");
        Types(fields["recipient"]!["properties"]!["name"]).Should().Contain("null");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "TECH-95")]
    public void ANestedRecord_ACollectionOfRecords_AndADictionary_DescribeTheirOwnFieldsAndRules(string kind)
    {
        var schema = Schema(kind);
        var fields = schema["properties"]!;

        var recipient = fields["recipient"]!;
        Text(recipient, "type").Should().Be("object");
        Strings(recipient["required"]).Should().Equal("email");
        Keywords(recipient["properties"]!["email"]).Should().BeEquivalentTo(new Dictionary<string, object>
        {
            ["type"] = "string", ["title"] = "Recipient email", ["format"] = "email", ["minLength"] = 1,
        });
        Number(recipient["properties"]!["name"], "maxLength").Should().Be(40);

        var line = fields["lines"]!["items"]!;
        Text(fields["lines"], "type").Should().Be("array");
        Strings(line["required"]).Should().Equal("label");
        Number(line["properties"]!["label"], "minLength").Should().Be(2);
        Number(line["properties"]!["label"], "maxLength").Should().Be(20);
        Number(line["properties"]!["quantity"], "minimum").Should().Be(1);
        Number(line["properties"]!["quantity"], "maximum").Should().Be(100);

        // A type met again refers to where it was first described, by a JSON pointer from the root.
        var extra = fields["extras"]!["additionalProperties"]!;
        Text(fields["extras"], "type").Should().Be("object");
        Text(extra, "$ref").Should().Be("#/properties/lines/items");
    }

    [Fact]
    [Trait("Req", "TECH-95")]
    public void AJobTypeTheMetadataDoesNotDescribe_HasNoSchema_LoggedAtDebug_AndAnotherKeepsTheOneMadeFirst()
    {
        var registry = new JobRegistry();
        var described = registry.Register(typeof(LaunchForm), typeof(NoopHandler<LaunchForm>));
        var left = registry.Register(typeof(SendWelcomeEmail), typeof(NoopHandler<SendWelcomeEmail>));
        var logs = new CapturingLoggerProvider();
        var schemas = new LaunchSchemas(LaunchMetadata.Options(LaunchMetadata.SourceGenerated), _dashboardPath, logs.CreateLogger("test"));

        schemas.For(left).Should().BeNull("the context leaves the type out");
        var first = schemas.For(described);

        first.Should().NotBeNull();
        schemas.For(described).Should().BeSameAs(first, "a schema is made once per job type");
        var logged = logs.Entries.Should().ContainSingle().Subject;
        logged.EventId.Should().Be(new EventId(3019, "DashboardLaunchSchemaUnavailable"));
        logged.Level.Should().Be(LogLevel.Debug);
        logged.Value("JobName").Should().Be(left.Name);
        new LaunchSchemas(null, _dashboardPath, logs.CreateLogger("test")).For(described).Should().BeNull("without metadata there is no schema");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    [Trait("Req", "TECH-95")]
    public void ASensitiveMembersDefault_IsLeftOutOfTheSchema_WhileAnotherMembersDefaultIsShown(string kind)
    {
        var schema = LaunchSchemas.Describe(LaunchMetadata.Options(kind), typeof(DefaultedSecret)).ToJsonString();
        var fields = JsonNode.Parse(schema)!["properties"]!;

        Text(fields["open"], "default").Should().Be("shown", "the exporter writes a constructor parameter's default");
        fields["token"]!.AsObject().ContainsKey("default").Should().BeFalse("a viewer could read a [Sensitive] default from the schema");
        fields["token"]!["writeOnly"]!.GetValue<bool>().Should().BeTrue();
        SecretScan.Find(schema).Should().BeEmpty();
    }

    private static JsonObject Schema(string kind)
    {
        var schema = LaunchSchemas.Describe(LaunchMetadata.Options(kind), typeof(LaunchForm)).AsObject();

        // Written and read back, as the endpoint sends it.
        return JsonNode.Parse(schema.ToJsonString())!.AsObject();
    }

    private static string? Text(JsonNode? node, string keyword) => node?[keyword] is JsonValue value ? value.GetValue<string>() : null;

    private static double Number(JsonNode? node, string keyword) => node![keyword]!.GetValue<double>();

    private static List<string> Strings(JsonNode? node) => [.. node!.AsArray().Select(n => n!.GetValue<string>())];

    private static List<string> Types(JsonNode? node) => node!["type"] switch
    {
        JsonArray types => Strings(types),
        JsonValue type => [type.GetValue<string>()],
        _ => [],
    };

    private static Dictionary<string, object> Keywords(JsonNode? node) =>
        node!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValueKind() switch
        {
            JsonValueKind.String => (object)p.Value!.GetValue<string>(),
            JsonValueKind.Number => p.Value!.GetValue<int>(),
            JsonValueKind.True or JsonValueKind.False => p.Value!.GetValue<bool>(),
            _ => p.Value!.ToJsonString(),
        });
}
