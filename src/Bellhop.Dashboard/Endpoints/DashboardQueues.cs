using System.Collections.Immutable;
using Bellhop.Dashboard.Actions;
using Bellhop.Queues;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The JSON API's queues: each with its depth and settings, read from the store as <see cref="DashboardStoreReads"/>
/// says, and the pause and resume actions, through the registered <see cref="IQueueManager"/>, else Bellhop's own.
/// </summary>
internal sealed class DashboardQueues(DashboardStoreReads reads, DashboardActions actions)
{
    /// <summary>The most queues one page of the list holds.</summary>
    public const int PageSize = 100;

    /// <summary>Every query parameter the list read takes, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> ListParameters = ["after"];

    private static readonly ImmutableArray<string> _queueOnly = ["queue"];

    /// <summary>
    /// <c>GET {path}/api/queues</c>: a page of the queues with an enqueued job or a stored setting, ascending by name, so
    /// a paused queue with no jobs is listed and can be resumed, and the maintenance pause.
    /// </summary>
    public async Task WriteListAsync(HttpContext context)
    {
        if (FindPageProblem(context.Request.QueryString.Value, out var after) is { } problem)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, problem).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            // One more than the page holds, which says whether another page follows.
            var queues = await reads.ReadAsync(
                async c => await store.GetQueuesAsync(after, PageSize + 1, c).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned nothing from GetQueuesAsync."),
                ct).ConfigureAwait(false);
            var controls = await reads.ReadAsync(
                async c => await store.GetProcessingControlsAsync(c).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned nothing from GetProcessingControlsAsync."),
                ct).ConfigureAwait(false);

            var shown = queues.Take(PageSize).ToList();
            await reads.RespondAsync(context, writer =>
            {
                writer.WriteStartObject();
                writer.WriteBoolean("maintenanceOn", controls.MaintenanceOn);
                writer.WriteStartArray("queues");
                foreach (var queue in shown)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", queue.Name);
                    writer.WriteNumber("depth", queue.Depth);
                    writer.WriteBoolean("paused", queue.IsPaused);
                    if (queue.ConcurrencyLimit is { } limit)
                    {
                        writer.WriteNumber("concurrencyLimit", limit);
                    }
                    else
                    {
                        writer.WriteNull("concurrencyLimit");
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                if (queues.Count > PageSize)
                {
                    writer.WriteString("next", shown[^1].Name);
                }
                else
                {
                    writer.WriteNull("next");
                }

                writer.WriteEndObject();
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary><c>POST {path}/api/queues/pause</c>.</summary>
    public Task PauseAsync(HttpContext context) =>
        actions.RunAsync(context, "pause queue", _queueOnly, values =>
            FindQueueProblem(values, out var queue) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(queue), async (_, ct) => DashboardActionResult.Changed(
                    await actions.Queues.PauseAsync(queue, ct).ConfigureAwait(false), "paused", "already paused")));

    /// <summary><c>POST {path}/api/queues/resume</c>.</summary>
    public Task ResumeAsync(HttpContext context) =>
        actions.RunAsync(context, "resume queue", _queueOnly, values =>
            FindQueueProblem(values, out var queue) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(queue), async (_, ct) => DashboardActionResult.Changed(
                    await actions.Queues.ResumeAsync(queue, ct).ConfigureAwait(false), "resumed", "already active")));

    private static string Target(string queue) => $"queue {DashboardActions.Quote(queue)}";

    private static string? FindPageProblem(string? queryString, out string? after)
    {
        after = null;
        if (DashboardQuery.FindProblem(queryString, ListParameters, "the queues list", out var values) is { } problem)
        {
            return problem;
        }

        after = values.GetValueOrDefault("after");
        return after is not null && NewJob.FindIdentifierProblem(after, NewJob.MaxQueueLength) is { } afterProblem
            ? $"The query parameter after is not a queue name. {afterProblem}"
            : null;
    }

    private static string? FindQueueProblem(IReadOnlyDictionary<string, string> values, out string queue)
    {
        if (!values.TryGetValue("queue", out var given))
        {
            queue = string.Empty;
            return "The body has no queue; give the queue's name.";
        }

        queue = given;
        return NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } problem
            ? $"The body's queue is not a queue name a store keeps. {problem}"
            : null;
    }
}
