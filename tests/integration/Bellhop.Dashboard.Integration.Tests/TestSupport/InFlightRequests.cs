using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// The requests a host is serving, counted by a middleware in front of the dashboard, and the last event stream's
/// context (the overview's or a job's), so a test can tell when the server has seen a stream end or abort its connection.
/// </summary>
internal sealed class InFlightRequests
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public HttpContext? Stream { get; private set; }

    public async Task CountAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path.Value!.EndsWith("/events", StringComparison.Ordinal))
        {
            Stream = context;
        }

        Interlocked.Increment(ref _count);
        try
        {
            await next(context);
        }
        finally
        {
            Interlocked.Decrement(ref _count);
        }
    }
}
