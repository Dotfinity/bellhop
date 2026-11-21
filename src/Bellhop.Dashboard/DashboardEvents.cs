using System.Collections.Immutable;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Bellhop.Dashboard;

/// <summary>
/// <c>GET {path}/api/events</c>: the live updates, a Server-Sent Events stream. It sends the overview as soon as it
/// can read it, and again each time it changes, checked once per PollInterval.
/// </summary>
/// <remarks>
/// <para>
/// The stream reads the store only while it is open, through the overview's shared read. It ends when the client goes,
/// when the host stops, so the stream does not hold up its shutdown, and after <see cref="MaxLifetime"/>.
/// </para>
/// <para>
/// The access check runs once, when the stream opens, so a stream must not outlive the grant it was opened with: a
/// viewer who signs out, whose sign-in expires or whose role is removed would otherwise keep receiving the overview.
/// It ends after <see cref="MaxLifetime"/>, or when the request's authentication ticket expires if that is sooner, and
/// the browser's EventSource reconnects through the check again.
/// </para>
/// </remarks>
internal sealed class DashboardEvents(DashboardOverview overview, TimeProvider time, CancellationToken stopping)
{
    public const string ContentType = "text/event-stream";

    /// <summary>The longest a stream stays open before its client has to reconnect, and pass the access check again.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The longest the stream stays silent, even while a store read hangs: a comment then keeps proxies from closing it
    /// as idle, and shows the server a client that went without closing its connection.
    /// </summary>
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    // The retry field asks the browser to reconnect 2 s after the stream ends, rather than after its own default.
    private static readonly ImmutableArray<byte> Opened = ImmutableArray.Create(": open\nretry: 2000\n\n"u8);
    private static readonly ImmutableArray<byte> KeepAlive = ImmutableArray.Create(": keep-alive\n\n"u8);
    private static readonly ImmutableArray<byte> OverviewEvent = ImmutableArray.Create("event: overview\ndata: "u8);
    private static readonly ImmutableArray<byte> EventEnd = ImmutableArray.Create("\n\n"u8);

    public async Task StreamAsync(HttpContext context)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = ContentType;
        response.Headers.CacheControl = "no-store";
        // Asks nginx-style proxies not to buffer the stream; one that does anyway leaves the page polling.
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        using var expiry = new CancellationTokenSource(Lifetime(context), time);
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping, expiry.Token);
        var ct = ending.Token;
        try
        {
            await WriteAsync(response, Opened.AsMemory(), ct).ConfigureAwait(false);
            byte[]? sent = null;
            var lastWrite = time.GetTimestamp();
            while (true)
            {
                var current = await TryReadAsync(KeepAliveInterval - time.GetElapsedTime(lastWrite), ct).ConfigureAwait(false);
                if (current is not null && (sent is null || !current.AsSpan().SequenceEqual(sent)))
                {
                    await WriteAsync(response, [OverviewEvent.AsMemory(), current, EventEnd.AsMemory()], ct).ConfigureAwait(false);
                    sent = current;
                    lastWrite = time.GetTimestamp();
                }
                else if (time.GetElapsedTime(lastWrite) >= KeepAliveInterval)
                {
                    await WriteAsync(response, KeepAlive.AsMemory(), ct).ConfigureAwait(false);
                    lastWrite = time.GetTimestamp();
                }

                var untilKeepAlive = KeepAliveInterval - time.GetElapsedTime(lastWrite);
                var wait = overview.PollInterval < untilKeepAlive ? overview.PollInterval : untilKeepAlive;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, time, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client went, the host is stopping, or the stream reached its lifetime: the stream simply ends.
        }
        catch (IOException)
        {
            // A write to a client that went: nothing is left to tell it.
        }
    }

    private TimeSpan Lifetime(HttpContext context)
    {
        var expires = context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties?.ExpiresUtc;
        if (expires is null)
        {
            return MaxLifetime;
        }

        var untilExpiry = expires.Value - time.GetUtcNow();
        return untilExpiry <= TimeSpan.Zero ? TimeSpan.Zero : untilExpiry < MaxLifetime ? untilExpiry : MaxLifetime;
    }

    /// <summary>The overview, or null when the store cannot be read or the read takes longer than <paramref name="timeout"/>.</summary>
    private async Task<byte[]?> TryReadAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            // The shared read carries on for the other requests when this one stops waiting for it.
            return await overview.GetAsync(ct).WaitAsync(timeout > TimeSpan.Zero ? timeout : TimeSpan.Zero, time, ct).ConfigureAwait(false);
        }
        catch (StoreUnavailableException)
        {
            // Logged by the overview; the page keeps what it showed, and the next check tries again.
            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private static Task WriteAsync(HttpResponse response, ReadOnlyMemory<byte> bytes, CancellationToken ct) => WriteAsync(response, [bytes], ct);

    private static async Task WriteAsync(HttpResponse response, ReadOnlyMemory<byte>[] parts, CancellationToken ct)
    {
        foreach (var part in parts)
        {
            await response.Body.WriteAsync(part, ct).ConfigureAwait(false);
        }

        await response.Body.FlushAsync(ct).ConfigureAwait(false);
    }
}
