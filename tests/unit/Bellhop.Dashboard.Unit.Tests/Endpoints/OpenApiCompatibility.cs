using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The JSON API's comparison in the release gate: whether the build's OpenAPI document (src/Bellhop.Dashboard/openapi.json)
/// is compatible with the release baseline's, so a client written against the baseline keeps working against the build.
/// <see cref="Violations(JsonNode, JsonNode)"/> gives one readable line per breaking change, naming the path, operation,
/// parameter, response, schema or property; it is empty when the build only adds or widens.
/// </summary>
/// <remarks>
/// <para>Operations. Within a major version:</para>
/// <list type="bullet">
/// <item>every path of the baseline stays, matched by its template as written, with each of its operations (methods);</item>
/// <item>every parameter of an operation stays, keyed by where it goes and its name, the path item's and the operation's
/// own: a renamed parameter is a removed one. An optional parameter may not become required, and an operation may not
/// gain a required parameter. A parameter's schema is compared as a request's;</item>
/// <item>a request body may not go, become required, or be added as a required one, and each media type it accepted stays
/// accepted, its schema compared as a request's;</item>
/// <item>every response status of an operation stays, with each of its media types, its schema compared as a response's.</item>
/// </list>
/// <para>
/// Schemas are compared through their <c>$ref</c>s into components (schemas, responses, parameters, request bodies), so a
/// renamed component is the same schema. A violation names the baseline's component and the path to the property within it
/// (<c>Access.principal</c>, <c>X[]</c> for an array's items, <c>X{}</c> for a map's values, <c>X anyOf[1]</c> for a
/// member of an anyOf, oneOf or allOf) and says whether it was read as a response or a request. A schema of the baseline's
/// components that no operation reaches, such as the payloads of the Server-Sent Events streams, which only descriptions
/// name, is compared by its name as a response's, and may not be removed.
/// </para>
/// <para>In a response, which the client reads, the build may send only what the baseline could:</para>
/// <list type="bullet">
/// <item>every property stays, and a required one stays required;</item>
/// <item>a value may not gain a JSON type: a property may not become nullable, nor an integer a number;</item>
/// <item>an enum may not lose a value. It may gain one: a client must take a value it does not know of an enum it reads as
/// such, since the enums grow with the product (job states, permissions). This is the one widening a response may make;</item>
/// <item>a format may not change or go. Lengths, ranges and patterns describe what is sent and are not compared.</item>
/// </list>
/// <para>In a request, which the client writes, the build must accept everything the baseline did:</para>
/// <list type="bullet">
/// <item>no property may become required, and no required one be added; a property may go only from a schema that takes
/// properties it does not declare, and a schema that took them may not start refusing them (additionalProperties false);</item>
/// <item>a value may not lose a JSON type (an integer is a number): a property may not stop taking null;</item>
/// <item>an enum may not lose a value, and a value without one may not gain one;</item>
/// <item>a format or a pattern may not be added or changed; a lower bound (minLength, minItems, minProperties, minimum,
/// exclusiveMinimum) may not be added or rise, an upper bound (the max ones) may not be added or fall.</item>
/// </list>
/// <para>
/// An anyOf or oneOf of a schema and the null type is that schema made nullable. The members of any other anyOf, oneOf or
/// allOf are compared one by one, in order, and their number may not change. Any keyword not named here must stay as it is,
/// and one that holds a <c>$ref</c> is reported as one the comparison cannot follow, so the rule is extended before it is used. Added paths, operations, optional parameters, response statuses, media types,
/// properties and schemas are compatible. Not compared: info (its version is set when the document is served), servers,
/// security (dashboard auth behaviour has its own contract), tags, response headers and links, and the descriptive keywords
/// description, summary, title, example, examples, deprecated, default, operationId and $comment.
/// </para>
/// </remarks>
internal sealed class OpenApiCompatibility
{
    private static readonly string[] _methods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    private static readonly string[] _lowerBounds = ["minLength", "minItems", "minProperties", "minimum", "exclusiveMinimum"];

    private static readonly string[] _upperBounds = ["maxLength", "maxItems", "maxProperties", "maximum", "exclusiveMaximum"];

