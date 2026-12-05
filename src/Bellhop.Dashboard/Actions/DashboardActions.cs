using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Jobs;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Actions;

/// <summary>
/// Runs the JSON API's operate actions: reads and checks the body, performs the action on the running node, answers
/// with what it did or why not, and writes the audit log entry, which never holds a payload.
/// </summary>
/// <remarks>
/// <para>
/// Actions go through the client and managers the node registers, else through Bellhop's own, which write through the
/// store, so a node that registers neither the client nor the worker acts as well.
/// </para>
/// <para>
/// Only the dashboard's own texts and the core's rejections reach the client. A store's exception, which can name the
/// database, its host or a query, goes only to the log, so the failure answer says just that the action may or may not
/// have been made.
/// </para>
/// </remarks>
internal sealed class DashboardActions(DashboardStoreReads reads, NodeStore node, IServiceProvider services, ILogger logger)
{
    public const string Failed = "The action failed; it may or may not have been made. See the server's log.";

    public const string NotSupported = "The store does not support this action, so nothing was changed.";

    public const string UnknownRecurringJob = "No recurring job with this name is stored, so nothing was changed.";

    // Operate needs a principal, so this is only for a request the guard did not name.
    public const string Unnamed = "unnamed";

    private const string _bodyUnreadable = "The request's body could not be read.";

    // Created on first use, from services AddBellhop itself registers, so a node that only maps the dashboard can act.
    private readonly Lazy<JobClient> _ownClient = new(() => ActivatorUtilities.CreateInstance<JobClient>(services));
    private readonly Lazy<QueueManager> _ownQueues = new(() => ActivatorUtilities.CreateInstance<QueueManager>(services));
    private readonly Lazy<RecurringJobManager> _ownRecurringJobs = new(() => ActivatorUtilities.CreateInstance<RecurringJobManager>(services));
    private readonly Lazy<ThrottleManager> _ownThrottles = new(() => ActivatorUtilities.CreateInstance<ThrottleManager>(services));

    /// <summary>The registered client, which the application may have replaced, else Bellhop's own.</summary>
    public IJobClient Client => services.GetService<IJobClient>() ?? _ownClient.Value;

    /// <summary>The registered queue manager, which the application may have replaced, else Bellhop's own.</summary>
    public IQueueManager Queues => services.GetService<IQueueManager>() ?? _ownQueues.Value;

    /// <summary>The registered recurring job manager, which the application may have replaced, else Bellhop's own.</summary>
    public IRecurringJobManager RecurringJobs => services.GetService<IRecurringJobManager>() ?? _ownRecurringJobs.Value;

    /// <summary>The registered throttle manager, which the application may have replaced, else Bellhop's own.</summary>
    public IThrottleManager Throttles => services.GetService<IThrottleManager>() ?? _ownThrottles.Value;

    /// <summary>
    /// Bellhop's own client, for what is not on <see cref="IJobClient"/>: the registered one when it is Bellhop's, else
    /// the dashboard's own, even where the application replaced the registered one.
    /// </summary>
    public JobClient BellhopClient => services.GetService<IJobClient>() as JobClient ?? _ownClient.Value;

    /// <summary>
    /// Bellhop's own recurring job manager, for what is not on <see cref="IRecurringJobManager"/>: the registered one
    /// when it is Bellhop's, else the dashboard's own, even where the application replaced the registered one.
    /// </summary>
    public RecurringJobManager BellhopRecurringJobs =>
        services.GetService<IRecurringJobManager>() as RecurringJobManager ?? _ownRecurringJobs.Value;

    /// <summary>A value for the audit log's target, quoted and escaped, since a tag may hold control characters.</summary>
    public static string Quote(string value) => $"\"{JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)}\"";

    /// <summary>Answers <c>POST {path}/api/...</c> for the action <paramref name="action"/>.</summary>
    /// <param name="context">The request.</param>
    /// <param name="action">The action's name in the audit log, such as "pause recurring job".</param>
    /// <param name="properties">The properties its body takes.</param>
    /// <param name="prepare">Checks the body's values and gives the action, or why the request is refused.</param>
    public Task RunAsync(
        HttpContext context, string action, ImmutableArray<string> properties, Func<IReadOnlyDictionary<string, string>, DashboardAction> prepare) =>
        RunAsync(context, action, properties, [], prepare);

    /// <summary>
    /// Answers <c>POST {path}/api/...</c> for the action <paramref name="action"/>, whose body has numbers among its
    /// properties.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="action">The action's name in the audit log.</param>
    /// <param name="properties">The properties its body takes.</param>
    /// <param name="numbers">Those of <paramref name="properties"/> that are numbers, given to <paramref name="prepare"/> as their JSON text.</param>
    /// <param name="prepare">Checks the body's values and gives the action, or why the request is refused.</param>
    public Task RunAsync(
        HttpContext context,
        string action,
        ImmutableArray<string> properties,
        ImmutableArray<string> numbers,
        Func<IReadOnlyDictionary<string, string>, DashboardAction> prepare) =>
        RunAsync(context, action, DashboardRequestBody.MaxBytes, DashboardRequestBody.TooLarge, body =>
            DashboardRequestBody.FindProblem(body, properties, numbers, out var values) is { } problem ? DashboardAction.Refused(problem) : prepare(values));

