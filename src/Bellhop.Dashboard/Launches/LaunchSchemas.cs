using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;
using Bellhop.Attributes;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Launches;

/// <summary>
/// The JSON schema (draft 2020-12) of each job type's payload that the launch page builds its form from: System.Text.Json's
/// own schema of the type, from the metadata <see cref="PayloadMetadata"/> chooses, with the DataAnnotations on its
/// members as labels and rules, read from the member and from the constructor parameter it is read from.
/// </summary>
/// <remarks>
/// <para>
/// [Display] gives <c>title</c> and <c>description</c>; [Required] puts the member in its object's <c>required</c>, which
/// lists no other member since a payload is read tolerantly, and gives a string that may not be empty <c>minLength</c> 1;
/// [Range] gives <c>minimum</c> and <c>maximum</c> (exclusive when the attribute says so) of a number; [StringLength], [MinLength], [MaxLength] and [Length] give <c>minLength</c> and
/// <c>maxLength</c> of a string, or <c>minItems</c> and <c>maxItems</c> of a collection; [DataType], [EmailAddress] and
/// [Url] give a string's <c>format</c>; [Sensitive] gives <c>writeOnly</c> and leaves out the member's <c>default</c>.
/// An enum written as a number gets a <c>oneOf</c> of its values, each a <c>const</c> with its name as <c>title</c>. A
/// DateTime, written without an offset, has the format <c>local-date-time</c>; a DateTimeOffset keeps <c>date-time</c>.
/// </para>
/// <para>
/// A type met again is a <c>$ref</c> to where it was first described, a JSON pointer from the root. A schema is made
/// once per job type and kept. A type the metadata cannot describe has none, and the page takes its payload as JSON
/// text. Safe to use from any thread.
/// </para>
/// </remarks>
internal sealed class LaunchSchemas(JsonSerializerOptions? options, string path, ILogger logger)
{
    public const string Draft = "https://json-schema.org/draft/2020-12/schema";

    private static readonly JsonSchemaExporterOptions _exporterOptions = new()
    {
        // A reference type the code does not annotate, such as a collection's element, is not offered as null.
        TreatNullObliviousAsNonNullable = true,
        TransformSchemaNode = Transform,
    };

    private readonly ConcurrentDictionary<Type, byte[]?> _schemas = new();
    private readonly string _display = DashboardPath.Display(path);

    /// <summary>The schema of the payload of <paramref name="registration"/>'s job type as JSON; null when there is none.</summary>
    public byte[]? For(JobRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return options is null ? null : _schemas.GetOrAdd(registration.JobType, _ => Write(registration));
    }

    /// <summary>The schema of <paramref name="type"/> from <paramref name="metadata"/>.</summary>
    /// <exception cref="NotSupportedException">The metadata does not describe the type.</exception>
    public static JsonNode Describe(JsonSerializerOptions metadata, Type type)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(type);
        var schema = metadata.GetTypeInfo(type).GetJsonSchemaAsNode(_exporterOptions);
        if (schema is JsonObject root)
        {
            root.Insert(0, "$schema", Draft);
        }

