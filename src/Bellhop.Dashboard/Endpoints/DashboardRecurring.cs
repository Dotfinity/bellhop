using System.Collections.Immutable;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.Views;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>
/// The JSON API's recurring jobs: the list, read from the store as <see cref="DashboardStoreReads"/> says, and the
/// trigger, pause, resume and schedule edit actions, through the registered <see cref="IRecurringJobManager"/>, else
/// Bellhop's own.
/// </summary>
internal sealed class DashboardRecurring(
    string path, DashboardStoreReads reads, DashboardActions actions, DeclaredRecurringJobs code, JobRegistry jobs, ILogger logger)
{
    /// <summary>The most recurring jobs one page of the list holds.</summary>
    public const int PageSize = 100;

    /// <summary>How many next runs the list shows for each job.</summary>
    public const int NextRunCount = 5;

    /// <summary>The longest schedule an edit takes, far past any cron expression or interval.</summary>
    public const int MaxScheduleLength = 1000;

    /// <summary>The longest time zone id an edit takes; IANA ids are much shorter.</summary>
    public const int MaxTimeZoneLength = 100;

    public const string JobTypeNotRegistered =
        "The recurring job creates a job type that is not registered on this node, so it cannot be triggered from this " +
        "dashboard; nothing was changed. Register its job type in AddBellhop on the node that serves the dashboard.";

    public const string ManagerReplaced =
        "The registered IRecurringJobManager is not Bellhop's own, so the dashboard cannot edit a schedule through it; " +
        "nothing was changed.";

    /// <summary>What a problem with an action's body says it is in.</summary>
    internal const string Body = "The body";

    /// <summary>What a problem with a read's query says it is in.</summary>
    internal const string Query = "The query";

    /// <summary>How many of a recurring job's latest occurrences its history shows.</summary>
    public const int HistoryCount = 50;

    /// <summary>The <c>detail</c> of a read of one recurring job whose <c>name</c> no stored recurring job has.</summary>
    public const string UnknownJob = "No recurring job with this name is stored; its occurrences, if it had any, are still kept.";

    /// <summary>Every query parameter the read of one recurring job takes, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> JobParameters = ["name"];

    /// <summary>The <c>detail</c> of a preview whose <c>name</c> no stored recurring job has.</summary>
    public const string UnknownPreviewJob =
        "No recurring job with this name is stored, so its validity window cannot be applied to the preview.";

    /// <summary>Every query parameter the list read takes, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> ListParameters = ["after"];

    /// <summary>Every query parameter the schedule preview takes, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> PreviewParameters = ["schedule", "timeMode", "timeZone", "name"];

    /// <summary>Every query parameter the recurring history takes, as the OpenAPI document names them.</summary>
    public static readonly ImmutableArray<string> HistoryParameters = ["name"];

    private static readonly ImmutableArray<string> _nameOnly = ["name"];
    private static readonly ImmutableArray<string> _editProperties = ["name", "schedule", "timeMode", "timeZone"];

    private readonly string _display = DashboardPath.Display(path);

    /// <summary>
    /// <c>GET {path}/api/recurring</c>: a page of the recurring jobs, ascending by name, each with its next runs and its
    /// last outcome.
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
            var stored = await reads.ReadAsync(
                async c => await store.GetRecurringJobPageAsync(after, PageSize + 1, c).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned no list from GetRecurringJobPageAsync."),
                ct).ConfigureAwait(false);
            var shown = stored.Take(PageSize).ToList();
            IReadOnlyDictionary<string, RecurringJobOutcome> outcomes = shown.Count == 0
                ? new Dictionary<string, RecurringJobOutcome>()
                : await reads.ReadAsync(
                    async c => await store.GetLastOutcomesAsync([.. shown.Select(job => job.Name)], c).ConfigureAwait(false)
                        ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned nothing from GetLastOutcomesAsync."),
                    ct).ConfigureAwait(false);
            var now = await reads.ReadAsync(store.GetUtcNowAsync, ct).ConfigureAwait(false);
            var views = shown.ConvertAll(job => View(job, now, outcomes.GetValueOrDefault(job.Name)));
            var next = stored.Count > PageSize ? shown[^1].Name : null;
            await reads.RespondAsync(context, writer => RecurringJson.WriteList(writer, views, next)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>GET {path}/api/recurring/job</c>: one recurring job by its name, as the list shows each, read by its name alone.
    /// </summary>
    public async Task WriteJobAsync(HttpContext context)
    {
        var name = string.Empty;
        if ((DashboardQuery.FindProblem(context.Request.QueryString.Value, JobParameters, "the read of a recurring job", out var values)
            ?? FindNameProblem(values, Query, out name)) is { } problem)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, problem).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            if (await ReadRecurringJobAsync(store, name, ct).ConfigureAwait(false) is not { } job)
            {
                await DashboardResponses.ProblemAsync(context, StatusCodes.Status404NotFound, UnknownJob).ConfigureAwait(false);
                return;
            }

            var outcomes = await reads.ReadAsync(
                async c => await store.GetLastOutcomesAsync([job.Name], c).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"The store {store.GetType().FullName} returned nothing from GetLastOutcomesAsync."),
                ct).ConfigureAwait(false);
            var now = await reads.ReadAsync(store.GetUtcNowAsync, ct).ConfigureAwait(false);
            var view = View(job, now, outcomes.GetValueOrDefault(job.Name));
            await reads.RespondAsync(context, writer => RecurringJson.WriteOne(writer, view)).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>GET {path}/api/recurring/preview</c>: the next runs of a schedule that is not saved yet, from the store's
    /// time, as adding the job or changing its schedule would compute them, so the preview equals what saving a new or
    /// changed schedule stores. Given a stored job's name, its validity window trims them, as the scheduler does.
    /// </summary>
    public async Task WritePreviewAsync(HttpContext context)
    {
        if (FindPreviewProblem(context.Request.QueryString.Value, out var schedule, out var timeMode, out var timeZone, out var name) is { } problem)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, problem).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            RecurringJobRecord? stored = null;
            if (name is not null)
            {
                stored = await ReadRecurringJobAsync(store, name, ct).ConfigureAwait(false);
                if (stored is null)
                {
                    await DashboardResponses.ProblemAsync(context, StatusCodes.Status404NotFound, UnknownPreviewJob).ConfigureAwait(false);
                    return;
                }
            }

            var now = await reads.ReadAsync(store.GetUtcNowAsync, ct).ConfigureAwait(false);
            var zoneName = timeMode == TimeMode.Utc ? "UTC" : timeZone ?? string.Empty;

            // Checked above, and a parsed schedule is Bellhop's own, so this does not throw: a failure is a bug, not the viewer's.
            var zone = ScheduleTimeZone.Resolve(timeMode, timeZone);
            IReadOnlyList<DateTimeOffset> occurrences = [.. SchedulePreview
                .NextOccurrences(Schedule.Parse(schedule), zone, stored?.ActiveFrom, stored?.ActiveUntil, now, NextRunCount)
                .Select(o => TimeZoneInfo.ConvertTime(o, zone))];
            await reads.RespondAsync(context, writer => RecurringJson.WritePreview(writer, zoneName, occurrences)).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// <c>GET {path}/api/recurring/history</c>: a recurring job's latest occurrences with what their jobs did, newest
    /// first. Occurrences belong to the name, so a job that is no longer stored still has them.
    /// </summary>
    public async Task WriteHistoryAsync(HttpContext context)
    {
        var name = string.Empty;
        if ((DashboardQuery.FindProblem(context.Request.QueryString.Value, HistoryParameters, "the recurring history", out var values)
            ?? FindNameProblem(values, Query, out name)) is { } problem)
        {
            await DashboardResponses.ProblemAsync(context, StatusCodes.Status400BadRequest, problem).ConfigureAwait(false);
            return;
        }

        await reads.ServeAsync(context, async (store, ct) =>
        {
            var runs = await reads.ReadAsync(
                async ct => await store.GetLatestOccurrencesAsync(name, HistoryCount, ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned no list from GetLatestOccurrencesAsync."),
                ct).ConfigureAwait(false);
            await reads.RespondAsync(context, writer => RecurringJson.WriteHistory(writer, name, runs)).ConfigureAwait(false);
        });
    }

    /// <summary><c>POST {path}/api/recurring/trigger</c>.</summary>
    public Task TriggerAsync(HttpContext context) =>
        actions.RunAsync(context, "trigger recurring job", _nameOnly, values =>
            FindNameProblem(values, out var name) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(name), async (store, ct) =>
                {
                    var manager = actions.RecurringJobs;
                    if (manager is RecurringJobManager)
                    {
                        await RequireTriggerableAsync(store, name, ct).ConfigureAwait(false);
                    }

                    // Only the stored payload: the page offers no other.
                    var occurrence = await manager.TriggerAsync(name, job: null, ct).ConfigureAwait(false)
                        ?? throw new InvalidOperationException($"{manager.GetType().FullName} returned no occurrence from TriggerAsync.");
                    return new DashboardActionResult(
                        $"occurrence {occurrence.Id} {occurrence.State}", writer => RecurringJson.WriteTriggered(writer, occurrence));
                }));

    /// <summary><c>POST {path}/api/recurring/pause</c>.</summary>
    public Task PauseAsync(HttpContext context) =>
        actions.RunAsync(context, "pause recurring job", _nameOnly, values =>
            FindNameProblem(values, out var name) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(name), async (_, ct) => DashboardActionResult.Changed(
                    await actions.RecurringJobs.PauseAsync(name, ct).ConfigureAwait(false), "paused", "already paused")));

    /// <summary><c>POST {path}/api/recurring/resume</c>.</summary>
    public Task ResumeAsync(HttpContext context) =>
        actions.RunAsync(context, "resume recurring job", _nameOnly, values =>
            FindNameProblem(values, out var name) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(name), async (_, ct) => DashboardActionResult.Changed(
                    await actions.RecurringJobs.ResumeAsync(name, ct).ConfigureAwait(false), "resumed", "already active")));

    /// <summary><c>POST {path}/api/recurring/edit</c>: a new schedule, time mode and zone; payload and policies stay as stored.</summary>
    public Task EditAsync(HttpContext context) =>
        actions.RunAsync(context, "edit recurring job schedule", _editProperties, values =>
            FindScheduleProblem(values, out var name, out var schedule, out var timeMode, out var timeZone) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(name), async (_, ct) =>
                {
                    // The edit is not on the public interface, so a replaced manager cannot make it.
                    if (actions.RecurringJobs is not RecurringJobManager manager)
                    {
                        throw new DashboardActionRefusedException(StatusCodes.Status503ServiceUnavailable, "ManagerReplaced", ManagerReplaced);
                    }

                    var changed = await manager.EditScheduleAsync(name, schedule, timeMode, timeZone, ct).ConfigureAwait(false);
                    return DashboardActionResult.Changed(changed, "schedule edited", "already had this schedule");
                }));

    private Task<RecurringJobRecord?> ReadRecurringJobAsync(IJobStore store, string name, CancellationToken ct) =>
        reads.ReadAsync(c => store.GetRecurringJobAsync(name, c), ct);

    private static string? FindPageProblem(string? queryString, out string? after)
    {
        after = null;
        if (DashboardQuery.FindProblem(queryString, ListParameters, "the recurring jobs list", out var values) is { } problem)
        {
            return problem;
        }

        after = values.GetValueOrDefault("after");
        return after is not null && NewJob.FindIdentifierProblem(after, NewJob.MaxNameLength) is { } afterProblem
            ? $"The query parameter after is not a recurring job name. {afterProblem}"
            : null;
    }

    /// <summary>
    /// Why the preview's query is refused: it is checked as the jobs list checks its query, its schedule as the edit
    /// checks one, and its optional name as a recurring job's name; null when it is not refused.
    /// </summary>
    private static string? FindPreviewProblem(
        string? queryString, out string schedule, out TimeMode timeMode, out string? timeZone, out string? name)
    {
        schedule = string.Empty;
        timeMode = TimeMode.Utc;
        timeZone = null;
        name = null;
        if (DashboardQuery.FindProblem(queryString, PreviewParameters, "the schedule preview", out var values) is { } queryProblem)
        {
            return queryProblem;
        }

        if (FindScheduleProblem(values, Query, out schedule, out timeMode, out timeZone) is { } scheduleProblem)
        {
            return scheduleProblem;
        }

        if (!values.ContainsKey("name"))
        {
            return null;
        }

        var problem = FindNameProblem(values, Query, out var given);
        name = given;
        return problem;
    }

    private static string Target(string name) => $"recurring job {DashboardActions.Quote(name)}";

    /// <summary>Why the body's <c>name</c> is not a recurring job's name; null when it is.</summary>
    internal static string? FindNameProblem(IReadOnlyDictionary<string, string> values, out string name) =>
        FindNameProblem(values, Body, out name);

    /// <summary>Why the <c>name</c> of <paramref name="source"/> ("The body" or "The query") is not a recurring job's name; null when it is.</summary>
    internal static string? FindNameProblem(IReadOnlyDictionary<string, string> values, string source, out string name)
    {
        if (!values.TryGetValue("name", out var given))
        {
            name = string.Empty;
            return $"{source} has no name; give the recurring job's name.";
        }

        name = given;
        return NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength) is { } problem
            ? $"{source}'s name is not a recurring job name a store keeps. {problem}"
            : null;
    }

    /// <summary>
    /// Why the body's <c>name</c>, <c>schedule</c>, <c>timeMode</c> and <c>timeZone</c> are not what a recurring job is
    /// stored with, as the core would refuse them, checked so that its explanation quotes nothing unsafe; null
    /// when they are. The edit and a recurring launch take them alike.
    /// </summary>
    internal static string? FindScheduleProblem(
        IReadOnlyDictionary<string, string> values, out string name, out string schedule, out TimeMode timeMode, out string? timeZone)
    {
        if (FindNameProblem(values, out name) is { } nameProblem)
        {
            schedule = values.GetValueOrDefault("schedule") ?? string.Empty;
            timeZone = values.GetValueOrDefault("timeZone");
            timeMode = TimeMode.Utc;
            return nameProblem;
        }

        return FindScheduleProblem(values, Body, out schedule, out timeMode, out timeZone);
    }

    /// <summary>
    /// Why the <c>schedule</c>, <c>timeMode</c> and <c>timeZone</c> of <paramref name="source"/> ("The body" or "The
    /// query") are not what a recurring job is stored with, as <see cref="FindScheduleProblem(IReadOnlyDictionary{string, string}, out string, out string, out TimeMode, out string?)"/>
    /// checks them; null when they are. The schedule preview checks its query this way, so it refuses what saving would.
    /// </summary>
    internal static string? FindScheduleProblem(
        IReadOnlyDictionary<string, string> values, string source, out string schedule, out TimeMode timeMode, out string? timeZone)
    {
        schedule = values.GetValueOrDefault("schedule") ?? string.Empty;
        timeZone = values.GetValueOrDefault("timeZone");
        timeMode = TimeMode.Utc;
        if (!values.ContainsKey("schedule"))
        {
            return $"{source} has no schedule; give a cron expression, or @every and an interval such as @every 00:15:00.";
        }

        // Checked before the core's explanation quotes them, so no control character reaches the page.
        if (NewJob.FindIdentifierProblem(schedule, MaxScheduleLength) is { } scheduleProblem)
        {
            return $"{source}'s schedule is not text a schedule can be. {scheduleProblem}";
        }

        switch (values.GetValueOrDefault("timeMode"))
        {
            case "utc":
                timeMode = TimeMode.Utc;
                break;
            case "local":
                timeMode = TimeMode.Local;
                break;
            case null:
                return $"{source} has no timeMode; give utc or local.";
            default:
                return $"{source}'s timeMode is not utc or local.";
        }

        if (timeZone is not null && NewJob.FindIdentifierProblem(timeZone, MaxTimeZoneLength) is { } zoneProblem)
        {
            return $"{source}'s timeZone is not an IANA time zone id. {zoneProblem}";
        }

        return RecurringJobManager.FindScheduleProblem(schedule, timeMode, timeZone);
    }

    /// <exception cref="DashboardActionRefusedException">The job is not stored, or its job type is not registered here.</exception>
    private async Task RequireTriggerableAsync(IJobStore store, string name, CancellationToken ct)
    {
        var stored = await store.GetRecurringJobAsync(name, ct).ConfigureAwait(false)
            ?? throw new DashboardActionRefusedException(StatusCodes.Status404NotFound, nameof(RecurringJobRejection.NotFound), DashboardActions.UnknownRecurringJob);
        if (!jobs.TryResolve(stored.JobName, out _))
        {
            throw new DashboardActionRefusedException(StatusCodes.Status409Conflict, "JobTypeNotRegistered", JobTypeNotRegistered);
        }
    }

    private RecurringJobView View(RecurringJobRecord job, DateTimeOffset now, RecurringJobOutcome? outcome)
    {
        try
        {
            var (occurrences, zone) = code.NextOccurrences(job, now, NextRunCount);
            return new RecurringJobView(job, [.. occurrences.Select(o => TimeZoneInfo.ConvertTime(o, zone))], null, outcome);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An application's schedule may throw anything, and its message is not the dashboard's to show.
            DashboardLog.NextRunsUnavailable(logger, _display, job.Name, exception);
            return new RecurringJobView(job, [], RecurringJson.NextRunsUnavailable, outcome);
        }
    }
}
