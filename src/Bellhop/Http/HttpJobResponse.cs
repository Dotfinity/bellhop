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
    /// The body, decoded with the response's charset when .NET knows it, else as UTF-8, with bytes that do not decode
    /// replaced with U+FFFD, and cut so its UTF-8 form is at most the job's <see cref="HttpRequestJob.ResponseCaptureLimit"/>
    /// bytes. Empty, with <see cref="BodyTruncated"/>, in a failed attempt's response too large for
    /// <see cref="BellhopOptions.ResultSizeLimit"/>.
    /// </summary>
    [JsonPropertyName("body")]
    public string Body { get; init; } = string.Empty;

    /// <summary>Whether the body was cut to fit, so <see cref="Body"/> holds only its start, or nothing of it.</summary>
    [JsonPropertyName("bodyTruncated")]
    public bool BodyTruncated { get; init; }
}
