using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Logging;
using Bellhop.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Http;

/// <summary>
/// Runs an <see cref="HttpRequestJob"/>: checks the stored payload again, refuses a destination the outbound rules do
/// not allow, sends the request through the named HttpClient, follows same-host redirects up to MaxRedirects, and judges
/// the response.
/// </summary>
internal sealed class HttpRequestJobHandler(
    IHttpClientFactory clientFactory,
    IOptions<HttpJobClients> clients,
    DestinationGuard guard,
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
        using var client = clientFactory.CreateClient(job.ClientName);

        // The job's timeout covers the whole exchange; the client's own would cut it short at its 100-second default.
        client.Timeout = Timeout.InfiniteTimeSpan;

        var maxRedirects = options.Value.MaxRedirects;
        var sensitive = HttpJobMasking.SensitiveNames(job);
        var url = job.Url;
        var method = new HttpMethod(job.Method.ToUpperInvariant());
        var sendsBody = job.Body is not null;
        for (var redirects = 0; ; redirects++)
        {
            // The registration's own hosts first, as they need no resolution; the allowlist must permit the host too.
            if ((clients.Value.Check(job.ClientName, url) ?? await guard.CheckAsync(url, ct).ConfigureAwait(false)) is { } refusal)
            {
                BellhopLog.OutboundRequestRefused(logger, ctx.JobId, ctx.JobName, refusal.Rule, refusal.Host);
                throw refusal.ToException();
            }

            using var request = CreateRequest(job, method, url, sendsBody);
            using var response = await SendGuardedAsync(client, request, ctx, ct).ConfigureAwait(false);
            if (redirects < maxRedirects && FindRedirect(url, response) is { } next)
            {
                (method, sendsBody) = Redirected(response.StatusCode, method, sendsBody);
                url = next;
                continue;
            }

            return await JudgeAsync(job, ctx, response, sensitive, ct).ConfigureAwait(false);
        }
    }

    // The guard that checks the connection refuses inside the handler, which wraps its refusal: unwrapped, the job is
    // dead-lettered as for a refusal before the request, and never taken for a timeout or a transport failure.
    private async Task<HttpResponseMessage> SendGuardedAsync(HttpClient client, HttpRequestMessage request, JobContext ctx, CancellationToken ct)
    {
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (FindRefusal(exception.InnerException) is { Rule: { } rule, Host: { } host } refused)
        {
            BellhopLog.OutboundRequestRefused(logger, ctx.JobId, ctx.JobName, rule, host);
            ExceptionDispatchInfo.Throw(refused);
            throw;
        }
    }

    private static OutboundRequestRefusedException? FindRefusal(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is OutboundRequestRefusedException refused)
            {
                return refused;
            }
        }

        return null;
    }

    private static HttpRequestMessage CreateRequest(HttpRequestJob job, HttpMethod method, Uri url, bool sendsBody)
    {
        var request = new HttpRequestMessage(method, url);
        request.Options.Set(DestinationGuard.JobRequest, true);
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

    /// <summary>
    /// Where a redirect response sends the request, when Bellhop may follow it: a 301, 302, 303, 307 or 308 with a
    /// Location on the same scheme, host and port, without user information. Null makes the response the answer.
    /// </summary>
    private static Uri? FindRedirect(Uri current, HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            || response.Headers.Location is not { } location)
        {
            return null;
        }

        if (!Uri.TryCreate(current, location, out var target) || !target.IsAbsoluteUri || target.UserInfo.Length > 0)
        {
            return null;
        }

        var sameHost = string.Equals(target.Scheme, current.Scheme, StringComparison.Ordinal)
            && target.Port == current.Port
            && string.Equals(OutboundAllowlist.Canonical(target, out _), OutboundAllowlist.Canonical(current, out _), StringComparison.Ordinal);
        return sameHost ? target : null;
    }

    // As browsers and HttpClient do: 303, and 301 or 302 after a POST, continue as a body-less GET; 307 and 308 repeat
    // the request as it was.
    private static (HttpMethod Method, bool SendsBody) Redirected(HttpStatusCode status, HttpMethod method, bool sendsBody) => status switch
    {
        HttpStatusCode.SeeOther when method != HttpMethod.Head => (HttpMethod.Get, false),
        HttpStatusCode.MovedPermanently or HttpStatusCode.Found when method == HttpMethod.Post => (HttpMethod.Get, false),
        _ => (method, sendsBody),
    };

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
