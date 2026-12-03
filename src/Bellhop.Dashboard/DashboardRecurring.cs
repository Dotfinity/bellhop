using System.Collections.Immutable;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard;

/// <summary>
/// The JSON API's recurring jobs: the list, read from the store as <see cref="DashboardStoreReads"/> says, and the
/// trigger, pause, resume and schedule edit actions, through the registered <see cref="IRecurringJobManager"/>, else
/// Bellhop's own.
/// </summary>
internal sealed class DashboardRecurring(
    string path, DashboardStoreReads reads, DashboardActions actions, DeclaredRecurringJobs code, JobRegistry jobs, ILogger logger)
{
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

    private static readonly ImmutableArray<string> NameOnly = ["name"];
    private static readonly ImmutableArray<string> EditProperties = ["name", "schedule", "timeMode", "timeZone"];

    private readonly string _display = DashboardPath.Display(path);

    /// <summary><c>GET {path}/api/recurring</c>.</summary>
    public Task WriteListAsync(HttpContext context) =>
        reads.ServeAsync(context, async (store, ct) =>
        {
            var stored = await reads.ReadAsync(
                async ct => await store.GetRecurringJobsAsync(ct).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned no list from GetRecurringJobsAsync."),
                ct).ConfigureAwait(false);
            var now = await reads.ReadAsync(store.GetUtcNowAsync, ct).ConfigureAwait(false);
            var views = new List<RecurringJobView>(stored.Count);
            foreach (var job in stored)
            {
                var outcome = await reads.ReadAsync(ct => store.GetLastOutcomeAsync(job.Name, ct), ct).ConfigureAwait(false);
                views.Add(View(job, now, outcome));
            }

            await reads.RespondAsync(context, writer => RecurringJson.WriteList(writer, views)).ConfigureAwait(false);
        });

    /// <summary><c>POST {path}/api/recurring/trigger</c>.</summary>
    public Task TriggerAsync(HttpContext context) =>
        actions.RunAsync(context, "trigger recurring job", NameOnly, values =>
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
        actions.RunAsync(context, "pause recurring job", NameOnly, values =>
            FindNameProblem(values, out var name) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(name), async (_, ct) => DashboardActionResult.Changed(
                    await actions.RecurringJobs.PauseAsync(name, ct).ConfigureAwait(false), "paused", "already paused")));

    /// <summary><c>POST {path}/api/recurring/resume</c>.</summary>
    public Task ResumeAsync(HttpContext context) =>
        actions.RunAsync(context, "resume recurring job", NameOnly, values =>
            FindNameProblem(values, out var name) is { } problem
                ? DashboardAction.Refused(problem)
                : new DashboardAction(Target(name), async (_, ct) => DashboardActionResult.Changed(
                    await actions.RecurringJobs.ResumeAsync(name, ct).ConfigureAwait(false), "resumed", "already active")));

    /// <summary><c>POST {path}/api/recurring/edit</c>: a new schedule, time mode and zone; payload and policies stay as stored.</summary>
    public Task EditAsync(HttpContext context) =>
        actions.RunAsync(context, "edit recurring job schedule", EditProperties, values =>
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
        var stored = (await store.GetRecurringJobsAsync(ct).ConfigureAwait(false) ?? [])
            .FirstOrDefault(j => string.Equals(j.Name, name, StringComparison.Ordinal))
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
