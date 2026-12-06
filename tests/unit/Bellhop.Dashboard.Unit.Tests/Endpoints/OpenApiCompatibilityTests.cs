using System.Text.Json.Nodes;
using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The release gate's comparison of the JSON API: the build's OpenAPI document keeps every path, operation, parameter,
/// response and field of the release baseline's, changed only by widening; deliberately breaking changes made to the
/// build's document are each reported by name, and the rule is checked on small literal documents.
/// </summary>
public sealed class OpenApiCompatibilityTests
{
    private const string _documentPath = "src/Bellhop.Dashboard/openapi.json";

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    public void TheBuildsDocument_AgainstTheBaselines_OnlyAddsOrWidens()
    {
        var baseline = SameMajorBaseline();
        var before = JsonNode.Parse(baseline.ReadFile(_documentPath))!;

        var violations = OpenApiCompatibility.Violations(before, BuildDocument());

        before["paths"]!.AsObject().Should().ContainKeys(["/access", "/jobs", "/jobs/{id}", "/launch"], "the baseline's document is the dashboard's API");
        violations.Should().BeEmpty(
            "within a major version the build only adds to or widens the JSON API of {0} ({1})", baseline.Reference, baseline.Version);
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    [InlineData("a removed response field", "removes property Access.principal (response)")]
    [InlineData("a removed field of a schema reached through a list", "removes property JobSummary.queue (response)")]
    [InlineData("a removed operation", "removes operation GET /launch")]
    [InlineData("a removed path", "removes path /throttles")]
    [InlineData("a new required request property", "requires the new property ScheduleEdit.reason (request)")]
    [InlineData("a removed parameter", "removes parameter query name of GET /jobs")]
    [InlineData("an optional parameter made required", "makes parameter query limit of GET /jobs required")]
    [InlineData("a lowered parameter maximum", "lowers maximum of parameter query limit of GET /jobs from 100 to 50 (request)")]
    [InlineData("a removed response status", "removes response 404 of GET /jobs/{id}")]
    [InlineData("a response field made nullable", "makes Access.authenticated nullable (response)")]
    [InlineData("a response field made optional", "makes property Access.readOnly optional (response)")]
    [InlineData("a removed response enum value", "removes value \"operate\" from Access.permission (response)")]
    [InlineData("a request field that stops taking null", "stops accepting null for ScheduleEdit.timeZone (request)")]
    [InlineData("a removed request field", "removes property ScheduleEdit.timeZone from a schema that refuses unknown properties (request)")]
    [InlineData("a removed field of an event stream's payload", "removes property JobStreamDetail.cancellationRequested (response)")]
    [InlineData("a removed event stream payload", "removes schema JobLogUpdate")]
    public void ABreakingChange_ToTheBuildsDocument_IsReported(string what, string expected)
    {
        var build = BuildDocument();
        var changed = BuildDocument();

        Break(changed, what);

        OpenApiCompatibility.Violations(build, changed).Should().ContainSingle(what).Which.Should().Be(expected);
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    public void ARemovedEnumValue_SharedByResponsesAndAParameter_IsReportedForBoth()
    {
        var build = BuildDocument();
        var changed = BuildDocument();
        var states = Schema(changed, "JobState")["enum"]!.AsArray();
        states.Remove(states.Single(s => (string?)s == "unroutable"));

        OpenApiCompatibility.Violations(build, changed).Should().BeEquivalentTo(
            "removes value \"unroutable\" from JobState (response)", "removes value \"unroutable\" from JobState (request)");
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    [InlineData("a new info.version")]
    [InlineData("every description, summary, example and operation id rewritten")]
    [InlineData("a new path")]
    [InlineData("a new operation")]
    [InlineData("a new optional parameter")]
    [InlineData("a new response status")]
    [InlineData("a new response field")]
    [InlineData("a new response enum value")]
    [InlineData("a new schema")]
    [InlineData("a request field made optional")]
    [InlineData("a raised parameter maximum")]
    [InlineData("a response field no longer nullable")]
    public void ACompatibleChange_ToTheBuildsDocument_IsNotReported(string what)
    {
        var build = BuildDocument();
        var changed = BuildDocument();

        Widen(changed, what);

        OpenApiCompatibility.Violations(build, changed).Should().BeEmpty(what);
        changed.ToJsonString().Should().NotBe(build.ToJsonString(), "the fixture changed the document");
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    // Responses: the build may send only what the baseline could, and enums may grow.
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}}}""", """{"type":"object","properties":{}}""", "removes property Out.a (response)")]
    [InlineData("""{"type":"object","required":["a"],"properties":{"a":{"type":"string"}}}""", """{"type":"object","properties":{"a":{"type":"string"}}}""", "makes property Out.a optional (response)")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}}}""", """{"type":"object","properties":{"a":{"type":["string","null"]}}}""", "makes Out.a nullable (response)")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"object"}}}""", """{"type":"object","properties":{"a":{"anyOf":[{"type":"object"},{"type":"null"}]}}}""", "makes Out.a nullable (response)")]
    [InlineData("""{"type":"string"}""", """{"type":"integer"}""", "changes the type of Out from string to integer (response)")]
    [InlineData("""{"type":"integer"}""", """{"type":"number"}""", "changes the type of Out from integer to number (response)")]
    [InlineData("""{"type":"integer"}""", """{}""", "changes the type of Out from integer to any (response)")]
    [InlineData("""{"type":"string","enum":["a","b"]}""", """{"type":"string","enum":["a"]}""", "removes value \"b\" from Out (response)")]
    [InlineData("""{"type":"string","format":"date-time"}""", """{"type":"string","format":"date"}""", "changes the format of Out from date-time to date (response)")]
    [InlineData("""{"type":"string","format":"date-time"}""", """{"type":"string"}""", "changes the format of Out from date-time to none (response)")]
    [InlineData("""{"type":"array","items":{"type":"object","properties":{"a":{"type":"string"}}}}""", """{"type":"array","items":{"type":"object"}}""", "removes property Out[].a (response)")]
    [InlineData("""{"type":"object","additionalProperties":{"type":"string"}}""", """{"type":"object","additionalProperties":{"type":"integer"}}""", "changes the type of Out{} from string to integer (response)")]
    [InlineData("""{"anyOf":[{"enum":["a"]},{"pattern":"^[0-9]+$"}]}""", """{"anyOf":[{"enum":["a"]},{"pattern":"^[0-9]+$"},{"type":"integer"}]}""", "changes the anyOf of Out from 2 to 3 members (response)")]
    [InlineData("""{"anyOf":[{"type":"object","properties":{"a":{"type":"string"}}},{"type":"string"}]}""", """{"anyOf":[{"type":"object"},{"type":"string"}]}""", "removes property Out anyOf[0].a (response)")]
    [InlineData("""{"allOf":[{"type":"object","properties":{"a":{"type":"string"}}}]}""", """{"allOf":[{"type":"object","properties":{"a":{"type":"string"}}},{"required":["a"]}]}""", "changes the allOf of Out from 1 to 2 members (response)")]
    [InlineData("""{"not":{"$ref":"#/components/schemas/In"}}""", """{"not":{"$ref":"#/components/schemas/In"}}""", "cannot compare not of Out, which holds a $ref (response)")]
    [InlineData("""{"type":"string"}""", """{"type":"string","const":"a","not":{"const":"b"}}""", "changes not of Out (response)")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}}}""", """{"type":"object","properties":{"a":{"type":"string"},"b":{"type":"integer"}},"required":["a","b"]}""", null)]
    [InlineData("""{"type":"string","enum":["a"]}""", """{"type":"string","enum":["a","b"]}""", null)]
    [InlineData("""{"type":["string","null"]}""", """{"type":"string"}""", null)]
    [InlineData("""{"type":"number"}""", """{"type":"integer"}""", null)]
    [InlineData("""{"type":"string","maxLength":10,"pattern":"^a"}""", """{"type":"string","maxLength":20,"pattern":"^b","format":"uuid"}""", null)]
    [InlineData("""{"type":"string","description":"old","example":"x"}""", """{"type":"string","description":"new","title":"T","default":"y"}""", null)]
    [InlineData("""{"type":"object","properties":{"a":{"anyOf":[{"type":"object"},{"type":"null"}]}}}""", """{"type":"object","properties":{"a":{"anyOf":[{"type":"object","description":"new"},{"type":"null"}]}}}""", null)]
    public void TheRule_ForAResponseSchema(string before, string after, string? expected)
    {
        var violations = OpenApiCompatibility.Violations(Document(response: before), Document(response: after));

        if (expected is null)
        {
            violations.Should().BeEmpty();
        }
        else
        {
            violations.Should().ContainSingle().Which.Should().Be(expected);
        }
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    // Requests: the build must accept everything the baseline did.
    [InlineData("""{"type":"object","properties":{}}""", """{"type":"object","required":["b"],"properties":{"b":{"type":"string"}}}""", "requires the new property In.b (request)")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}}}""", """{"type":"object","required":["a"],"properties":{"a":{"type":"string"}}}""", "makes property In.a required (request)")]
    [InlineData("""{"type":"object","additionalProperties":false,"properties":{"a":{"type":"string"}}}""", """{"type":"object","additionalProperties":false,"properties":{}}""", "removes property In.a from a schema that refuses unknown properties (request)")]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}}}""", """{"type":"object","additionalProperties":false,"properties":{"a":{"type":"string"}}}""", "makes In refuse properties it does not declare (request)")]
    [InlineData("""{"type":"string","enum":["a","b"]}""", """{"type":"string","enum":["a"]}""", "removes value \"b\" from In (request)")]
    [InlineData("""{"type":"string"}""", """{"type":"string","enum":["a"]}""", "restricts In to the values \"a\" (request)")]
    [InlineData("""{"type":["string","null"]}""", """{"type":"string"}""", "stops accepting null for In (request)")]
    [InlineData("""{"type":"number"}""", """{"type":"integer"}""", "changes the type of In from number to integer (request)")]
    [InlineData("""{"type":"string","maxLength":10}""", """{"type":"string","maxLength":5}""", "lowers maxLength of In from 10 to 5 (request)")]
    [InlineData("""{"type":"string"}""", """{"type":"string","maxLength":5}""", "adds maxLength 5 to In (request)")]
    [InlineData("""{"type":"integer","minimum":1}""", """{"type":"integer","minimum":2}""", "raises minimum of In from 1 to 2 (request)")]
    [InlineData("""{"type":"string","pattern":"^a"}""", """{"type":"string","pattern":"^b"}""", "changes the pattern of In (request)")]
    [InlineData("""{"type":"string"}""", """{"type":"string","pattern":"^b"}""", "adds a pattern to In (request)")]
    [InlineData("""{"type":"string"}""", """{"type":"string","format":"date"}""", "adds format date to In (request)")]
    [InlineData("""{"type":"array","items":{"type":"string"}}""", """{"type":"array","items":{"type":"string","maxLength":3}}""", "adds maxLength 3 to In[] (request)")]
    [InlineData("""{"type":"string","enum":["a"]}""", """{"type":"string","enum":["a","b"]}""", null)]
    [InlineData("""{"type":"object","required":["a"],"properties":{"a":{"type":"string"}}}""", """{"type":"object","properties":{"a":{"type":"string"},"b":{"type":"string"}}}""", null)]
    [InlineData("""{"type":"object","properties":{"a":{"type":"string"}}}""", """{"type":"object","properties":{}}""", null)]
    [InlineData("""{"type":"string","maxLength":5,"minLength":2}""", """{"type":"string","maxLength":10,"minLength":1}""", null)]
    [InlineData("""{"type":"string","maxLength":5,"format":"date","pattern":"^a"}""", """{"type":"string"}""", null)]
    [InlineData("""{"type":"string"}""", """{"type":["string","null"]}""", null)]
    [InlineData("""{"type":"integer"}""", """{"type":"number"}""", null)]
    public void TheRule_ForARequestSchema(string before, string after, string? expected)
    {
        var violations = OpenApiCompatibility.Violations(Document(request: before), Document(request: after));

        if (expected is null)
        {
            violations.Should().BeEmpty();
        }
        else
        {
            violations.Should().ContainSingle().Which.Should().Be(expected);
        }
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    [InlineData("the path removed", "removes path /things")]
    [InlineData("the operation removed", "removes operation POST /things")]
    [InlineData("the parameter removed", "removes parameter query page of POST /things")]
    [InlineData("the parameter renamed", "removes parameter query page of POST /things")]
    [InlineData("the parameter made required", "makes parameter query page of POST /things required")]
    [InlineData("a required parameter added", "adds required parameter header X-Trace to POST /things")]
    [InlineData("the request body removed", "removes the request body of POST /things")]
    [InlineData("the request body made required", "makes the request body of POST /things required")]
    [InlineData("the request media type removed", "stops accepting application/json request bodies on POST /things")]
    [InlineData("the response status removed", "removes response 200 of POST /things")]
    [InlineData("the response media type removed", "removes application/json from response 200 of POST /things")]
    [InlineData("a required request body added to a GET", "adds a required request body to GET /others")]
    public void TheRule_ForOperations(string change, string expected)
    {
        var before = Document();
        var after = Document();

        ChangeOperation(after, change);

        OpenApiCompatibility.Violations(before, after).Should().ContainSingle(change).Which.Should().Be(expected);
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    [InlineData("an optional parameter added")]
    [InlineData("a response status added")]
    [InlineData("an operation added")]
    [InlineData("a path added")]
    [InlineData("a request media type added")]
    public void TheRule_ForOperations_AcceptsAdditions(string change)
    {
        var before = Document();
        var after = Document();

        ChangeOperation(after, change);

        OpenApiCompatibility.Violations(before, after).Should().BeEmpty(change);
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    [InlineData("allOf")]
    public void AChangeInsideAReferencedMember_OfAnyOfOneOfOrAllOf_IsReported(string keyword)
    {
        var response = """{"members":[{"$ref":"#/components/schemas/Part"},{"type":"object","properties":{"z":{"type":"integer"}}}]}"""
            .Replace("members", keyword, StringComparison.Ordinal);

        var violations = OpenApiCompatibility.Violations(
            Document(response: response, extra: """{"Part":{"type":"object","properties":{"x":{"type":"string"},"y":{"type":"string"}}}}"""),
            Document(response: response, extra: """{"Part":{"type":"object","properties":{"y":{"type":"string"}}}}"""));

        violations.Should().Equal("removes property Part.x (response)");
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    [InlineData("""{"Event":{"type":"object","properties":{"x":{"type":"string"}}}}""", """{"Event":{"type":"object","properties":{}}}""", "removes property Event.x (response)")]
    [InlineData("""{"Event":{"type":"object","properties":{"x":{"type":"string"}}}}""", """{}""", "removes schema Event")]
    [InlineData("""{"Event":{"type":"object","properties":{"x":{"type":"string"}}}}""", """{"Event":{"type":"object","properties":{"x":{"type":"string"},"y":{"type":"string"}}}}""", null)]
    public void ASchemaNoOperationReaches_IsComparedByName_AsAResponse(string before, string after, string? expected)
    {
        var violations = OpenApiCompatibility.Violations(Document(extra: before), Document(extra: after));

        if (expected is null)
        {
            violations.Should().BeEmpty();
        }
        else
        {
            violations.Should().Equal(expected);
        }
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    public void ARenamedComponent_IsTheSameSchema()
    {
        var before = Document(response: """{"type":"object","properties":{"a":{"type":"string"}}}""");
        var after = before.DeepClone();
        var schemas = after["components"]!["schemas"]!.AsObject();
        schemas["Renamed"] = schemas["Out"]!.DeepClone();
        schemas.Remove("Out");
        after["paths"]!["/things"]!["post"]!["responses"]!["200"]!["content"]!["application/json"]!["schema"] =
            new JsonObject { ["$ref"] = "#/components/schemas/Renamed" };

        OpenApiCompatibility.Violations(before, after).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    public void ARecursiveSchema_IsComparedOnce_AndItsChangesFound()
    {
        const string Tree = """{"type":"object","properties":{"name":{"type":"string"},"children":{"type":"array","items":{"$ref":"#/components/schemas/Out"}}}}""";

        var violations = OpenApiCompatibility.Violations(
            Document(response: Tree),
            Document(response: Tree.Replace("\"name\":{\"type\":\"string\"},", "", StringComparison.Ordinal)));

        violations.Should().Equal("removes property Out.name (response)");
    }

    [Fact]
    [Trait("Req", "NFR-20")]
    [Trait("Req", "TECH-92")]
    public void AReferenceToNothing_OrADocumentThatIsNotJson_IsRefused()
    {
        var broken = Document(response: """{"$ref":"#/components/schemas/Missing"}""");

        FluentActions.Invoking(() => OpenApiCompatibility.Violations(broken, broken)).Should().Throw<InvalidDataException>().WithMessage("*#/components/schemas/Missing*");
        FluentActions.Invoking(() => OpenApiCompatibility.Violations("{", "{}")).Should().Throw<InvalidDataException>().WithMessage("*baseline*not JSON*");
    }

    private static ReleaseBaseline SameMajorBaseline()
    {
        var baseline = ReleaseBaseline.Current;
        if (!baseline.SameMajor)
        {
            Assert.Skip(
                $"This build ({baseline.BuildVersion}) is a new major version after the baseline {baseline.Version}: breaking JSON API changes are allowed, " +
                "and the major's breaking-change list in docs/upgrading/ is required instead.");
        }

        return baseline;
    }

    private static JsonNode BuildDocument() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(ReleaseBaseline.RepositoryRoot, _documentPath)))!;

    private static JsonObject Schema(JsonNode document, string name) => document["components"]!["schemas"]![name]!.AsObject();

    private static JsonArray Parameters(JsonNode document, string path, string method) => document["paths"]![path]![method]!["parameters"]!.AsArray();

    private static JsonObject Parameter(JsonNode document, string path, string method, string name) =>
        Parameters(document, path, method).Single(p => (string?)p!["name"] == name)!.AsObject();

    private static void Break(JsonNode document, string what)
    {
        switch (what)
        {
            case "a removed response field":
                RemoveProperty(Schema(document, "Access"), "principal");
                break;
            case "a removed field of a schema reached through a list":
                RemoveProperty(Schema(document, "JobSummary"), "queue");
                break;
            case "a removed operation":
                document["paths"]!["/launch"]!.AsObject().Remove("get");
                break;
            case "a removed path":
                document["paths"]!.AsObject().Remove("/throttles");
                break;
            case "a new required request property":
                Schema(document, "ScheduleEdit")["properties"]!.AsObject()["reason"] = new JsonObject { ["type"] = "string" };
                Schema(document, "ScheduleEdit")["required"]!.AsArray().Add("reason");
                break;
            case "a removed parameter":
                var parameters = Parameters(document, "/jobs", "get");
                parameters.Remove(parameters.Single(p => (string?)p!["name"] == "name"));
                break;
            case "an optional parameter made required":
                Parameter(document, "/jobs", "get", "limit")["required"] = true;
                break;
            case "a lowered parameter maximum":
                Parameter(document, "/jobs", "get", "limit")["schema"]!["maximum"] = 50;
                break;
            case "a removed response status":
                document["paths"]!["/jobs/{id}"]!["get"]!["responses"]!.AsObject().Remove("404");
                break;
            case "a response field made nullable":
                Schema(document, "Access")["properties"]!["authenticated"]!["type"] = new JsonArray("boolean", "null");
                break;
            case "a response field made optional":
                var required = Schema(document, "Access")["required"]!.AsArray();
                required.Remove(required.Single(r => (string?)r == "readOnly"));
                break;
            case "a removed response enum value":
                Schema(document, "Access")["properties"]!["permission"]!["enum"] = new JsonArray("view");
                break;
            case "a request field that stops taking null":
                Schema(document, "ScheduleEdit")["properties"]!["timeZone"]!["type"] = "string";
                break;
            case "a removed request field":
                RemoveProperty(Schema(document, "ScheduleEdit"), "timeZone");
                break;
            case "a removed field of an event stream's payload":
                RemoveProperty(Schema(document, "JobStreamDetail"), "cancellationRequested");
                break;
            case "a removed event stream payload":
                document["components"]!["schemas"]!.AsObject().Remove("JobLogUpdate");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(what), what, "No such breaking change.");
        }
    }

    private static void Widen(JsonNode document, string what)
    {
        switch (what)
        {
            case "a new info.version":
                document["info"]!["version"] = "9.9.9";
                break;
            case "every description, summary, example and operation id rewritten":
                Rewrite(document);
                break;
            case "a new path":
                document["paths"]!["/brand-new"] = document["paths"]!["/access"]!.DeepClone();
                break;
            case "a new operation":
                document["paths"]!["/access"]!["post"] = document["paths"]!["/recurring/pause"]!["post"]!.DeepClone();
                break;
            case "a new optional parameter":
                Parameters(document, "/jobs", "get").Add(new JsonObject { ["name"] = "colour", ["in"] = "query", ["required"] = false, ["schema"] = new JsonObject { ["type"] = "string" } });
                break;
            case "a new response status":
                document["paths"]!["/access"]!["get"]!["responses"]!["418"] = new JsonObject { ["description"] = "A teapot." };
                break;
            case "a new response field":
                Schema(document, "Access")["properties"]!["colour"] = new JsonObject { ["type"] = "string" };
                Schema(document, "Access")["required"]!.AsArray().Add("colour");
                break;
            case "a new response enum value":
                Schema(document, "Access")["properties"]!["permission"]!["enum"]!.AsArray().Add("admin");
                break;
            case "a new schema":
                document["components"]!["schemas"]!["Unused"] = new JsonObject { ["type"] = "string" };
                break;
            case "a request field made optional":
                var required = Schema(document, "ScheduleEdit")["required"]!.AsArray();
                required.Remove(required.Single(r => (string?)r == "timeMode"));
                break;
            case "a raised parameter maximum":
                Parameter(document, "/jobs", "get", "limit")["schema"]!["maximum"] = 500;
                break;
            case "a response field no longer nullable":
                Schema(document, "Access")["properties"]!["principal"]!["type"] = "string";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(what), what, "No such compatible change.");
        }
    }

    private static void RemoveProperty(JsonObject schema, string name)
    {
        schema["properties"]!.AsObject().Remove(name);
        if (schema["required"] is JsonArray required && required.FirstOrDefault(r => (string?)r == name) is { } entry)
        {
            required.Remove(entry);
        }
    }

    // Every descriptive keyword's text changed, never a property that happens to share its name.
    private static void Rewrite(JsonNode? node, bool keywords = true)
    {
        switch (node)
        {
            case JsonObject members:
                foreach (var (name, member) in members.ToList())
                {
                    if (keywords && name is "description" or "summary" or "operationId" && member is JsonValue)
                    {
                        members[name] = "rewritten " + (string?)member;
                    }
                    else if (keywords && name is "example" or "examples")
                    {
                        members.Remove(name);
                    }
                    else
                    {
                        Rewrite(member, keywords: name != "properties" || !keywords);
                    }
                }

                break;
            case JsonArray items:
                foreach (var item in items)
                {
                    Rewrite(item);
                }

                break;
        }
    }

    // A document of one operation, POST /things, taking In as its body and a query parameter page, and answering Out; and
    // GET /others. The extra schemas are reached by no operation.
    private static JsonNode Document(string response = """{"type":"string"}""", string request = """{"type":"string"}""", string extra = "{}") =>
        new JsonObject
        {
            ["openapi"] = "3.1.0",
            ["info"] = new JsonObject { ["title"] = "Things", ["version"] = "1.0.0" },
            ["paths"] = new JsonObject
            {
                ["/things"] = new JsonObject
                {
                    ["post"] = new JsonObject
                    {
                        ["parameters"] = new JsonArray(new JsonObject { ["name"] = "page", ["in"] = "query", ["required"] = false, ["schema"] = new JsonObject { ["type"] = "integer" } }),
                        ["requestBody"] = new JsonObject
                        {
                            ["required"] = false,
                            ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = new JsonObject { ["$ref"] = "#/components/schemas/In" } } },
                        },
                        ["responses"] = new JsonObject
                        {
                            ["200"] = new JsonObject
                            {
                                ["description"] = "The thing.",
                                ["content"] = new JsonObject { ["application/json"] = new JsonObject { ["schema"] = new JsonObject { ["$ref"] = "#/components/schemas/Out" } } },
                            },
                        },
                    },
                },
                ["/others"] = new JsonObject
                {
                    ["get"] = new JsonObject { ["responses"] = new JsonObject { ["204"] = new JsonObject { ["description"] = "Nothing." } } },
                },
            },
            ["components"] = new JsonObject
            {
                ["schemas"] = Schemas(response, request, extra),
            },
        };

    private static JsonObject Schemas(string response, string request, string extra)
    {
        var schemas = new JsonObject { ["Out"] = JsonNode.Parse(response), ["In"] = JsonNode.Parse(request) };
        foreach (var (name, schema) in JsonNode.Parse(extra)!.AsObject())
        {
            schemas[name] = schema!.DeepClone();
        }

        return schemas;
    }

    private static void ChangeOperation(JsonNode document, string change)
    {
        var post = document["paths"]!["/things"]!["post"]!.AsObject();
        var parameters = post["parameters"]!.AsArray();
        switch (change)
        {
            case "the path removed":
                document["paths"]!.AsObject().Remove("/things");
                break;
            case "the operation removed":
                document["paths"]!["/things"]!.AsObject().Remove("post");
                break;
            case "the parameter removed":
                parameters.Clear();
                break;
            case "the parameter renamed":
                parameters[0]!["name"] = "pageNumber";
                break;
            case "the parameter made required":
                parameters[0]!["required"] = true;
                break;
            case "a required parameter added":
                parameters.Add(new JsonObject { ["name"] = "X-Trace", ["in"] = "header", ["required"] = true, ["schema"] = new JsonObject { ["type"] = "string" } });
                break;
            case "the request body removed":
                post.Remove("requestBody");
                break;
            case "the request body made required":
                post["requestBody"]!["required"] = true;
                break;
            case "the request media type removed":
                post["requestBody"]!["content"] = new JsonObject { ["application/xml"] = new JsonObject() };
                break;
            case "the response status removed":
                post["responses"]!["201"] = post["responses"]!["200"]!.DeepClone();
                post["responses"]!.AsObject().Remove("200");
                break;
            case "the response media type removed":
                post["responses"]!["200"]!["content"] = new JsonObject { ["text/plain"] = new JsonObject() };
                break;
            case "a required request body added to a GET":
                document["paths"]!["/others"]!["get"]!["requestBody"] = new JsonObject { ["required"] = true, ["content"] = new JsonObject() };
                break;
            case "an optional parameter added":
                parameters.Add(new JsonObject { ["name"] = "size", ["in"] = "query", ["schema"] = new JsonObject { ["type"] = "integer" } });
                break;
            case "a response status added":
                post["responses"]!["404"] = new JsonObject { ["description"] = "No thing." };
                break;
            case "an operation added":
                document["paths"]!["/things"]!["get"] = document["paths"]!["/others"]!["get"]!.DeepClone();
                break;
            case "a path added":
                document["paths"]!["/more"] = document["paths"]!["/others"]!.DeepClone();
                break;
            case "a request media type added":
                post["requestBody"]!["content"]!["application/xml"] = new JsonObject();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change), change, "No such change.");
        }
    }
}
