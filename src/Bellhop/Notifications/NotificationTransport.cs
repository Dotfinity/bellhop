using System.Globalization;
using System.Net.Http.Headers;
using Bellhop.Hosting;
using Bellhop.Http;
using Bellhop.Logging;
using Microsoft.Extensions.Logging;

namespace Bellhop.Notifications;

/// <summary>
/// Makes one attempt to send a delivery through its channel and judges the answer. A webhook channel posts through
/// <see cref="OutboundHttp"/>, under the outbound rules of HTTP jobs, and is accepted with any 2xx within
/// <see cref="RequestTimeout"/>; the Logger channel writes one Critical entry.
/// </summary>
/// <remarks>
/// A failure becomes a reason Bellhop writes itself, naming at most the channel's host: never the URL, a header, the
/// response body or an exception's message, any of which may carry the URL or a secret. Thread-safe.
/// </remarks>
internal sealed class NotificationTransport(OutboundHttp outbound, ILoggerFactory loggers, TimeProvider time)
{
    /// <summary>The logger category of the Logger channel's entries.</summary>
    public const string AlertCategory = "Bellhop.Notifications";

    /// <summary>How long a webhook has to answer, over the whole exchange, redirects included.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger _alerts = loggers.CreateLogger(AlertCategory);

    /// <summary>Sends the delivery's message through the channel once.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="rule">The delivery's rule, whose template renders the message.</param>
    /// <param name="delivery">The delivery.</param>
    /// <param name="attempt">The attempt this is, from 1.</param>
    /// <param name="ct">The node's stop.</param>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<NotificationAttemptResult> SendAsync(
        NotificationChannel channel, NotificationRule rule, NotificationDelivery delivery, int attempt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(delivery);
        if (channel.Type is NotificationChannelType.Logger)
        {
            return Log(rule, delivery);
        }

        var body = channel.Type switch
        {
            NotificationChannelType.Slack => NotificationBodies.Slack(rule, delivery),
            NotificationChannelType.Teams => NotificationBodies.Teams(rule, delivery),
            _ => NotificationBodies.Webhook(rule, delivery, attempt),
        };
        var host = channel.Host ?? "(none)";
        using var timeout = new CancellationTokenSource(RequestTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            var status = await outbound.SendAsync(
                channel.ClientName,
                HttpMethod.Post,
                channel.Url!,
                sendsBody: true,

                // A webhook redirected into a body-less GET would be answered without the message, so the 3xx is the answer.
                keepsRequest: true,
                (method, url, sendsBody) => CreateRequest(method, url, sendsBody ? body : null),
                static (response, _) => Task.FromResult((int)response.StatusCode),
                linked.Token).ConfigureAwait(false);
            return Judge(status);
        }
        catch (OutboundRequestRefusedException refused)
        {
            // Its message names the rule and the host only.
            return NotificationAttemptResult.Refused(refused.Message);
        }
        catch (Exception exception) when (
            exception is OperationCanceledException or IOException or HttpRequestException &&
            timeout.IsCancellationRequested &&
            !ct.IsCancellationRequested)
        {
            return NotificationAttemptResult.Rejected(
                $"The channel did not answer within {RequestTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s.");
        }
        catch (HttpRequestException exception) when (!ct.IsCancellationRequested)
        {
            return NotificationAttemptResult.Rejected($"The channel's host {host} could not be reached ({exception.HttpRequestError}).");
        }
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            // An exception's message may hold the URL, so only its type is kept.
            return NotificationAttemptResult.Rejected($"Sending to the channel's host {host} failed with {exception.GetType().Name}.");
        }
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, Uri url, byte[]? body)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue(NotificationBodies.MediaType) { CharSet = "utf-8" };
            request.Content = content;
        }

        return request;
    }

    private static NotificationAttemptResult Judge(int status) => status switch
    {
        >= 200 and <= 299 => NotificationAttemptResult.Accepted,
        >= 300 and <= 399 => NotificationAttemptResult.Rejected(
            $"The channel answered {status}, a redirect Bellhop did not follow: it follows at most MaxRedirects redirects, and " +
            "only to the same scheme, host and port, never one that would drop the message by turning the POST into a GET."),
        _ => NotificationAttemptResult.Rejected($"The channel answered {status}."),
    };

    private NotificationAttemptResult Log(NotificationRule rule, NotificationDelivery delivery)
    {
        var message = NotificationMessage.Render(rule, delivery, static value => value);
        var ruleName = ConfigurationText.Escape(delivery.Rule);
        var subject = ConfigurationText.Escape(delivery.Subject);
        try
        {
            BellhopLog.NotificationAlert(_alerts, delivery.Id, ruleName, subject, message);
            return NotificationAttemptResult.Accepted;
        }
        catch (Exception exception)
        {
            return NotificationAttemptResult.Rejected($"The logger threw {exception.GetType().Name}, so the alert may not have been written.");
        }
    }
}
