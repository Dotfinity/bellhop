using System.Collections.Immutable;
using Bellhop.Queues;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;

namespace Bellhop.Dashboard;

/// <summary>
/// The JSON API's queues: each with its depth and settings, read from the store as <see cref="DashboardStoreReads"/>
/// says, and the pause and resume actions, through the registered <see cref="IQueueManager"/>.
/// </summary>
internal sealed class DashboardQueues(DashboardStoreReads reads, DashboardActions actions)
{
    private static readonly ImmutableArray<string> QueueOnly = ["queue"];

    /// <summary>
    /// <c>GET {path}/api/queues</c>: every queue with an enqueued job or a stored setting, ordered by name, so a paused
    /// queue with no jobs is listed and can be resumed.
    /// </summary>
    public Task WriteListAsync(HttpContext context) =>
        reads.ServeAsync(context, async (store, ct) =>
        {
            var depths = await reads.ReadAsync(
                async ct => await store.GetQueueDepthsAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned no depths from GetQueueDepthsAsync."),
                ct).ConfigureAwait(false);
            var controls = await reads.ReadAsync(
                async ct => await store.GetProcessingControlsAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned nothing from GetProcessingControlsAsync."),
                ct).ConfigureAwait(false);

            var settings = new Dictionary<string, QueueSettings>(StringComparer.Ordinal);
            foreach (var queue in controls.Queues ?? [])
            {
                if (queue?.Name is { } name)
                {
                    settings.TryAdd(name, queue);
                }
            }

            var names = depths.Keys.Union(settings.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            await reads.RespondAsync(context, writer =>
            {
                writer.WriteStartObject();
                writer.WriteBoolean("maintenanceOn", controls.MaintenanceOn);
                writer.WriteStartArray("queues");
                foreach (var name in names)
                {
                    var setting = settings.GetValueOrDefault(name);
                    writer.WriteStartObject();
                    writer.WriteString("name", name);
                    writer.WriteNumber("depth", depths.GetValueOrDefault(name));
                    writer.WriteBoolean("paused", setting?.IsPaused ?? false);
                    if (setting?.ConcurrencyLimit is { } limit)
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
                writer.WriteEndObject();
            }).ConfigureAwait(false);
        });

    /// <summary><c>POST {path}/api/queues/pause</c>.</summary>
    public Task PauseAsync(HttpContext context) =>
        actions.RunAsync(context, "pause queue", QueueOnly, values =>
            FindQueueProblem(values, out var queue) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(queue), async (_, ct) => DashboardActionResult.Changed(
                    await actions.Require<IQueueManager>().PauseAsync(queue, ct).ConfigureAwait(false), "paused", "already paused")));

    /// <summary><c>POST {path}/api/queues/resume</c>.</summary>
    public Task ResumeAsync(HttpContext context) =>
        actions.RunAsync(context, "resume queue", QueueOnly, values =>
            FindQueueProblem(values, out var queue) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(queue), async (_, ct) => DashboardActionResult.Changed(
                    await actions.Require<IQueueManager>().ResumeAsync(queue, ct).ConfigureAwait(false), "resumed", "already active")));

    private static string Target(string queue) => $"queue {DashboardActions.Quote(queue)}";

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
