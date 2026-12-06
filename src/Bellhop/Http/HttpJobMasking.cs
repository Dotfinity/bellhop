using System.Collections.Frozen;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Bellhop.Http;

/// <summary>
/// Masks header values wherever Bellhop shows an HTTP job: the values of the headers the job names in
/// <see cref="HttpRequestJob.SensitiveHeaders"/>, and always those that carry credentials; and the user information of
/// a URL.
/// </summary>
internal static class HttpJobMasking
{
    /// <summary>What a masked value is replaced with.</summary>
    public const string Mask = "***";

    /// <summary>What the dashboard shows instead of an HTTP job's payload that cannot be read well enough to mask it.</summary>
    public const string UnreadablePayload =
        "(not shown: an HTTP job payload that could not be read to mask its URL's user information and its sensitive headers)";

    private const string _urlProperty = "url";
    private const string _headersProperty = "headers";
    private const string _sensitiveHeadersProperty = "sensitiveHeaders";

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
    /// The stored payload of an HTTP job with the masked header values and the URL's user information replaced, read at
    /// JSON level so a node without HTTP jobs registered masks it too. Property names are matched in any letter case and
    /// every occurrence of a duplicated one is masked, as a serializer may read either. A payload that cannot be read
    /// that way is not shown, nor is one without a url property: an HTTP job always has one, so its serializer wrote the
    /// properties under other names, which this cannot find.
    /// </summary>
    public static string MaskPayload(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !TryReadSensitive(root, out var sensitive) || !HasUrl(root))
            {
                return UnreadablePayload;
            }

            using var output = new MemoryStream();
            // Relaxed, so a JSON body reads as written rather than with " for each quote: the dashboard writes this
            // text as a JSON string value, which escapes it again for its own context.
            using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                foreach (var property in root.EnumerateObject())
                {
                    if (IsNamed(property, _urlProperty))
                    {
                        if (!TryWriteUrl(writer, property))
                        {
                            return UnreadablePayload;
                        }

                        continue;
                    }

                    if (!IsNamed(property, _headersProperty))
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

    private static bool HasUrl(JsonElement root) => root.EnumerateObject().Any(property => IsNamed(property, _urlProperty));

    // Fails for a value that is not an absolute URI as written, which a reader could still find user information in.
    private static bool TryWriteUrl(Utf8JsonWriter writer, JsonProperty property)
    {
        if (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not { } text
            || !Uri.TryCreate(text, UriKind.Absolute, out var url))
        {
            return false;
        }

        writer.WriteString(property.Name, MaskUserInfo(text, url));
        return true;
    }

    /// <summary>
    /// The URL as written with its user information replaced by <see cref="Mask"/>; the whole URL is the mask when the
    /// user information cannot be told apart from the rest as written.
    /// </summary>
    public static string MaskUserInfo(string text, Uri url)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(url);

        // Found in the text, not rebuilt from Uri, which may have escaped or unescaped it: the user information is what
        // comes before the last @ of the authority, which ends at the first /, \, ? or #.
        var start = text.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
        {
            return url.UserInfo.Length == 0 && !text.Contains('@', StringComparison.Ordinal) ? text : Mask;
        }

        start += 3;
        var end = text.AsSpan(start).IndexOfAny(@"/\?#");
        end = end < 0 ? text.Length : start + end;
        var at = text.AsSpan(start, end - start).LastIndexOf('@');
        if (at < 0)
        {
            return url.UserInfo.Length == 0 ? text : Mask;
        }

        // Kept only when it reads back as the same destination with nothing but the mask before it.
        var masked = string.Concat(text.AsSpan(0, start), Mask, text.AsSpan(start + at));
        return Uri.TryCreate(masked, UriKind.Absolute, out var check)
            && check.UserInfo == Mask
            && string.Equals(check.IdnHost, url.IdnHost, StringComparison.Ordinal)
            && check.Port == url.Port
            ? masked
            : Mask;
    }

    private static bool TryReadSensitive(JsonElement root, out IReadOnlySet<string> sensitive)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        sensitive = names;
        foreach (var property in root.EnumerateObject())
        {
            if (!IsNamed(property, _sensitiveHeadersProperty) || property.Value.ValueKind == JsonValueKind.Null)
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
