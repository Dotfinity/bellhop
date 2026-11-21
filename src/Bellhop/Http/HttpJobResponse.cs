using System.Collections.ObjectModel;
using System.Text.Json.Serialization;

namespace Bellhop.Http;

/// <summary>
/// The response an HTTP job received: its result when the job succeeded, and the
/// <see cref="HttpRequestJob.FailedResponseParameter"/> parameter when an attempt failed on it.
/// </summary>
/// <remarks>
/// The values of the headers the job names in <see cref="HttpRequestJob.SensitiveHeaders"/>, and always those of
/// Set-Cookie, Cookie, Authorization and Proxy-Authorization, are masked before the response is stored or logged, as is
/// the user information of a URL in Location or Content-Location.
/// </remarks>
public sealed class HttpJobResponse
{
    /// <summary>The response's status code.</summary>
    [JsonPropertyName("statusCode")]
    public int StatusCode { get; init; }

    /// <summary>The response and content headers by name; a header with several values has them joined with ", ".</summary>
    [JsonPropertyName("headers")]
    public IReadOnlyDictionary<string, string> Headers { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>
    /// The body, cut to the job's <see cref="HttpRequestJob.ResponseCaptureLimit"/> bytes and decoded with the
    /// response's charset when .NET knows it, else as UTF-8; bytes that do not decode are replaced with U+FFFD.
    /// </summary>
    [JsonPropertyName("body")]
    public string Body { get; init; } = string.Empty;

    /// <summary>Whether the body was longer than the capture limit, so <see cref="Body"/> holds only its start.</summary>
    [JsonPropertyName("bodyTruncated")]
    public bool BodyTruncated { get; init; }
}
