using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.Launches;
using Bellhop.Dashboard.Security;
using Bellhop.Dashboard.Streaming;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The JSON API the dashboard's UI is built on, under <c>{dashboard path}/api</c>. It is a public contract: every
/// endpoint is described in the embedded OpenAPI document, which it serves at <c>/api/openapi.json</c>.
/// </summary>
internal static class DashboardApi
{
    public const string Prefix = "/api";
    public const string DocumentRoute = Prefix + "/openapi.json";
    private const string _documentResource = "Bellhop.Dashboard.openapi.json";

    public static void Map(MappedDashboard dashboard)
    {
        var endpoints = dashboard.Endpoints;
        endpoints.Map(HttpMethods.Get, Prefix + "/access", DashboardPermission.View, context => WriteAccessAsync(context, dashboard));
        endpoints.Map(HttpMethods.Get, DocumentRoute, DashboardPermission.View, context => WriteDocumentAsync(context, dashboard.Path));

        var services = dashboard.Services;
        var time = services.GetRequiredService<TimeProvider>();
        var stopping = services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
        var overview = new DashboardOverview(
            dashboard.Path,
            services.GetRequiredService<NodeStore>(),
            time,
            services.GetRequiredService<IOptions<BellhopOptions>>(),
            services.GetRequiredService<ILoggerFactory>().CreateLogger(MappedDashboard.LogCategory),
            stopping);
        var streams = new DashboardEventStream(time, stopping);
        var events = new DashboardEvents(overview, streams);
        var node = services.GetRequiredService<NodeStore>();
        var registry = services.GetRequiredService<JobRegistry>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(MappedDashboard.LogCategory);
        var reads = dashboard.Reads;
        var actions = new DashboardActions(reads, node, services, logger);
        var links = new JobLinks.JobLinks(dashboard, registry, services.GetRequiredService<JobPayloads>(), services.GetRequiredService<PayloadMasks>(), time, logger);
        var jobs = new DashboardJobs(reads, registry, services.GetRequiredService<PayloadMasks>(), links);
        var jobEvents = new DashboardJobEvents(jobs, reads, streams, services.GetRequiredService<IOptions<BellhopOptions>>());
        var recurring = new DashboardRecurring(
            dashboard.Path, reads, actions, services.GetRequiredService<DeclaredRecurringJobs>(), registry, logger);
        var deadLetters = new DashboardDeadLetters(actions);
        var queues = new DashboardQueues(reads, actions);
        var tags = new DashboardTags(reads, actions);
        var throttles = new DashboardThrottles(reads, actions);
        var notifications = new DashboardNotifications(reads, actions, services.GetRequiredService<NodeIdentity>().Id);
        var storeReset = new DashboardStoreReset(reads, actions);
        var apiKeys = new DashboardApiKeys(dashboard, reads, actions, time);
        var nodes = new DashboardNodes(reads, streams, services.GetRequiredService<IOptions<BellhopOptions>>(), time);
        var serializer = services.GetRequiredService<IJobSerializer>();
        var metadata = PayloadMetadata.OptionsFor(serializer);
        var launches = new DashboardLaunches(
            dashboard,
            reads,
            actions,
            registry,
            serializer,
            new LaunchSchemas(metadata, dashboard.Path, logger),
            new LaunchPayloadValidator(metadata),
            time,
            services.GetRequiredService<IOptions<BellhopOptions>>(),
            logger);
        endpoints.Map(HttpMethods.Get, Prefix + "/overview", DashboardPermission.View, overview.WriteAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/events", DashboardPermission.View, events.StreamAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/jobs", DashboardPermission.View, jobs.WriteListAsync);
        endpoints.Map(HttpMethods.Get, $"{Prefix}/jobs/{{{DashboardJobs.IdParameter}}}", DashboardPermission.View, jobs.WriteJobAsync);
        endpoints.Map(HttpMethods.Get, $"{Prefix}/jobs/{{{DashboardJobs.IdParameter}}}/events", DashboardPermission.View, jobEvents.StreamAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/recurring", DashboardPermission.View, recurring.WriteListAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/recurring/job", DashboardPermission.View, recurring.WriteJobAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/recurring/preview", DashboardPermission.View, recurring.WritePreviewAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/recurring/history", DashboardPermission.View, recurring.WriteHistoryAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/recurring/trigger", DashboardPermission.Operate, recurring.TriggerAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/recurring/pause", DashboardPermission.Operate, recurring.PauseAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/recurring/resume", DashboardPermission.Operate, recurring.ResumeAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/recurring/edit", DashboardPermission.Operate, recurring.EditAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/dead-letters/requeue", DashboardPermission.Operate, deadLetters.RequeueAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/queues", DashboardPermission.View, queues.WriteListAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/queues/pause", DashboardPermission.Operate, queues.PauseAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/queues/resume", DashboardPermission.Operate, queues.ResumeAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/tags", DashboardPermission.View, tags.WriteListAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/tags/requeue", DashboardPermission.Operate, tags.RequeueAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/tags/cancel", DashboardPermission.Operate, tags.CancelAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/tags/delete", DashboardPermission.Operate, tags.DeleteAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/throttles", DashboardPermission.View, throttles.WriteListAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/throttles/max", DashboardPermission.Operate, throttles.SetMaxAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/throttles/rate", DashboardPermission.Operate, throttles.SetRateAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/notifications", DashboardPermission.View, notifications.WriteAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/notifications/test", DashboardPermission.Operate, notifications.TestAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/store/reset", DashboardPermission.View, storeReset.WriteAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/store/reset/acknowledge", DashboardPermission.Operate, storeReset.AcknowledgeAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/nodes", DashboardPermission.View, nodes.WriteListAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/nodes/events", DashboardPermission.View, nodes.StreamAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/keys", DashboardPermission.View, apiKeys.WriteListAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/keys/create", DashboardPermission.Operate, apiKeys.CreateAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/keys/revoke", DashboardPermission.Operate, apiKeys.RevokeAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/launch", DashboardPermission.View, launches.WriteJobTypesAsync);
        endpoints.Map(HttpMethods.Post, Prefix + "/launch", DashboardPermission.Operate, launches.LaunchAsync);
        endpoints.Map(HttpMethods.Get, Prefix + "/launches", DashboardPermission.View, launches.WriteLaunchesAsync);
        DashboardAssets.Map(endpoints);
    }

    /// <summary>The embedded OpenAPI document, as written in the package.</summary>
    public static JsonNode ReadDocument()
    {
        using var stream = typeof(DashboardApi).Assembly.GetManifestResourceStream(_documentResource)
            ?? throw new InvalidOperationException($"The dashboard package has no {_documentResource} resource; the build is broken.");
        return JsonNode.Parse(stream) ?? throw new InvalidOperationException($"{_documentResource} is empty.");
    }

    private static Task WriteAccessAsync(HttpContext context, MappedDashboard dashboard)
    {
        var access = DashboardActions.Access(context);
        return DashboardResponses.JsonAsync(context, writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("principal", access.Principal);
            writer.WriteBoolean("authenticated", access.Authenticated);
            writer.WriteString("permission", access.Permission.ToText());
            writer.WriteBoolean("readOnly", access.ReadOnly);
            writer.WriteBoolean("apiKeys", dashboard.AcceptsApiKeys);
            writer.WriteBoolean("byApiKey", access.ByApiKey);
            writer.WriteEndObject();
        });
    }

    private static Task WriteDocumentAsync(HttpContext context, string path)
    {
        var document = ReadDocument();
        document["servers"] = new JsonArray(new JsonObject { ["url"] = $"{context.Request.PathBase}{path}{Prefix}" });
        document["info"]!["version"] = PackageVersion();
        return DashboardResponses.JsonAsync(context, writer => document.WriteTo(writer));
    }

    private static string PackageVersion()
    {
        var version = typeof(DashboardApi).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var metadata = version.IndexOf('+', StringComparison.Ordinal);
        return metadata < 0 ? version : version[..metadata];
    }
}
