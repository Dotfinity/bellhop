using System.Collections.Immutable;
using System.Text;
using Bellhop.Dashboard.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Bellhop.Dashboard.Streaming;

/// <summary>
/// What every Server-Sent Events stream of the dashboard does around its own events: the response headers, the opening
/// comment, a tick every poll interval that may write events, a keep-alive comment whenever the stream has been silent
/// for <see cref="KeepAliveInterval"/>, and its end.
/// </summary>
/// <remarks>
/// <para>
/// A stream reads the store only while it is open, from its ticks. It ends when the client goes, when the host stops,
/// so the stream does not hold up its shutdown, after <see cref="MaxLifetime"/>, or when a tick says so.
/// </para>
/// <para>
/// The access check runs once, when the stream opens, so a stream must not outlive the grant it was opened with: a
/// viewer who signs out, whose sign-in expires or whose role is removed would otherwise keep receiving events. It ends
/// after <see cref="MaxLifetime"/>, or when the request's authentication ticket or API key expires if that is sooner,
/// and the browser's EventSource reconnects through the check again. A sign-out or a key's revocation is therefore
/// seen at the next reconnect, within <see cref="MaxLifetime"/>.
/// </para>
/// </remarks>
internal sealed class DashboardEventStream(TimeProvider time, CancellationToken stopping)
{
    public const string ContentType = "text/event-stream";

    /// <summary>The longest a stream stays open before its client has to reconnect, and pass the access check again.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The longest a stream stays silent, even while a store read hangs, as the read is then cancelled (where the store
    /// honours its token, as both first-party stores do): a comment then keeps proxies from closing it as idle, and shows
    /// the server a client that went without closing its connection.
    /// </summary>
    public static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

    // The retry field asks the browser to reconnect 2 s after the stream ends, rather than after its own default.
    private static readonly ImmutableArray<byte> _opened = ImmutableArray.Create(": open\nretry: 2000\n\n"u8);
    private static readonly ImmutableArray<byte> _keepAlive = ImmutableArray.Create(": keep-alive\n\n"u8);

    /// <summary>The lines that start an event named <paramref name="name"/>, up to its data, for <see cref="DashboardEventWriter.WriteEventAsync"/>.</summary>
    public static ImmutableArray<byte> EventHeader(string name) => [.. Encoding.UTF8.GetBytes($"event: {name}\ndata: ")];

    /// <summary>
    /// Answers <paramref name="context"/> with a stream and runs it until it ends. Each tick gets the writer and a token
    /// cancelled when the stream ends or, when the tick has not returned by then, when the keep-alive comment is due; the
    /// stream then writes that comment and ticks again a poll interval later. A tick that returns false ends the stream.
    /// </summary>
    /// <remarks>
    /// A tick the keep-alive deadline cancels, or whose store read fails with <see cref="StoreUnavailableException"/>
    /// (which the read has logged), writes nothing more, and the next tick tries again.
    /// </remarks>
    public async Task RunAsync(HttpContext context, TimeSpan pollInterval, Func<DashboardEventWriter, CancellationToken, Task<bool>> tick)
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
        var writer = new DashboardEventWriter(response, time, ct);
        try
        {
            await writer.WriteAsync([_opened.AsMemory()]).ConfigureAwait(false);
            while (true)
            {
                // Written before the tick when it is due, so a tick always has time before the next one is: a tick that
                // started with none would have its reads cancelled at once, and never send an update.
                await KeepAliveIfDueAsync(writer).ConfigureAwait(false);
                if (!await TickAsync(writer, tick, KeepAliveInterval - time.GetElapsedTime(writer.LastWrite), ct).ConfigureAwait(false))
                {
                    break;
                }

                await KeepAliveIfDueAsync(writer).ConfigureAwait(false);
                var untilKeepAlive = KeepAliveInterval - time.GetElapsedTime(writer.LastWrite);
                var wait = pollInterval < untilKeepAlive ? pollInterval : untilKeepAlive;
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

    private Task KeepAliveIfDueAsync(DashboardEventWriter writer) =>
        time.GetElapsedTime(writer.LastWrite) >= KeepAliveInterval ? writer.WriteAsync([_keepAlive.AsMemory()]) : Task.CompletedTask;

    /// <summary>
    /// Runs one tick, which has until the keep-alive is due, <paramref name="untilKeepAlive"/>, always more than zero;
    /// false when it ends the stream.
    /// </summary>
    /// <remarks>
    /// The deadline cancels the tick's token, and the stream waits for the tick to end: the keep-alive is written in time
    /// only where the store honours its token, as both first-party stores do. A tick is never abandoned, so a stream
    /// never has two reads under way.
    /// </remarks>
    private async Task<bool> TickAsync(
        DashboardEventWriter writer,
        Func<DashboardEventWriter, CancellationToken, Task<bool>> tick,
        TimeSpan untilKeepAlive,
        CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(untilKeepAlive, time);
        using var ticking = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            return await tick(writer, ticking.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return true;
        }
        catch (StoreUnavailableException)
        {
            // Logged by the read; the page keeps what it showed, and the next tick tries again.
            return true;
        }
    }

    private TimeSpan Lifetime(HttpContext context)
    {
        var ticketExpires = context.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties?.ExpiresUtc;
        var keyExpires = context.Features.Get<DashboardAccess>()?.ExpiresAt;
        var expires = keyExpires is null || (ticketExpires is not null && ticketExpires < keyExpires) ? ticketExpires : keyExpires;
        if (expires is null)
        {
            return MaxLifetime;
        }

        var untilExpiry = expires.Value - time.GetUtcNow();
        return untilExpiry <= TimeSpan.Zero ? TimeSpan.Zero : untilExpiry < MaxLifetime ? untilExpiry : MaxLifetime;
    }
}
