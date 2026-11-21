using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Bellhop.Dashboard;

/// <summary>
/// <c>GET {path}/api/events</c>: the live updates, a Server-Sent Events stream (TECH-89). It sends the overview as
/// soon as it opens, and again each time it changes, checked once per PollInterval.
/// </summary>
/// <remarks>
/// The stream reads the store only while it is open, through the overview's shared read. It ends when the client
/// goes, or when the host stops so the stream does not hold up its shutdown.
/// </remarks>
internal sealed class DashboardEvents(DashboardOverview overview, TimeProvider time, CancellationToken stopping)
{
    public const string ContentType = "text/event-stream";

    /// <summary>
    /// The longest the stream stays silent: a comment then keeps proxies from closing it as idle, and shows the server
    /// a client that went without closing its connection.
    /// </summary>
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    private static readonly byte[] Opened = ": open\n\n"u8.ToArray();
    private static readonly byte[] KeepAlive = ": keep-alive\n\n"u8.ToArray();
    private static readonly byte[] OverviewEvent = "event: overview\ndata: "u8.ToArray();
    private static readonly byte[] EventEnd = "\n\n"u8.ToArray();

    public async Task StreamAsync(HttpContext context)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = ContentType;
        response.Headers.CacheControl = "no-store";
        // Asks nginx-style proxies not to buffer the stream; one that does anyway leaves the page polling.
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        using var ending = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, stopping);
        var ct = ending.Token;
        try
        {
            await WriteAsync(response, Opened, ct).ConfigureAwait(false);
            byte[]? sent = null;
            var lastWrite = time.GetTimestamp();
            while (true)
            {
                byte[]? current = null;
                try
                {
                    current = await overview.GetAsync(ct).ConfigureAwait(false);
                }
                catch (StoreUnavailableException)
                {
                    // Logged by the overview; the page keeps what it showed, and the next check tries again.
                }

                if (current is not null && (sent is null || !current.AsSpan().SequenceEqual(sent)))
                {
                    await WriteAsync(response, [OverviewEvent, current, EventEnd], ct).ConfigureAwait(false);
                    sent = current;
                    lastWrite = time.GetTimestamp();
                }
                else if (time.GetElapsedTime(lastWrite) >= KeepAliveInterval)
                {
                    await WriteAsync(response, KeepAlive, ct).ConfigureAwait(false);
                    lastWrite = time.GetTimestamp();
                }

                await Task.Delay(overview.PollInterval, time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client went or the host is stopping: the stream simply ends.
        }
        catch (IOException) when (context.RequestAborted.IsCancellationRequested)
        {
            // A write to a client that already went.
        }
    }

    private static Task WriteAsync(HttpResponse response, byte[] bytes, CancellationToken ct) => WriteAsync(response, [bytes], ct);

    private static async Task WriteAsync(HttpResponse response, byte[][] parts, CancellationToken ct)
    {
        foreach (var part in parts)
        {
            await response.Body.WriteAsync(part, ct).ConfigureAwait(false);
        }

        await response.Body.FlushAsync(ct).ConfigureAwait(false);
    }
}