    private static readonly HashSet<string> _descriptive = new(StringComparer.Ordinal)
    {
        "description", "summary", "title", "example", "examples", "deprecated", "default", "operationId", "$comment",
    };

    // The keywords the comparison reads itself; any other must stay as it is.
    private static readonly HashSet<string> _comparedKeywords = new(StringComparer.Ordinal)
    {
        "$ref", "type", "enum", "const", "format", "pattern", "properties", "required", "additionalProperties", "items", "anyOf", "oneOf", "allOf",
        "minLength", "minItems", "minProperties", "minimum", "exclusiveMinimum", "maxLength", "maxItems", "maxProperties", "maximum", "exclusiveMaximum",
    };

    private readonly JsonNode _baseline;
    private readonly JsonNode _build;
    private readonly List<string> _violations = [];
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private readonly HashSet<string> _compared = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reached = new(StringComparer.Ordinal);

    private OpenApiCompatibility(JsonNode baseline, JsonNode build)
    {
        _baseline = baseline;
        _build = build;
    }

    /// <summary>Every way the build's document breaks the baseline's, one line each; empty when the build only adds or widens.</summary>
    /// <exception cref="InvalidDataException">A document is not JSON, or a <c>$ref</c> points at nothing.</exception>
    public static IReadOnlyList<string> Violations(string baseline, string build) =>
        Violations(Parse(baseline, nameof(baseline)), Parse(build, nameof(build)));

    /// <inheritdoc cref="Violations(string, string)"/>
    public static IReadOnlyList<string> Violations(JsonNode baseline, JsonNode build)
    {
        var comparison = new OpenApiCompatibility(baseline, build);
        comparison.ComparePaths();
        comparison.CompareUnreachedSchemas();
        return comparison._violations;
    }

