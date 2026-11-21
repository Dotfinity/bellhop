namespace Bellhop.Tests.TestSupport;

/// <summary>
/// One request as a handler of an HttpClient registration received it: its headers as written, request and content
/// headers together, by name in any letter case.
/// </summary>
public sealed record RecordedRequest(string Method, Uri Url, IReadOnlyDictionary<string, string> Headers, string? Body, string? ContentType)
{
    /// <summary>The header's value as sent, its values joined with ", "; null when the request has none.</summary>
    public string? Header(string name) => Headers.GetValueOrDefault(name);

    /// <summary>Reads a request as it is about to be sent, its content included.</summary>
    public static async Task<RecordedRequest> ReadAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The values as written: the parsed view would normalise them, and a test compares them with the payload's.
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in request.Headers.NonValidated)
        {
            headers[name] = string.Join(", ", values);
        }

        string? body = null;
        string? contentType = null;
        if (request.Content is { } content)
        {
            foreach (var (name, values) in content.Headers.NonValidated)
            {
                headers[name] = string.Join(", ", values);
            }

            contentType = content.Headers.ContentType?.ToString();
            body = await content.ReadAsStringAsync(ct);
        }

        return new RecordedRequest(request.Method.Method, request.RequestUri!, headers, body, contentType);
    }
}
