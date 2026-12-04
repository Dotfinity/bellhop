using Bellhop.Dashboard.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Bellhop.Dashboard.Streaming;

/// <summary>
/// <c>GET {path}/api/jobs/{id}/events</c>: one job's live updates, a Server-Sent Events stream of its detail and its
/// captured log as <see cref="JobStreamUpdates"/> sends them, read again once per PollInterval.
/// </summary>
/// <remarks>
/// <para>
/// The job is read before the stream opens, so an id the detail does not show gets the detail's answer: 404 for a
/// malformed or unknown id or another namespace's, 503 when the store cannot be read. The job's masking and its link
/// are worked out from that read, once, as its payload never changes.
/// </para>
/// <para>
/// The log is read again in full on every tick, as the store has no read of only the lines after a given one; only the
/// lines the page does not have go on the wire. The stream ends when the job is no longer stored, so a reconnect gets
/// the 404, when the dashboard cannot write what the store returned, so a reconnect gets the detail's 500, and as every
/// <see cref="DashboardEventStream"/> does.
/// </para>
/// </remarks>
internal sealed class DashboardJobEvents(DashboardJobs jobs, DashboardStoreReads reads, DashboardEventStream streams, IOptions<BellhopOptions> options)
{
    public async Task StreamAsync(HttpContext context)
    {
        if (!DashboardJobs.TryGetId(context, out var id))
        {
            await DashboardJobs.NotFoundAsync(context).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            if (await jobs.ReadAsync(store, id, ct).ConfigureAwait(false) is not { } view)
            {
                await DashboardJobs.NotFoundAsync(context).ConfigureAwait(false);
                return;
            }

            var texts = jobs.MaskingOf(view.Job);
            var updates = new JobStreamUpdates(texts, jobs.LinkOf(view.Job, texts), reads);
            var pending = updates.Next(view);
            if (pending is null)
            {
                await DashboardStoreReads.WriteFailedAsync(context).ConfigureAwait(false);
                return;
            }

            await streams.RunAsync(context, options.Value.PollInterval, async (writer, tickCt) =>
            {
                // The first tick sends what the read before the stream opened found.
                var events = pending;
                pending = null;
                if (events is null)
                {
                    var current = await jobs.ReadAsync(reads.CurrentStore(), id, tickCt).ConfigureAwait(false);
                    events = current is null ? null : updates.Next(current);
                    if (events is null)
                    {
                        return false;
                    }
                }

                foreach (var (header, data) in events)
                {
                    await writer.WriteEventAsync(header, data).ConfigureAwait(false);
                }

                return true;
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
}