    private static JsonNode Parse(string text, string which)
    {
        try
        {
            return JsonNode.Parse(text) ?? throw new InvalidDataException($"The {which} OpenAPI document is null.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"The {which} OpenAPI document is not JSON: {exception.Message}", exception);
        }
    }

    private void ComparePaths()
    {
        var after = Members(_build["paths"]);
        foreach (var (path, oldNode) in Members(_baseline["paths"]))
        {
            if (!after.TryGetPropertyValue(path, out var newNode))
            {
                Report($"removes path {path}");
                continue;
            }

            var oldItem = Resolve(_baseline, oldNode);
            var newItem = Resolve(_build, newNode);
            foreach (var method in _methods)
            {
                if (oldItem[method] is not JsonObject oldOperation)
                {
                    continue;
                }

                var operation = $"{method.ToUpperInvariant()} {path}";
                if (newItem[method] is not JsonObject newOperation)
                {
                    Report($"removes operation {operation}");
                    continue;
                }

                CompareParameters(operation, Parameters(_baseline, oldItem, oldOperation), Parameters(_build, newItem, newOperation));
                CompareRequestBody(operation, oldOperation["requestBody"], newOperation["requestBody"]);
                CompareResponses(operation, Members(oldOperation["responses"]), Members(newOperation["responses"]));
            }
        }
    }

    // The baseline's schemas no operation reached, compared by name as responses, since only descriptions name them.
    private void CompareUnreachedSchemas()
    {
        var after = Members(_build["components"]?["schemas"]);
        foreach (var name in Members(_baseline["components"]?["schemas"]).Select(s => s.Key).ToList())
        {
            if (_reached.Contains(name))
            {
                continue;
            }

            if (!after.ContainsKey(name))
            {
                Report($"removes schema {name}");
                continue;
            }

            var reference = "#/components/schemas/" + name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
            CompareSchema(new JsonObject { ["$ref"] = reference }, new JsonObject { ["$ref"] = reference }, response: true, name);
        }
    }

    private void CompareParameters(string operation, Dictionary<string, JsonObject> before, Dictionary<string, JsonObject> after)
    {
        foreach (var (key, old) in before)
        {
            if (!after.TryGetValue(key, out var now))
            {
                Report($"removes parameter {key} of {operation}");
                continue;
            }

            if (IsTrue(now["required"]) && !IsTrue(old["required"]))
            {
                Report($"makes parameter {key} of {operation} required");
            }

            CompareSchema(old["schema"], now["schema"], response: false, $"parameter {key} of {operation}");
        }

        foreach (var (key, now) in after)
        {
            if (!before.ContainsKey(key) && IsTrue(now["required"]))
            {
                Report($"adds required parameter {key} to {operation}");
            }
        }
    }

    private void CompareRequestBody(string operation, JsonNode? oldNode, JsonNode? newNode)
    {
        if (oldNode is null)
        {
            if (newNode is not null && IsTrue(Resolve(_build, newNode)["required"]))
            {
                Report($"adds a required request body to {operation}");
            }

            return;
        }

        if (newNode is null)
        {
            Report($"removes the request body of {operation}");
            return;
        }

        var old = Resolve(_baseline, oldNode);
        var now = Resolve(_build, newNode);
        if (IsTrue(now["required"]) && !IsTrue(old["required"]))
        {
            Report($"makes the request body of {operation} required");
        }

        var after = Members(now["content"]);
        foreach (var (media, oldMedia) in Members(old["content"]))
        {
            if (!after.TryGetPropertyValue(media, out var newMedia))
            {
                Report($"stops accepting {media} request bodies on {operation}");
                continue;
            }

            CompareSchema(oldMedia?["schema"], newMedia?["schema"], response: false, $"the {media} request body of {operation}");
        }
    }

    private void CompareResponses(string operation, JsonObject before, JsonObject after)
    {
        foreach (var (status, oldNode) in before)
        {
            if (!after.TryGetPropertyValue(status, out var newNode))
            {
                Report($"removes response {status} of {operation}");
                continue;
            }

            var newContent = Members(Resolve(_build, newNode)["content"]);
            foreach (var (media, oldMedia) in Members(Resolve(_baseline, oldNode)["content"]))
            {
                if (!newContent.TryGetPropertyValue(media, out var newMedia))
                {
                    Report($"removes {media} from response {status} of {operation}");
                    continue;
                }

                CompareSchema(oldMedia?["schema"], newMedia?["schema"], response: true, $"the {status} {media} response of {operation}");
            }
        }
    }

    private void CompareSchema(JsonNode? oldNode, JsonNode? newNode, bool response, string location)
    {
        var oldReference = Reference(oldNode);
        var newReference = Reference(newNode);
        if (oldReference is not null)
        {
            location = oldReference[(oldReference.LastIndexOf('/') + 1)..];
            if (oldReference.StartsWith("#/components/schemas/", StringComparison.Ordinal))
            {
                _reached.Add(location.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal));
            }
        }

        // Inline schemas form a tree; only references can lead back to a schema being compared.
        var direction = response ? "response" : "request";
        if ((oldReference ?? newReference) is not null && !_compared.Add($"{direction}|{oldReference ?? location}|{newReference ?? location}"))
        {
            return;
        }

        var old = Resolve(_baseline, oldNode);
        var now = Resolve(_build, newNode);
        CompareTypes(old, now, response, location);
        CompareEnums(old, now, response, location);
        CompareFormats(old, now, response, location);
        if (!response)
        {
            CompareBounds(old, now, location);
        }

        foreach (var keyword in old.Select(p => p.Key).Union(now.Select(p => p.Key), StringComparer.Ordinal))
        {
            if (_comparedKeywords.Contains(keyword) || _descriptive.Contains(keyword))
            {
                continue;
            }

            if (HoldsReference(old[keyword]) || HoldsReference(now[keyword]))
            {
                Report($"cannot compare {keyword} of {location}, which holds a $ref ({direction})");
            }
            else if (Canonical(old[keyword]) != Canonical(now[keyword]))
            {
                Report($"changes {keyword} of {location} ({direction})");
            }
        }

        CompareMembers("allOf", [.. old["allOf"] as JsonArray ?? []], [.. now["allOf"] as JsonArray ?? []], response, location);

        var oldAlternatives = Alternatives(_baseline, old);
        var newAlternatives = Alternatives(_build, now);
        if (oldAlternatives is null && newAlternatives is null)
        {
            CompareStructure(old, now, response, location);
            return;
        }

        IReadOnlyList<JsonNode?> oldParts = oldAlternatives ?? [old];
        IReadOnlyList<JsonNode?> newParts = newAlternatives ?? [now];
        if (oldParts.Count == 1 && newParts.Count == 1)
        {
            CompareSchema(oldParts[0], newParts[0], response, location);
        }
        else
        {
            CompareMembers(old.ContainsKey("oneOf") ? "oneOf" : "anyOf", oldParts, newParts, response, location);
        }
    }

