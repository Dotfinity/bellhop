using System.Net.Http.Headers;
using System.Text;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Http;

/// <summary>
/// Runs an <see cref="HttpRequestJob"/>: checks the stored payload again, sends the request through the named HttpClient
/// with <see cref="OutboundHttp"/>, which refuses a destination the outbound rules do not allow and follows same-host
/// redirects up to MaxRedirects, logs a refusal, and judges the response.
/// </summary>
internal sealed class HttpRequestJobHandler(
    OutboundHttp outbound,
    IOptions<HttpJobClients> clients,
    IJobSerializer serializer,
    IOptions<BellhopOptions> options,
    TimeProvider time,
    ILogger<HttpRequestJobHandler> logger) : IJobHandler<HttpRequestJob, HttpJobResponse>
{
    public async Task<HttpJobResponse> HandleAsync(HttpRequestJob job, JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(ctx);

        // The payload comes from the store, which another writer may have filled past the check made at creation.
        if (HttpRequestJobRules.Find(job) is { } problem)
        {
            if (!problem.IsCredential)
            {
                throw new PermanentJobFailureException($"The stored HTTP job is not valid, so the request was not sent. {problem.Text}");
            }

            var host = job.Url is { IsAbsoluteUri: true } url ? OutboundAllowlist.Canonical(url, out _) : null;
            BellhopLog.OutboundRequestRefused(logger, ctx.JobId, ctx.JobName, OutboundRule.PayloadCredentials, host ?? "(none)");
            throw new OutboundRequestRefusedException(
                OutboundRule.PayloadCredentials, host, $"The stored HTTP job was refused, so the request was not sent. {problem.Text}");
        }

        if (!clients.Value.Names.Contains(job.ClientName))
        {
            throw new InvalidOperationException(
                $"No HttpClient registration named \"{job.ClientName}\" is available to HTTP jobs, so the request was not sent. " +
                $"Register it with services.AddHttpClient(\"{job.ClientName}\").UseForBellhopHttpJobs(), or use the " +
                $"\"{HttpRequestJob.DefaultClientName}\" client that AddHttpJobs registers.");
        }

        using var timeout = new CancellationTokenSource(job.Timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            return await SendAsync(job, ctx, linked.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or IOException or HttpRequestException &&
            timeout.IsCancellationRequested &&
            !ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The HTTP job's request did not complete within its timeout of {JobTimeout.Format(job.Timeout)}, so it was cancelled.",
                exception);
        }
    }

    private async Task<HttpJobResponse> SendAsync(HttpRequestJob job, JobContext ctx, CancellationToken ct)
    {
        var sensitive = HttpJobMasking.SensitiveNames(job);
        try
        {
            return await outbound.SendAsync(
                job.ClientName,
                new HttpMethod(job.Method.ToUpperInvariant()),
                job.Url,
                job.Body is not null,
                keepsRequest: false,
                (method, url, sendsBody) => CreateRequest(job, method, url, sendsBody),
                (response, token) => JudgeAsync(job, ctx, response, sensitive, token),
                ct).ConfigureAwait(false);
        }
        catch (OutboundRequestRefusedException refused) when (refused is { Rule: { } rule, Host: { } host })
        {
            BellhopLog.OutboundRequestRefused(logger, ctx.JobId, ctx.JobName, rule, host);
            throw;
        }
    }

    private static HttpRequestMessage CreateRequest(HttpRequestJob job, HttpMethod method, Uri url, bool sendsBody)
    {
        var request = new HttpRequestMessage(method, url);
        if (sendsBody && job.Body is { } body)
        {
            var content = new StringContent(body, Encoding.UTF8);
            if (job.ContentType is { } contentType)
            {
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }

            request.Content = content;
        }

        // The rules checked every name and value, so they are added as written. A header that describes the body goes
        // with the body, and is left out once a redirect drops the body.
        foreach (var (name, value) in job.Headers)
        {
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                request.Content?.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return request;
    }

    private async Task<HttpJobResponse> JudgeAsync(
        HttpRequestJob job, JobContext ctx, HttpResponseMessage response, IReadOnlySet<string> sensitive, CancellationToken ct)
    {
        var predicate = job.SuccessPredicate;

        // One byte past the limit tells a body at the limit from a longer one.
        var readLimit = (predicate is null ? job.ResponseCaptureLimit : HttpRequestJob.MaxResponseBodySize) + 1;
        var capture = await HttpResponseCapture.ReadAsync(response, readLimit, sensitive, ct).ConfigureAwait(false);
        var stored = capture.ToResponse(job.ResponseCaptureLimit);
        var failure = !IsAccepted(capture.StatusCode, job.AcceptedStatusCodes)
            ? $"The response status {capture.StatusCode} is not one the job accepts ({DescribeAccepted(job.AcceptedStatusCodes)})."
            : predicate is null ? null
            : capture.Length > HttpRequestJob.MaxResponseBodySize
                ? $"The response body is longer than {HttpRequestJob.MaxResponseBodySize} bytes, so the job's success predicate could not be judged."
            : !predicate.HoldsFor(capture.Text()) ? "The response body does not satisfy the job's success predicate."
            : null;
        if (failure is null)
        {
            return stored;
        }

        // Stored with the attempt's failure, so the response of the last failed attempt stays with the job.
        ctx.Parameters.Set(HttpRequestJob.FailedResponseParameter, WithinResultSizeLimit(stored));
        throw new HttpRequestJobException(capture.StatusCode, failure);
    }

    // A parameter is stored with the attempt's outcome, which a store must take; the body is what can make it large.
    private HttpJobResponse WithinResultSizeLimit(HttpJobResponse response)
    {
        string? json;
        try
        {
            json = serializer.Serialize(response, typeof(HttpJobResponse));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Setting the parameter writes it again, and reports the failure as for any value it cannot write.
            return response;
        }

        return json is null || Encoding.UTF8.GetByteCount(json) <= options.Value.ResultSizeLimit
            ? response
            : new HttpJobResponse { StatusCode = response.StatusCode, Headers = response.Headers, Body = string.Empty, BodyTruncated = true };
    }

    private static bool IsAccepted(int status, IReadOnlyList<int> accepted) =>
        accepted.Count == 0 ? status is >= 200 and <= 299 : accepted.Contains(status);

    private static string DescribeAccepted(IReadOnlyList<int> accepted) =>
        accepted.Count == 0 ? "any 2xx" : string.Join(", ", accepted);
}