    /// <summary>
    /// Answers <c>POST {path}/api/...</c> for the action <paramref name="action"/>, whose body is read by
    /// <paramref name="prepare"/> itself.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="action">The action's name in the audit log.</param>
    /// <param name="maxBytes">The largest body the action reads; a larger one is refused with 413.</param>
    /// <param name="tooLarge">The 413 detail.</param>
    /// <param name="prepare">Reads and checks the body and gives the action, or why the request is refused.</param>
    public async Task RunAsync(HttpContext context, string action, long maxBytes, string tooLarge, Func<byte[], DashboardAction> prepare)
    {
        var access = Access(context);
        byte[]? body;
        try
        {
            body = await DashboardRequestBody.ReadAsync(context.Request, maxBytes, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (IOException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (BadHttpRequestException exception)
        {
            await DashboardResponses.ProblemAsync(context, exception.StatusCode, _bodyUnreadable).ConfigureAwait(false);
            return;
        }
        catch (IOException)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, _bodyUnreadable).ConfigureAwait(false);
            return;
        }

        if (body is null)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status413PayloadTooLarge, tooLarge).ConfigureAwait(false);
            return;
        }

        var prepared = prepare(body);
        if (prepared.Problem is not null || prepared.PerformAsync is null)
        {
            await DashboardResponses.ProblemAsync(
                context, StatusCodes.Status400BadRequest, prepared.Problem ?? "The body cannot be used.", prepared.Errors).ConfigureAwait(false);
            return;
        }

        // Quoted like the target: an identity provider may let a user choose a name with line breaks in it.
        await PerformAsync(context, action, Quote(access.Principal ?? Unnamed), prepared).ConfigureAwait(false);
    }

    /// <summary>
    /// Refuses the action <paramref name="action"/> before its body is read, with the audit entry of a refusal.
    /// </summary>
    /// <param name="context">The request.</param>
    /// <param name="action">The action's name in the audit log.</param>
    /// <param name="target">What the audit log says the action acts on.</param>
    /// <param name="kind">Why, for the audit log.</param>
    /// <param name="statusCode">The answer's status code.</param>
    /// <param name="detail">The answer's detail, which never quotes the request.</param>
    public Task RefuseAsync(HttpContext context, string action, string target, string kind, int statusCode, string detail) =>
        RejectAsync(context, Quote(Access(context).Principal ?? Unnamed), action, target, kind, statusCode, detail);

    /// <summary>What the dashboard's access check granted the request.</summary>
    public static DashboardAccess Access(HttpContext context) =>
        context.Features.Get<DashboardAccess>()
            ?? throw new InvalidOperationException("The dashboard's access check did not run for this request.");

    private async Task PerformAsync(HttpContext context, string action, string principal, DashboardAction prepared)
    {
        var target = prepared.Target;
        var perform = prepared.PerformAsync!;
        var stopping = reads.HostStopping;
        using var acting = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        DashboardActionResult result;
        try
        {
            var store = node.Current ?? throw new DashboardActionRefusedException(
                StatusCodes.Status503ServiceUnavailable, "NotRunning", DashboardStoreReads.NotRunning);
            result = await perform(store, acting.Token).ConfigureAwait(false);
        }
        catch (DashboardActionRefusedException refused)
        {
            await RejectAsync(context, principal, action, target, refused.Kind, refused.StatusCode, refused.Message).ConfigureAwait(false);
            return;
        }
        catch (RecurringJobRejectedException rejected)
        {
            // Not found answers with the dashboard's text, which does not echo the name the request sent.
            var notFound = rejected.Reason == RecurringJobRejection.NotFound;
            await RejectAsync(
                context,
                principal,
                action,
                target,
                rejected.Reason.ToString(),
                notFound ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict,
                notFound ? UnknownRecurringJob : rejected.Message).ConfigureAwait(false);
            return;
        }
        catch (JobPayloadException exception)
        {
            await RejectAsync(context, principal, action, target, "Payload", StatusCodes.Status409Conflict, exception.Message).ConfigureAwait(false);
            return;
        }
        catch (NotSupportedException) when (prepared.SingleWrite)
        {
            // The store contract makes it a refusal before anything changed.
            await RejectAsync(context, principal, action, target, "NotSupported", StatusCodes.Status409Conflict, NotSupported).ConfigureAwait(false);
            return;
        }
        catch (OperationCanceledException exception) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client went, so nobody is left to answer; the action may have been made in part all the same.
            DashboardLog.ActionFailed(logger, principal, action, target, exception);
            return;
        }
        catch (OperationCanceledException exception) when (stopping.IsCancellationRequested)
        {
            DashboardLog.ActionFailed(logger, principal, action, target, exception);
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status503ServiceUnavailable, DashboardStoreReads.Stopping).ConfigureAwait(false);
            return;
        }
        catch (Exception exception)
        {
            DashboardLog.ActionFailed(logger, principal, action, target, exception);
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status503ServiceUnavailable, Failed).ConfigureAwait(false);
            return;
        }

        DashboardLog.ActionPerformed(logger, principal, action, target, result.Logged);
        await reads.RespondAsync(context, result.Write, result.StatusCode).ConfigureAwait(false);
    }

    private Task RejectAsync(HttpContext context, string principal, string action, string target, string kind, int statusCode, string detail)
    {
        DashboardLog.ActionRejected(logger, principal, action, target, kind);
        return DashboardResponses.ProblemAsync(context, statusCode, detail);
    }
}
