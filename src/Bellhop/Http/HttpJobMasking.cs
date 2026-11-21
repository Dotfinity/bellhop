using System.Collections.Frozen;
using System.Text;
using System.Text.Json;

namespace Bellhop.Http;

/// <summary>
/// Masks header values wherever Bellhop shows an HTTP job: the values of the headers the job names in
/// <see cref="HttpRequestJob.SensitiveHeaders"/>, and always those that carry credentials.
/// </summary>
internal static class HttpJobMasking
{
    /// <summary>What a masked value is replaced with.</summary>
    public const string Mask = "***";

    /// <summary>What the dashboard shows instead of an HTTP job's payload that cannot be read well enough to mask it.</summary>
    public const string UnreadablePayload = "(not shown: an HTTP job payload that could not be read to mask its sensitive headers)";

    private const string HeadersProperty = "headers";
    private const string SensitiveHeadersProperty = "sensitiveHeaders";

    /// <summary>The headers masked whatever the job names: those that carry credentials, sent or received.</summary>
    public static readonly FrozenSet<string> AlwaysMasked =
        FrozenSet.Create(StringComparer.OrdinalIgnoreCase, "Authorization", "Proxy-Authorization", "Cookie", "Set-Cookie");

    /// <summary>Whether a header's value is masked for a job that names <paramref name="sensitive"/>.</summary>
    public static bool IsMasked(string name, IReadOnlySet<string> sensitive) => AlwaysMasked.Contains(name) || sensitive.Contains(name);

    /// <summary>The job's sensitive header names, matched in any letter case.</summary>
    public static IReadOnlySet<string> SensitiveNames(HttpRequestJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return (job.SensitiveHeaders ?? []).OfType<string>().ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The stored payload of an HTTP job with the masked header values replaced, read at JSON level so a node without
    /// HTTP jobs registered masks it too. Property names are matched in any letter case and every occurrence of a
    /// duplicated one is masked, as a serializer may read either. A payload that cannot be read that way is not shown.
    /// </summary>
    public static string MaskPayload(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryReadSensitive(root, out var sensitive))
            {
                return UnreadablePayload;
            }

            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                foreach (var property in root.EnumerateObject())
                {
                    if (!IsNamed(property, HeadersProperty))
                    {
                        property.WriteTo(writer);
                        continue;
                    }

                    if (property.Value.ValueKind == JsonValueKind.Null)
                    {
                        property.WriteTo(writer);
                        continue;
                    }

                    if (property.Value.ValueKind != JsonValueKind.Object)
                    {
                        return UnreadablePayload;
                    }

                    writer.WriteStartObject(property.Name);
                    foreach (var header in property.Value.EnumerateObject())
                    {
                        if (IsMasked(header.Name, sensitive))
                        {
                            writer.WriteString(header.Name, Mask);
                        }
                        else
                        {
                            header.WriteTo(writer);
                        }
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
        }
        catch (JsonException)
        {
            return UnreadablePayload;
        }
    }

    private static bool TryReadSensitive(JsonElement root, out IReadOnlySet<string> sensitive)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        sensitive = names;
        foreach (var property in root.EnumerateObject())
        {
            if (!IsNamed(property, SensitiveHeadersProperty) || property.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var name in property.Value.EnumerateArray())
            {
                if (name.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                names.Add(name.GetString()!);
            }
        }

        return true;
    }

    private static bool IsNamed(JsonProperty property, string name) => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase);
}
