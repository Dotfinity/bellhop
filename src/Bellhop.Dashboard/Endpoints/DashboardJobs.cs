using System.Diagnostics.CodeAnalysis;
using Bellhop.Dashboard.JobLinks;
using Bellhop.Dashboard.Views;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>The JSON API's jobs list and job detail, read from the store as <see cref="DashboardStoreReads"/> says.</summary>
/// <remarks>
/// A job's [Sensitive] payload values are masked by the mask of the job type this node registers for its stored name or
/// alias. The dashboard cannot know the type of a name this node does not register, so it shows such a job as stored: a
/// node that serves the dashboard should register the job types it shows.
/// </remarks>
internal sealed class DashboardJobs(DashboardStoreReads reads, JobRegistry jobs, PayloadMasks masks, JobLinks.JobLinks links)
{
    public const string IdParameter = "id";

    /// <summary>The most children a job's detail lists.</summary>
    public const int MaxChildren = 50;

    /// <summary>The 404 detail, the same whether the id is malformed or names no stored job, so it tells nothing apart.</summary>
    public const string UnknownJob = "No job with this id is stored: it never existed, or it was deleted or removed by retention.";

    /// <summary><c>GET {path}/api/jobs</c>.</summary>
    public async Task WriteListAsync(HttpContext context)
    {
        if (!JobListRequest.TryParse(context.Request.QueryString.Value, jobs, out var request, out var problem))
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, problem).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            // One more than the page holds, which says whether another page follows.
            var page = new JobIndexPage(request.Limit + 1, request.After);
            var found = await reads.ReadAsync(ct => QueryAsync(store, request.Query, page, ct), ct).ConfigureAwait(false);
            await reads.RespondAsync(context, writer => JobJson.WriteList(writer, found, request.Limit)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary><c>GET {path}/api/jobs/{id}</c>.</summary>
    public async Task WriteJobAsync(HttpContext context)
    {
        if (!TryGetId(context, out var id))
        {
            await NotFoundAsync(context).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            if (await ReadAsync(store, id, ct).ConfigureAwait(false) is not { } view)
            {
                await NotFoundAsync(context).ConfigureAwait(false);
                return;
            }

            var texts = MaskingOf(view.Job);
            var link = LinkOf(view.Job, texts);
            await reads.RespondAsync(context, writer => JobJson.WriteDetail(writer, view, MaxChildren, texts, link, withLog: true)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>The job id the request's route names; false when it names none a job can have.</summary>
    public static bool TryGetId(HttpContext context, [NotNullWhen(true)] out JobId? id)
    {
        id = null;
        return context.Request.RouteValues[IdParameter] is string text && JobId.TryCreate(text, out id);
    }

    /// <summary>What a job's detail shows, read through the dashboard's reads; null when no such job is stored.</summary>
    /// <exception cref="StoreUnavailableException">The store could not be read; the failure is logged.</exception>
    public async Task<JobView?> ReadAsync(IJobStore store, JobId id, CancellationToken ct)
    {
        var job = await reads.ReadAsync(ct => store.GetJobAsync(id, ct), ct).ConfigureAwait(false);

        // The job can be deleted or removed by retention between the reads.
        var history = job is null ? null : await reads.ReadAsync(ct => store.GetJobHistoryAsync(id, ct), ct).ConfigureAwait(false);
        var log = history is null ? null : await reads.ReadAsync(ct => store.GetJobLogAsync(id, ct), ct).ConfigureAwait(false);
        if (job is null || history is null || log is null)
        {
            return null;
        }

        var children = await reads.ReadAsync(
            ct => QueryAsync(store, new JobQuery(parentId: id), new JobIndexPage(MaxChildren + 1), ct), ct).ConfigureAwait(false);
        var parent = job.ParentId is { } parentId ? await reads.ReadAsync(ct => store.GetJobAsync(parentId, ct), ct).ConfigureAwait(false) : null;
        var batch = job.BatchId is { } batchId ? await reads.ReadAsync(ct => store.GetBatchAsync(batchId, ct), ct).ConfigureAwait(false) : null;
        return new JobView(job, history, log, children, parent, batch);
    }

    /// <summary>How the dashboard shows the job's payload and free texts, by the mask of the type this node registers for it.</summary>
    public JobMasking MaskingOf(JobInfo job) => JobMasking.For(job, MaskFor(job));

    /// <summary>The job's link, computed from its payload, which never changes; null when it has none or none can be shown.</summary>
    public ShownJobLink? LinkOf(JobInfo job, JobMasking texts) => links.For(job, texts);

    /// <summary>The 404 of a malformed id or one that names no stored job.</summary>
    public static Task NotFoundAsync(HttpContext context) =>
        DashboardResponses.ProblemAsync(context, StatusCodes.Status404NotFound, UnknownJob);

    // An HTTP job's payload has masking of its own, by its job name.
    private PayloadMask MaskFor(JobInfo job) =>
        job.Name != HttpRequestJob.JobName && jobs.TryResolve(job.Name, out var registration) ? masks.For(registration.JobType) : PayloadMask.None;

    private static async Task<IReadOnlyList<JobSummary>> QueryAsync(IJobStore store, JobQuery query, JobIndexPage page, CancellationToken ct) =>
        await store.QueryJobsAsync(query, page, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned no list from QueryJobsAsync.");
}