    // The members of an anyOf, oneOf or allOf, one by one in order; a member added or removed changes what they admit.
    private void CompareMembers(string keyword, IReadOnlyList<JsonNode?> before, IReadOnlyList<JsonNode?> after, bool response, string location)
    {
        if (before.Count != after.Count)
        {
            Report($"changes the {keyword} of {location} from {before.Count} to {after.Count} members ({(response ? "response" : "request")})");
            return;
        }

        for (var i = 0; i < before.Count; i++)
        {
            CompareSchema(before[i], after[i], response, $"{location} {keyword}[{i}]");
        }
    }

    private void CompareTypes(JsonObject old, JsonObject now, bool response, string location)
    {
        var before = Types(_baseline, old);
        var after = Types(_build, now);
        if (response)
        {
            if (before is null)
            {
                return;
            }

            List<string> added = after is null ? ["any"] : [.. after.Where(t => !Covers(before, t))];
            if (added.Count > 0)
            {
                Report(added is ["null"]
                    ? $"makes {location} nullable (response)"
                    : $"changes the type of {location} from {Text(before)} to {Text(after)} (response)");
            }
        }
        else
        {
            if (after is null)
            {
                return;
            }

            List<string> lost = before is null ? ["any"] : [.. before.Where(t => !Covers(after, t))];
            if (lost.Count > 0)
            {
                Report(lost is ["null"]
                    ? $"stops accepting null for {location} (request)"
                    : $"changes the type of {location} from {Text(before)} to {Text(after)} (request)");
            }
        }
    }

    private void CompareEnums(JsonObject old, JsonObject now, bool response, string location)
    {
        var before = EnumValues(old);
        var after = EnumValues(now);
        if (before is not null && after is not null)
        {
            foreach (var value in before.Where(v => !after.Contains(v)))
            {
                Report($"removes value {value} from {location} ({(response ? "response" : "request")})");
            }
        }
        else if (!response && before is null && after is not null)
        {
            Report($"restricts {location} to the values {string.Join(", ", after)} (request)");
        }
    }

    private void CompareFormats(JsonObject old, JsonObject now, bool response, string location)
    {
        var before = (string?)old["format"];
        var after = (string?)now["format"];
        if (before is not null && before != after && (response || after is not null))
        {
            Report($"changes the format of {location} from {before} to {after ?? "none"} ({(response ? "response" : "request")})");
        }
        else if (!response && before is null && after is not null)
        {
            Report($"adds format {after} to {location} (request)");
        }
    }

    private void CompareBounds(JsonObject old, JsonObject now, string location)
    {
        foreach (var keyword in _lowerBounds.Concat(_upperBounds))
        {
            var before = Bound(old[keyword]);
            var after = Bound(now[keyword]);
            var lower = _lowerBounds.Contains(keyword);
            if (after is null)
            {
                continue;
            }

            if (before is null)
            {
                Report($"adds {keyword} {Number(after)} to {location} (request)");
            }
            else if (lower ? after > before : after < before)
            {
                Report($"{(lower ? "raises" : "lowers")} {keyword} of {location} from {Number(before)} to {Number(after)} (request)");
            }
        }

        var oldPattern = (string?)old["pattern"];
        var newPattern = (string?)now["pattern"];
        if (newPattern is not null && newPattern != oldPattern)
        {
            Report(oldPattern is null ? $"adds a pattern to {location} (request)" : $"changes the pattern of {location} (request)");
        }
    }

