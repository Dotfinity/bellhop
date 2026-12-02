using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Bellhop.Http;

namespace Bellhop.Serialization;

/// <summary>
/// Where a job type's payload holds [Sensitive] values, and how they are masked: in the payload as JSON, and by their
/// text in anything else that shows the job.
/// </summary>
/// <remarks>
/// The payload is read at JSON level along the type's metadata. Member names are matched in any letter case and every
/// occurrence of a duplicated one is masked, as a serializer may read either. Immutable; safe to use from any thread.
/// </remarks>
internal sealed class PayloadMask
{
    /// <summary>What the dashboard shows instead of a payload with [Sensitive] members that cannot be read to mask them.</summary>
    public const string UnreadablePayload = "(not shown: a payload with [Sensitive] members that could not be read to mask them)";

    /// <summary>
    /// What the dashboard shows instead of any other text of a job whose payload's [Sensitive] values cannot be told
    /// apart, as that text may quote them.
    /// </summary>
    public const string UnmaskableText =
        "(not shown: this job's payload has [Sensitive] members that could not be read, so this text cannot be masked)";

    private readonly PayloadMaskNode? _root;
    private readonly bool _unreadable;

    private PayloadMask(PayloadMaskNode? root, bool unreadable)
    {
        _root = root;
        _unreadable = unreadable;
    }

    /// <summary>The mask of a type with no [Sensitive] member reachable, or whose members cannot be known: nothing is masked.</summary>
    public static PayloadMask None { get; } = new(root: null, unreadable: false);

    /// <summary>
    /// The mask of a type whose metadata could not be read: it may have [Sensitive] members, so its payload is not shown,
    /// but no value can be told apart to mask it elsewhere.
    /// </summary>
    public static PayloadMask Unreadable { get; } = new(root: null, unreadable: true);

    /// <summary>Whether nothing is masked, so the payload and every other text are shown as they are.</summary>
    public bool IsEmpty => !_unreadable && _root is null;

    /// <summary>The mask of a type whose metadata was read; <see cref="None"/> when no sensitive member is reachable.</summary>
    public static PayloadMask Of(PayloadMaskNode root) => root.Reaches ? new PayloadMask(root, unreadable: false) : None;

