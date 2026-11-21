using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Http;

/// <summary>
/// The built-in HTTP job: one request, sent through a named HttpClient registration when the job runs, whose response
/// decides the job. An accepted response succeeds it and is its result; any other response, a timeout or a transport
/// failure fails the attempt like any handler failure, and the retry policy decides what follows.
/// </summary>
/// <remarks>
/// <para>
/// Register it with <see cref="BellhopBuilder.AddHttpJobs"/>; a node without it neither creates nor runs HTTP jobs.
/// Every request obeys <see cref="BellhopOptions.DestinationAllowlist"/>, the private-address rule and
/// <see cref="BellhopOptions.MaxRedirects"/>. A destination those rules refuse dead-letters the job at once with
/// <see cref="OutboundRequestRefusedException"/>, without sending the refused request.
/// </para>
/// <para>
/// Credentials never come from the payload: a job that sets an Authorization, Proxy-Authorization or Cookie header, or
/// a URL with user information, is refused when it is created. Put credentials, and other secrets such as an API key
/// header, on the named HttpClient registration the job references with <see cref="ClientName"/>.
/// </para>
/// <para>
/// The JSON property names are fixed, whatever the serializer's naming policy, because configuration writes them. A
/// trimmed or Native AOT application includes this type, <see cref="HttpSuccessPredicate"/> and
/// <see cref="HttpJobResponse"/> in its JsonSerializerContext.
/// </para>
/// </remarks>
[JobName(JobName)]
public sealed class HttpRequestJob : IJob<HttpJobResponse>
{
    /// <summary>The job name HTTP jobs are stored under, which a recurring job in configuration names as its Job.</summary>
    public const string JobName = "Bellhop.HttpRequest";

    /// <summary>The named HttpClient registration a job uses when it names none; <see cref="BellhopBuilder.AddHttpJobs"/> registers it.</summary>
    public const string DefaultClientName = "Bellhop";

    /// <summary>
    /// The job parameter that keeps the response of the job's last failed attempt that got a response, as an
    /// <see cref="HttpJobResponse"/> with the same masking as a result: an attempt that then times out or fails to connect
    /// leaves the earlier response in place. A later failed attempt's response replaces it; a success leaves it. One whose
    /// serialized size exceeds <see cref="BellhopOptions.ResultSizeLimit"/> is kept without its body.
    /// </summary>
    public const string FailedResponseParameter = "Bellhop.FailedResponse";

    /// <summary>The most response body, in bytes, a job may capture, and the most a success predicate is judged on: 1 MiB.</summary>
    public const int MaxResponseBodySize = 1024 * 1024;

    /// <summary>The response capture limit when a job sets none: 64 KiB.</summary>
    public const int DefaultResponseCaptureLimit = 64 * 1024;

    /// <summary>The request timeout when a job sets none.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The request method: GET, HEAD, POST, PUT, PATCH, DELETE or OPTIONS, in any letter case, sent upper-case; GET by
    /// default.
    /// </summary>
    [JsonPropertyName("method")]
    public string Method { get; init; } = "GET";

    /// <summary>The absolute http or https URL the request is sent to, without user information.</summary>
    [JsonPropertyName("url")]
    public required Uri Url { get; init; }

    /// <summary>
    /// The request's headers, by name. Authorization, Proxy-Authorization and Cookie are refused, as are Host,
    /// Content-Length, Transfer-Encoding, Connection, Upgrade and Content-Type, which <see cref="ContentType"/> sets. A
    /// value holds only visible ASCII characters, spaces and tabs.
    /// </summary>
    [JsonPropertyName("headers")]
    public IReadOnlyDictionary<string, string> Headers { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>
    /// The names of headers whose values are masked wherever Bellhop shows them: in the payload on the dashboard and in
    /// the stored response. Matched in any letter case.
    /// </summary>
    [JsonPropertyName("sensitiveHeaders")]
    public IReadOnlyList<string> SensitiveHeaders { get; init; } = [];

    /// <summary>The request body, sent as UTF-8; null for none.</summary>
    [JsonPropertyName("body")]
    public string? Body { get; init; }

    /// <summary>
    /// The body's media type, such as <c>application/json</c>; only with a <see cref="Body"/>, and without a charset
    /// other than utf-8, as the body is sent as UTF-8. Null sends the body as <c>text/plain; charset=utf-8</c>.
    /// </summary>
    [JsonPropertyName("contentType")]
    public string? ContentType { get; init; }

    /// <summary>
    /// The named HttpClient registration the request goes through, opted in for HTTP jobs with
    /// <c>UseForBellhopHttpJobs()</c>; <see cref="DefaultClientName"/> by default.
    /// </summary>
    [JsonPropertyName("clientName")]
    public string ClientName { get; init; } = DefaultClientName;

    /// <summary>
    /// How long the whole exchange may take, every followed redirect and reading the body included; 30 seconds by
    /// default, greater than zero and at most 1 day. The HttpClient's own timeout is not used, but the job's attempt
    /// timeout (<see cref="BellhopOptions.DefaultJobTimeout"/>, or the job's own, such as
    /// <see cref="EnqueueOptions.Timeout"/>) bounds the request too: when it ends first, the attempt ends with reason
    /// Timeout.
    /// </summary>
    [JsonPropertyName("timeout")]
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>
    /// The response status codes that can succeed the job, each from 100 to 599; empty, the default, accepts any 2xx. A
    /// listed 3xx that is not followed as a redirect succeeds the job.
    /// </summary>
    [JsonPropertyName("acceptedStatusCodes")]
    public IReadOnlyList<int> AcceptedStatusCodes { get; init; } = [];

    /// <summary>A rule the response body must satisfy, besides an accepted status, for the job to succeed; null for none.</summary>
    [JsonPropertyName("successPredicate")]
    public HttpSuccessPredicate? SuccessPredicate { get; init; }

    /// <summary>
    /// The most response body stored with the response, in bytes of the stored body's UTF-8 form; from 0 to
    /// <see cref="MaxResponseBodySize"/>, and <see cref="DefaultResponseCaptureLimit"/> by default. A longer body is cut
    /// and marked <see cref="HttpJobResponse.BodyTruncated"/>; a success predicate is still judged on the whole body.
    /// </summary>
    [JsonPropertyName("responseCaptureLimit")]
    public int ResponseCaptureLimit { get; init; } = DefaultResponseCaptureLimit;
}