        return schema;
    }

    private byte[]? Write(JobRegistration registration)
    {
        try
        {
            var schema = Describe(options!, registration.JobType);
            return DashboardResponses.Serialize(writer => schema.WriteTo(writer)).ToArray();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A context that leaves the type out, or a shape the exporter refuses: the page still takes JSON text.
            DashboardLog.LaunchSchemaUnavailable(logger, _display, registration.Name, exception);
            return null;
        }
    }

    private static JsonNode Transform(JsonSchemaExporterContext context, JsonNode schema)
    {
        if (schema is not JsonObject node)
        {
            return schema;
        }

        // A reference to a type described earlier in the schema, which carries the type's own keywords: only the member's
        // label and marks go beside it.
        if (!node.ContainsKey("$ref"))
        {
            var type = Nullable.GetUnderlyingType(context.TypeInfo.Type) ?? context.TypeInfo.Type;
            if (type.IsEnum && HasType(node, "integer"))
            {
                AddEnumValues(node, type);
            }

            if (type == typeof(DateTime) && HasType(node, "string"))
            {
                node["format"] = "local-date-time";
            }

            if (context.TypeInfo.Kind == JsonTypeInfoKind.Object)
            {
                SetRequired(node, context.TypeInfo);
            }
        }

        if (context.PropertyInfo is { } property)
        {
            Annotate(node, property);
        }

        return node;
    }

    private static void AddEnumValues(JsonObject node, Type type)
    {
        // Both in the order of the values, and neither needs the enum's own array type, which trimming may not keep.
        var names = Enum.GetNames(type);
        var values = Enum.GetValuesAsUnderlyingType(type);
        var choices = new JsonArray();
        for (var i = 0; i < names.Length; i++)
        {
            choices.Add((JsonNode)new JsonObject
            {
                ["const"] = JsonValue.Create(Convert.ToDecimal(values.GetValue(i), CultureInfo.InvariantCulture)),
                ["title"] = names[i],
            });
        }

        if (HasType(node, "null"))
        {
            choices.Add((JsonNode)new JsonObject { ["type"] = "null" });
        }

        node["oneOf"] = choices;
    }

    // Only [Required] members: payloads are read tolerantly, so a member left out takes its default, whatever the
    // exporter makes of constructor parameters and required members.
    private static void SetRequired(JsonObject node, JsonTypeInfo info)
    {
        var required = new JsonArray();
        foreach (var property in info.Properties)
        {
            if (PayloadMetadata.Attributes<RequiredAttribute>(property).Any())
            {
                required.Add((JsonNode)JsonValue.Create(property.Name));
            }
        }

        node.Remove("required");
        if (required.Count > 0)
        {
            node["required"] = required;
        }
    }

    private static void Annotate(JsonObject node, JsonPropertyInfo property)
    {
        var isString = HasType(node, "string");
        var isNumber = HasType(node, "integer") || HasType(node, "number");
        var isArray = HasType(node, "array");
        foreach (var attribute in PayloadMetadata.Attributes<Attribute>(property))
        {
            switch (attribute)
            {
                case DisplayAttribute display:
                    SetText(node, "title", display.GetName);
                    SetText(node, "description", display.GetDescription);
                    break;
                case RequiredAttribute { AllowEmptyStrings: false } when isString:
                    SetAtLeast(node, "minLength", 1);
                    break;
                case RangeAttribute range when isNumber:
                    SetNumber(node, range.MinimumIsExclusive ? "exclusiveMinimum" : "minimum", range.Minimum);
                    SetNumber(node, range.MaximumIsExclusive ? "exclusiveMaximum" : "maximum", range.Maximum);
                    break;
                case StringLengthAttribute length when isString:
                    node["maxLength"] = length.MaximumLength;
                    if (length.MinimumLength > 0)
                    {
                        node["minLength"] = length.MinimumLength;
                    }

                    break;
                case MinLengthAttribute minimum when isString || isArray:
                    node[isString ? "minLength" : "minItems"] = minimum.Length;
                    break;
                case MaxLengthAttribute { Length: > 0 } maximum when isString || isArray:
                    node[isString ? "maxLength" : "maxItems"] = maximum.Length;
                    break;
                case LengthAttribute length when isString || isArray:
                    node[isString ? "minLength" : "minItems"] = length.MinimumLength;
                    node[isString ? "maxLength" : "maxItems"] = length.MaximumLength;
                    break;
                case DataTypeAttribute dataType when isString && Format(dataType.DataType) is { } format:
                    node["format"] = format;
                    break;
                case SensitiveAttribute:
                    // The exporter writes a constructor parameter's default, which a viewer of the page could read.
                    node["writeOnly"] = true;
                    node.Remove("default");
                    break;
            }
        }
    }

    // [EmailAddress] and [Url] are DataType attributes of their kind.
    private static string? Format(DataType dataType) => dataType switch
    {
        DataType.Date => "date",
        DataType.DateTime => "date-time",
        DataType.Time => "time",
        DataType.EmailAddress => "email",
        DataType.Url => "uri",
        DataType.Password => "password",
        DataType.MultilineText => "multiline",
        _ => null,
    };

    private static bool HasType(JsonObject node, string type) => node["type"] switch
    {
        JsonValue value => value.TryGetValue<string>(out var single) && single == type,
        JsonArray types => types.Any(t => t is JsonValue v && v.TryGetValue<string>(out var one) && one == type),
        _ => false,
    };

    private static void SetText(JsonObject node, string keyword, Func<string?> read)
    {
        string? text;
        try
        {
            text = read();
        }
        catch (InvalidOperationException)
        {
            // A [Display] whose resource cannot be found: the field keeps its own name.
            return;
        }

        if (!string.IsNullOrEmpty(text))
        {
            node[keyword] = text;
        }
    }

    private static void SetAtLeast(JsonObject node, string keyword, int value)
    {
        if (node[keyword] is not JsonValue current || !current.TryGetValue<int>(out var given) || given < value)
        {
            node[keyword] = value;
        }
    }

    // A limit given as text is read as the attribute reads it; one that is not a finite number, such as a date, is left out.
    private static void SetNumber(JsonObject node, string keyword, object? limit)
    {
        double value;
        try
        {
            value = limit switch
            {
                string text => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
                IConvertible convertible => convertible.ToDouble(CultureInfo.InvariantCulture),
                _ => double.NaN,
            };
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
        {
            return;
        }

        if (double.IsFinite(value))
        {
            node[keyword] = value;
        }
    }
}