    /// <summary>
    /// The payload with every sensitive member's value replaced by the mask; a null value stays null. Returned as stored
    /// when nothing is masked, and as <see cref="UnreadablePayload"/> when it cannot be read.
    /// </summary>
    public string MaskJson(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (IsEmpty)
        {
            return payload;
        }

        if (_root is null)
        {
            return UnreadablePayload;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            using var output = new MemoryStream();

            // Relaxed, as for an HTTP job's payload: the dashboard writes this text as a JSON string value, which escapes it
            // again for its own context.
            using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                WriteMasked(writer, document.RootElement, Start());
            }

            return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
        }
        catch (JsonException)
        {
            return UnreadablePayload;
        }
    }

    /// <summary>
    /// The payload with every sensitive member left out, name and value, so a serializer that reads it gives each its
    /// default: a job read from it holds no sensitive value. The payload as stored when nothing is masked. False, with no
    /// payload, where <see cref="MaskJson"/> would not show it member by member: the payload cannot be read, or a value has
    /// a shape none of its types can have, which only the whole value could leave out.
    /// </summary>
    public bool TryRemoveSensitive(string payload, [NotNullWhen(true)] out string? withoutSensitive)
    {
        ArgumentNullException.ThrowIfNull(payload);
        withoutSensitive = null;
        if (IsEmpty)
        {
            withoutSensitive = payload;
            return true;
        }

        if (_root is null)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                if (!TryWriteWithout(writer, document.RootElement, Start()))
                {
                    return false;
                }
            }

            withoutSensitive = Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The distinct values under the payload's sensitive members, longest first: every string, as it reads and, where it
    /// differs, as it is escaped in the JSON, and every number as written. Booleans, nulls and empty strings are left out,
    /// as they tell nothing. Empty when nothing is masked or the payload cannot be read.
    /// </summary>
    public IReadOnlyList<string> SensitiveValues(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return TryReadSensitive(payload, out var values) ? values : [];
    }

    /// <summary>The masker of the payload's sensitive values; null when there is none.</summary>
    public SensitiveValueMasker? MaskerFor(string payload) =>
        SensitiveValues(payload) is { Count: > 0 } values ? new SensitiveValueMasker(values) : null;

    /// <summary>
    /// The masker of the payload's sensitive values, null when there is none to mask; false when the payload may hold
    /// some that cannot be told apart, because the type's metadata or the payload cannot be read, so no other text of the
    /// job can be masked.
    /// </summary>
    public bool TryGetMasker(string payload, out SensitiveValueMasker? masker)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var read = TryReadSensitive(payload, out var values);
        masker = values.Count > 0 ? new SensitiveValueMasker(values) : null;
        return read;
    }

    /// <summary>The sensitive values, as <see cref="SensitiveValues"/> lists them; false when the type or the payload cannot be read.</summary>
    private bool TryReadSensitive(string payload, out IReadOnlyList<string> values)
    {
        values = [];
        if (_root is null)
        {
            return !_unreadable;
        }

        var found = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(payload);
            CollectSensitive(document.RootElement, Start(), found);
        }
        catch (JsonException)
        {
            return false;
        }

        values = [.. found.OrderByDescending(v => v.Length).ThenBy(v => v, StringComparer.Ordinal)];
        return true;
    }

    private List<PayloadMaskNode> Start()
    {
        var nodes = new List<PayloadMaskNode>();
        _root?.Expand(nodes);
        return nodes;
    }

    private static void WriteMasked(Utf8JsonWriter writer, JsonElement element, List<PayloadMaskNode> nodes)
    {
        if (nodes.Count == 0)
        {
            element.WriteTo(writer);
            return;
        }

        if (!Fits(element, nodes))
        {
            WriteMask(writer, element);
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    if (IsSensitive(nodes, property.Name))
                    {
                        WriteMask(writer, property.Value);
                    }
                    else
                    {
                        WriteMasked(writer, property.Value, MembersOf(nodes, property.Name));
                    }
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                var items = ItemsOf(nodes, JsonTypeInfoKind.Enumerable);
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteMasked(writer, item, items);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    // Walks as WriteMasked does; where that masks a whole value, nothing can be left out member by member.
    private static bool TryWriteWithout(Utf8JsonWriter writer, JsonElement element, List<PayloadMaskNode> nodes)
    {
        if (nodes.Count == 0)
        {
            element.WriteTo(writer);
            return true;
        }

        if (!Fits(element, nodes))
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    if (IsSensitive(nodes, property.Name))
                    {
                        continue;
                    }

                    writer.WritePropertyName(property.Name);
                    if (!TryWriteWithout(writer, property.Value, MembersOf(nodes, property.Name)))
                    {
                        return false;
                    }
                }

                writer.WriteEndObject();
                return true;
            case JsonValueKind.Array:
                var items = ItemsOf(nodes, JsonTypeInfoKind.Enumerable);
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    if (!TryWriteWithout(writer, item, items))
                    {
                        return false;
                    }
                }

                writer.WriteEndArray();
                return true;
            default:
                element.WriteTo(writer);
                return true;
        }
    }

    private static void WriteMask(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(HttpJobMasking.Mask);
        }
    }

    private static void CollectSensitive(JsonElement element, List<PayloadMaskNode> nodes, HashSet<string> values)
    {
        if (nodes.Count == 0)
        {
            return;
        }

        if (!Fits(element, nodes))
        {
            CollectLeaves(element, values);
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (IsSensitive(nodes, property.Name))
                    {
                        CollectLeaves(property.Value, values);
                    }
                    else
                    {
                        CollectSensitive(property.Value, MembersOf(nodes, property.Name), values);
                    }
                }

                break;
            case JsonValueKind.Array:
                var items = ItemsOf(nodes, JsonTypeInfoKind.Enumerable);
                foreach (var item in element.EnumerateArray())
                {
                    CollectSensitive(item, items, values);
                }

                break;
        }
    }

    private static void CollectLeaves(JsonElement element, HashSet<string> values)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var text = element.GetString();
                if (!string.IsNullOrEmpty(text))
                {
                    values.Add(text);

                    // Without its quotes: a line that quotes the stored JSON holds the value as escaped there.
                    var raw = element.GetRawText();
                    values.Add(raw[1..^1]);
                }

                break;
            case JsonValueKind.Number:
                values.Add(element.GetRawText());
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    CollectLeaves(property.Value, values);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectLeaves(item, values);
                }

                break;
        }
    }

    /// <summary>
    /// Whether the value has a shape one of the types that reach a sensitive member can have. Only a writer other than the
    /// serializer stores one that does not, and the walk could not tell where its sensitive values are, so it is masked
    /// whole.
    /// </summary>
    private static bool Fits(JsonElement element, List<PayloadMaskNode> nodes) => element.ValueKind switch
    {
        JsonValueKind.Null => true,
        JsonValueKind.Object => nodes.Exists(static n => n.Kind is JsonTypeInfoKind.Object or JsonTypeInfoKind.Dictionary),
        JsonValueKind.Array => nodes.Exists(static n => n.Kind == JsonTypeInfoKind.Enumerable),
        _ => false,
    };

    private static bool IsSensitive(List<PayloadMaskNode> nodes, string name)
    {
        foreach (var node in nodes)
        {
            if (node.Kind == JsonTypeInfoKind.Object && node.IsSensitive(name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The types that apply to a member's value: those of the objects' members, and the dictionaries' value types.</summary>
    private static List<PayloadMaskNode> MembersOf(List<PayloadMaskNode> nodes, string name)
    {
        var members = new List<PayloadMaskNode>();
        foreach (var node in nodes)
        {
            if (node.Kind == JsonTypeInfoKind.Object)
            {
                node.CollectMembers(name, members);
            }
        }

        var expanded = ItemsOf(nodes, JsonTypeInfoKind.Dictionary);
        foreach (var member in members)
        {
            member.Expand(expanded);
        }

        return expanded;
    }

    private static List<PayloadMaskNode> ItemsOf(List<PayloadMaskNode> nodes, JsonTypeInfoKind kind)
    {
        var items = new List<PayloadMaskNode>();
        foreach (var node in nodes)
        {
            if (node.Kind == kind && node.Items is { } item)
            {
                item.Expand(items);
            }
        }

        return items;
    }
}