    private void CompareStructure(JsonObject old, JsonObject now, bool response, string location)
    {
        var oldProperties = Members(old["properties"]);
        var newProperties = Members(now["properties"]);
        var oldRequired = Names(old["required"]);
        var newRequired = Names(now["required"]);
        if (response)
        {
            foreach (var (name, property) in oldProperties)
            {
                if (!newProperties.TryGetPropertyValue(name, out var newProperty))
                {
                    Report($"removes property {location}.{name} (response)");
                    continue;
                }

                if (oldRequired.Contains(name) && !newRequired.Contains(name))
                {
                    Report($"makes property {location}.{name} optional (response)");
                }

                CompareSchema(property, newProperty, response: true, $"{location}.{name}");
            }
        }
        else
        {
            var refuses = now["additionalProperties"] is JsonValue newExtra && newExtra.GetValueKind() == JsonValueKind.False;
            var refused = old["additionalProperties"] is JsonValue oldExtra && oldExtra.GetValueKind() == JsonValueKind.False;
            if (refuses && !refused)
            {
                Report($"makes {location} refuse properties it does not declare (request)");
            }

            foreach (var (name, property) in oldProperties)
            {
                if (!newProperties.TryGetPropertyValue(name, out var newProperty))
                {
                    if (refuses)
                    {
                        Report($"removes property {location}.{name} from a schema that refuses unknown properties (request)");
                    }

                    continue;
                }

                CompareSchema(property, newProperty, response: false, $"{location}.{name}");
            }

            foreach (var name in newRequired.Where(n => !oldRequired.Contains(n)))
            {
                Report(oldProperties.ContainsKey(name)
                    ? $"makes property {location}.{name} required (request)"
                    : $"requires the new property {location}.{name} (request)");
            }
        }

        if (old["items"] is not null || now["items"] is not null)
        {
            CompareSchema(old["items"], now["items"], response, $"{location}[]");
        }

        if ((old["additionalProperties"] is JsonObject || now["additionalProperties"] is JsonObject)
            && old["additionalProperties"] is not JsonValue && now["additionalProperties"] is not JsonValue)
        {
            CompareSchema(old["additionalProperties"], now["additionalProperties"], response, $"{location}{{}}");
        }
    }

    private void Report(string violation)
    {
        if (_reported.Add(violation))
        {
            _violations.Add(violation);
        }
    }

    // The parameters of an operation by where they go and their name: the path item's, then the operation's own over them.
    private static Dictionary<string, JsonObject> Parameters(JsonNode document, JsonObject item, JsonObject operation)
    {
        var parameters = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in (item["parameters"] as JsonArray ?? []).Concat(operation["parameters"] as JsonArray ?? []))
        {
            var parameter = Resolve(document, node);
            parameters[$"{(string?)parameter["in"]} {(string?)parameter["name"]}"] = parameter;
        }

