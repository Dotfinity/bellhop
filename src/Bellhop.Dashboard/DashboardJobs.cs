using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard;

/// <summary>
/// The JSON API's jobs list and job detail. The store is read only for a request, never in the background, so a
/// dashboard nobody views adds no store load.
/// </summary>
/// <remarks>
/// A store that cannot be read answers 503, and its exception goes only to the log: it can name the database, its
/// host or a query, which a viewer has no business seeing.
/// </remarks>
internal sealed class DashboardJobs(string path, NodeStore node, JobRegistry jobs, TimeProvider time, ILogger logger)
{
    public const string IdParameter = "id";

    /// <summary>The most children a job's detail lists.</summary>
    public const int MaxChildren = 50;

    /// <summary>The 404 detail, the same whether the id is malformed or names no stored job, so it tells nothing apart.</summary>
    public const string UnknownJob = "No job with this id is stored: it never existed, or it was deleted or removed by retention.";

    private readonly string _display = DashboardPath.Display(path);
    private readonly Lock _gate = new();

    // Requests read concurrently, so the streak is shared under the lock.
    private readonly FailureStreak _failures = new(time);

    /// <summary><c>GET {path}/api/jobs</c>.</summary>
    public async Task WriteListAsync(HttpContext context)
    {
        if (!JobListRequest.TryParse(context.Request.QueryString.Value, jobs, out var request, out var problem))
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, problem).ConfigureAwait(false);
            return;
        }

        await ServeAsync(context, async (store, ct) =>
        {
            // One more than the page holds, which says whether another page follows.
            var page = new JobIndexPage(request.Limit + 1, request.After);
            var found = await ReadAsync(ct => QueryAsync(store, request.Query, page, ct), ct).ConfigureAwait(false);
            await DashboardResponses.JsonAsync(context, writer => JobJson.WriteList(writer, found, request.Limit)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary><c>GET {path}/api/jobs/{id}</c>.</summary>
    public async Task WriteJobAsync(HttpContext context)
    {
        if (context.Request.RouteValues[IdParameter] is not string text || !JobId.TryCreate(text, out var id))
        {
            await NotFoundAsync(context).ConfigureAwait(false);
            return;
        }

        await ServeAsync(context, async (store, ct) =>
        {
            var job = await ReadAsync(ct => store.GetJobAsync(id, ct), ct).ConfigureAwait(false);

            // The job can be deleted or removed by retention between the reads.
            var history = job is null ? null : await ReadAsync(ct => store.GetJobHistoryAsync(id, ct), ct).ConfigureAwait(false);
            if (job is null || history is null)
            {
                await NotFoundAsync(context).ConfigureAwait(false);
                return;
            }

            var children = await ReadAsync(
                ct => QueryAsync(store, new JobQuery(parentId: id), new JobIndexPage(MaxChildren + 1), ct), ct).ConfigureAwait(false);
            await DashboardResponses.JsonAsync(context, writer => JobJson.WriteDetail(writer, job, history, children, MaxChildren))
                .ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private static Task NotFoundAsync(HttpContext context) =>
        DashboardResponses.ProblemAsync(context, StatusCodes.Status404NotFound, UnknownJob);

    private static async Task<IReadOnlyList<JobInfo>> QueryAsync(IJobStore store, JobQuery query, JobIndexPage page, CancellationToken ct) =>
        await store.QueryJobsAsync(query, page, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned no list from QueryJobsAsync.");

    private async Task ServeAsync(HttpContext context, Func<IJobStore, CancellationToken, Task> serve)
    {
        var ct = context.RequestAborted;
        try
        {
            var store = node.Current ?? throw new StoreUnavailableException("The Bellhop node is not running.", null);
            await serve(store, ct).ConfigureAwait(false);
        }
        catch (StoreUnavailableException exception)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status503ServiceUnavailable, exception.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client went: nobody is left to answer.
        }
    }

    /// <exception cref="StoreUnavailableException">The store could not be read; the failure is logged.</exception>
    private async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        T value;
        try
        {
            value = await read(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Failed(exception);
            throw new StoreUnavailableException("The store could not be read.", exception);
        }

        Succeeded();
        return value;
    }

    private void Failed(Exception exception)
    {
        bool warn;
        int failedReads;
        lock (_gate)
        {
            warn = _failures.Failed();
            failedReads = _failures.Count;
        }

        if (warn)
        {
            DashboardLog.JobsReadFailed(logger, _display, failedReads, exception);
        }
        else
        {
            DashboardLog.JobsReadStillFailing(logger, _display, failedReads, exception);
        }
    }

    private void Succeeded()
    {
        int failedReads;
        lock (_gate)
        {
            failedReads = _failures.Succeeded();
        }

        if (failedReads > 0)
        {
            DashboardLog.JobsReadRecovered(logger, _display, failedReads);
        }
    }
}