        return parameters;
    }

    // The JSON types a schema admits; null when it admits any.
    private static HashSet<string>? Types(JsonNode document, JsonObject schema)
    {
        HashSet<string>? types = schema["type"] switch
        {
            JsonArray list => list.Select(t => (string)t!).ToHashSet(StringComparer.Ordinal),
            JsonValue one => new HashSet<string>(StringComparer.Ordinal) { (string)one! },
            _ => null,
        };
        if (types is null && schema["enum"] is JsonArray values)
        {
            types = values.Select(TypeOf).ToHashSet(StringComparer.Ordinal);
        }

        if (types is null && schema.TryGetPropertyValue("const", out var constant))
        {
            types = new HashSet<string>(StringComparer.Ordinal) { TypeOf(constant) };
        }

        if ((schema["anyOf"] ?? schema["oneOf"]) is JsonArray alternatives)
        {
            var union = new HashSet<string>(StringComparer.Ordinal);
            foreach (var alternative in alternatives)
            {
                if (Types(document, Resolve(document, alternative)) is not { } part)
                {
                    return types;
                }

                union.UnionWith(part);
            }

            types = types is null ? union : [.. types.Where(t => Covers(union, t))];
        }

        return types;
    }

    // The values of a schema's own enum or const as JSON, null left out, since the type says whether null is taken; null when
    // it has neither. The enum of an alternative is compared with that alternative.
    private static List<string>? EnumValues(JsonObject schema)
    {
        if (schema["enum"] is JsonArray values)
        {
            return [.. values.Where(v => v is not null).Select(v => v!.ToJsonString())];
        }

        return schema.TryGetPropertyValue("const", out var constant) ? constant is null ? [] : [constant.ToJsonString()] : null;
    }

    // The alternatives of an anyOf or oneOf other than the null type; null when the schema has none.
    private static List<JsonNode?>? Alternatives(JsonNode document, JsonObject schema) =>
        (schema["anyOf"] ?? schema["oneOf"]) is JsonArray alternatives
            ? [.. alternatives.Where(a => Types(document, Resolve(document, a)) is not { Count: 1 } only || !only.Contains("null"))]
            : null;

    private static bool HoldsReference(JsonNode? node) => node switch
    {
        JsonObject members => members.Any(m => m.Key == "$ref" || HoldsReference(m.Value)),
        JsonArray items => items.Any(HoldsReference),
        _ => false,
    };

    private static bool Covers(HashSet<string> types, string type) =>
        types.Contains(type) || (type == "integer" && types.Contains("number"));

    private static string TypeOf(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        _ => value.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number == decimal.Truncate(number)
                ? "integer"
                : "number",
        },
    };

    private static string Text(HashSet<string>? types) => types is null ? "any" : string.Join(" or ", types.Order(StringComparer.Ordinal));

    private static decimal? Bound(JsonNode? node) =>
        node is null ? null : decimal.Parse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static string Number(decimal? value) => value!.Value.ToString(CultureInfo.InvariantCulture);

    private static bool IsTrue(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.True;

    private static HashSet<string> Names(JsonNode? node) =>
        node is JsonArray names ? names.Select(n => (string)n!).ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);

    private static JsonObject Members(JsonNode? node) => node as JsonObject ?? [];

    private static string? Reference(JsonNode? node) => node is JsonObject schema ? (string?)schema["$ref"] : null;

    // The object a node stands for, following its $refs; an absent or boolean schema is the empty one, which admits anything.
    private static JsonObject Resolve(JsonNode document, JsonNode? node)
    {
        for (var hops = 0; Reference(node) is { } reference; hops++)
        {
            if (hops == 32)
            {
                throw new InvalidDataException($"The $ref {reference} is one of a loop of references.");
            }

            node = Target(document, reference);
        }

        return node as JsonObject ?? [];
    }

    private static JsonNode Target(JsonNode document, string reference)
    {
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            throw new InvalidDataException($"The $ref {reference} points outside the document.");
        }

        var node = document;
        foreach (var segment in reference[2..].Split('/'))
        {
            var name = segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            node = node is JsonObject parent && parent.TryGetPropertyValue(name, out var child) && child is not null
                ? child
                : throw new InvalidDataException($"The $ref {reference} points at nothing.");
        }

        return node;
    }

    // A node's JSON with its object members in order and descriptive keywords left out, to tell whether two schemas differ.
    private static string Canonical(JsonNode? node)
    {
        var text = new StringBuilder();
        Write(node, keywords: true);
        return text.ToString();

        void Write(JsonNode? value, bool keywords)
        {
            switch (value)
            {
                case JsonObject members:
                    text.Append('{');
                    foreach (var (name, member) in members.OrderBy(m => m.Key, StringComparer.Ordinal))
                    {
                        if (keywords && _descriptive.Contains(name))
                        {
                            continue;
                        }

                        text.Append(JsonSerializer.Serialize(name)).Append(':');
                        Write(member, keywords: name != "properties" || !keywords);
                        text.Append(',');
                    }

                    text.Append('}');
                    break;
                case JsonArray items:
                    text.Append('[');
                    foreach (var item in items)
                    {
                        Write(item, keywords: true);
                        text.Append(',');
                    }

                    text.Append(']');
                    break;
                default:
                    text.Append(value?.ToJsonString() ?? "null");
                    break;
            }
        }
    }
}
