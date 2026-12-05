using System.Globalization;
using System.Text.Json;
using Bellhop.Dashboard.Actions;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Bellhop.Dashboard.Launches;

/// <summary>
/// The JSON API's launch page: the job types this node registers, each with the schema of its payload; the recent
/// launches, read from the store as <see cref="DashboardStoreReads"/> says; and the launch itself, which enqueues or
/// schedules a job, or adds a recurring job, with the operator's payload, through Bellhop's own client and manager, so
/// a node that only maps the dashboard launches too.
/// </summary>
/// <remarks>
/// <para>
/// A payload is read by the node's serializer as the job type and checked against its DataAnnotations
/// (<see cref="LaunchPayloadValidator"/>) before anything is created; an HTTP job is checked against its rules too. A job
/// carries the launcher's principal name in the parameter <see cref="JobParameters.LaunchedByKey"/>; every launch is
/// recorded in the store, which keeps the newest <see cref="Keep"/> of its namespace.
/// </para>
/// <para>
/// No answer and no log message holds a payload or any value of one: an error names the field and the rule, and the audit
/// log names the job type and what was created. Where the application's code fails over a payload, the Warning names
/// the exception's type only, and the exception, whose message could quote the payload, goes to Debug.
/// </para>
/// </remarks>
internal sealed class DashboardLaunches(
    MappedDashboard dashboard,
    DashboardStoreReads reads,
    DashboardActions actions,
    JobRegistry jobs,
    IJobSerializer serializer,
    LaunchSchemas schemas,
    LaunchPayloadValidator validator,
    TimeProvider time,
    IOptions<BellhopOptions> options,
    ILogger logger)
{
    /// <summary>How many launches the list shows, newest first.</summary>
    public const int ListCount = 100;

    /// <summary>How many launches of its namespace the store keeps; each record removes the older ones.</summary>
    public const int Keep = 1000;

    /// <summary>What a launch's body may hold besides its payload.</summary>
    public const int BodyAllowance = 16 * 1024;

    public const string TooLarge = "The body is larger than the node's payload hard limit plus 16 KiB, the most a launch takes.";

    public const string UnknownJobType =
        "The body's jobName is not a job type registered on this node, so nothing was created; launch one of the types " +
        "the launch page offers.";

    public const string PayloadNotAnObject = "The payload is not a JSON object.";

    public const string PayloadUnreadable = "The payload cannot be read as the job type; see errors.";

    public const string FieldUnreadable = "This value cannot be read as the field's type.";

    public const string SerializerFailed =
        "The node's serializer could not read the payload as this job type, so nothing was created.";

    public const string PayloadInvalid = "The payload does not pass the job type's validation rules, so nothing was created; see errors.";

    public const string PayloadUncheckable =
        "The payload could not be checked against the job type's validation rules, so nothing was created.";

    public const string LauncherUnwritable =
        "The node's serializer cannot write the launcher's name as a JSON string, so nothing was created; a " +
        "JsonSerializerContext given to SystemTextJsonJobSerializer must include string.";

    public const string PayloadTooLarge =
        "The payload, as the node stores it, is larger than its payload hard limit, so nothing was created.";

    public const string NotValid = "The node refused to create the job from this launch, so nothing was created.";

    private const string _action = "launch job";

    private const string _readingStep = "reading the payload with the node's serializer";

    private const string _checkingStep = "checking the payload against its validation rules";

    private const string _creatingStep = "creating the job or recurring job";

    private readonly string _display = DashboardPath.Display(dashboard.Path);

    /// <summary>
    /// <c>GET {path}/api/launch</c>: every job type this node registers, ordered by name, with the schema of its payload,
    /// or null where the serializer's metadata cannot describe it, and the path of the launch editor's module registered
    /// for it, or null.
    /// </summary>
    public Task WriteJobTypesAsync(HttpContext context)
    {
        var types = jobs.Registrations
            .OrderBy(r => r.Name, StringComparer.Ordinal)
            .Select(r => (r.Name, Schema: schemas.For(r), Editor: dashboard.LaunchEditor(r.JobType)))
            .ToList();
        return reads.RespondAsync(context, writer =>
        {
            writer.WriteStartObject();
            writer.WriteStartArray("jobTypes");
            foreach (var (name, schema, editor) in types)
            {
                writer.WriteStartObject();
                writer.WriteString("name", name);
                writer.WritePropertyName("schema");
                if (schema is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteRawValue(schema, skipInputValidation: true);
                }

                WriteNullable(writer, "editor", editor);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    /// <summary><c>GET {path}/api/launches</c>: the namespace's newest <see cref="ListCount"/> launches, newest first.</summary>
    public Task WriteLaunchesAsync(HttpContext context) =>
        reads.ServeAsync(context, async (store, ct) =>
        {
            var launches = await reads.ReadAsync(
                async c => await store.GetLaunchesAsync(ListCount, c).ConfigureAwait(false) ?? throw new InvalidOperationException(
                    $"The store {store.GetType().FullName} returned nothing from GetLaunchesAsync."),
                ct).ConfigureAwait(false);
            await reads.RespondAsync(context, writer =>
            {
                writer.WriteStartObject();
                writer.WriteStartArray("launches");
                foreach (var launch in launches)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("id", launch.Id);
                    writer.WriteString("kind", KindText(launch.Kind));
                    writer.WriteString("jobName", launch.JobName);
                    WriteNullable(writer, "jobId", launch.JobId?.Value);
                    WriteNullable(writer, "recurringJobName", launch.RecurringJobName);
                    writer.WriteString("launchedBy", launch.LaunchedBy);
                    writer.WriteString("launchedAt", launch.LaunchedAt.ToUniversalTime());
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }).ConfigureAwait(false);
        });

    /// <summary><c>POST {path}/api/launch</c>: runs, schedules or adds as recurring a job of a registered type.</summary>
    public Task LaunchAsync(HttpContext context)
    {
        var launchedBy = DashboardActions.Access(context).Principal ?? DashboardActions.Unnamed;
        var limit = options.Value.PayloadHardLimit;
        var maxBytes = limit > long.MaxValue - BodyAllowance ? long.MaxValue : limit + BodyAllowance;
        return actions.RunAsync(context, _action, maxBytes, TooLarge, body => Prepare(body, launchedBy));
    }

    private DashboardAction Prepare(byte[] body, string launchedBy)
    {
        if (LaunchRequest.FindProblem(body, out var request) is { } bodyProblem)
        {
            return DashboardAction.Refused(bodyProblem);
        }

        if (!jobs.TryResolve(request!.JobName, out var registration))
        {
            return DashboardAction.Refused(UnknownJobType);
        }

        if (StoreText.FindProblem(launchedBy, NewLaunch.MaxLaunchedByLength, allowBlank: true) is { } launcherProblem)
        {
            return DashboardAction.Refused($"This request's principal name cannot be kept as the launcher. {launcherProblem}");
        }

        // How to launch is checked first: the payload's errors are worth showing only for a launch that can be made.
        var recurring = request.Mode == LaunchRequest.Recurring;
        var name = string.Empty;
        var schedule = string.Empty;
        var timeMode = TimeMode.Utc;
        string? timeZone = null;
        DateTimeOffset? at = null;
        string? modeProblem = null;
        switch (request.Mode)
        {
            case LaunchRequest.Recurring:
                modeProblem = DashboardRecurring.FindScheduleProblem(request.Values, out name, out schedule, out timeMode, out timeZone);
                break;
            case LaunchRequest.Schedule:
                modeProblem = LaunchRequest.FindInstantProblem(request.Values, time.GetUtcNow(), out var instant);
                at = instant;
                break;
        }

        if ((modeProblem ?? (recurring ? null : FindLauncherProblem(launchedBy))) is { } problem)
        {
            return DashboardAction.Refused(problem);
        }

        if (ReadPayload(request, registration, out var job) is { } refused)
        {
            return refused;
        }

        var target = $"job type {DashboardActions.Quote(registration.Name)}";
        var launch = new Launch(registration, job!, launchedBy);
        var recurringOptions = new RecurringJobOptions { TimeMode = timeMode, TimeZone = timeZone };
        return new DashboardAction(
            target,
            (store, ct) => recurring ? AddRecurringAsync(launch, name, recurringOptions, schedule, store, ct) : CreateAsync(launch, at, store, ct));
    }

    /// <summary>Reads the payload as the job type and checks it; the refusal names the fields and never their values.</summary>
    private DashboardAction? ReadPayload(LaunchRequest request, JobRegistration registration, out object? job)
    {
        job = null;
        if (!request.PayloadIsObject)
        {
            return DashboardAction.Refused(PayloadUnreadable, Errors(string.Empty, PayloadNotAnObject));
        }

        try
        {
            job = serializer.Deserialize(request.Payload, registration.JobType);
        }
        catch (JsonException exception)
        {
            // The exception's message and path can quote the payload; only the path of a field the type declares is kept.
            return DashboardAction.Refused(PayloadUnreadable, Errors(validator.PathOf(exception, registration.JobType), FieldUnreadable));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return PayloadFailed(registration, _readingStep, SerializerFailed, exception);
        }

        if (!registration.JobType.IsInstanceOfType(job))
        {
            return DashboardAction.Refused(SerializerFailed);
        }

        IReadOnlyDictionary<string, IReadOnlyList<string>> errors;
        try
        {
            errors = validator.Validate(job!, registration.JobType);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // An attribute's constructor, a [Display]'s resource or a collection's enumerator is the application's code.
            return PayloadFailed(registration, _checkingStep, PayloadUncheckable, exception);
        }

        if (errors.Count > 0)
        {
            return DashboardAction.Refused(PayloadInvalid, errors);
        }

        // Checked before anything is created; the core checks again when it writes the payload.
        if (job is HttpRequestJob http && HttpRequestJobRules.Find(http) is { } problem)
        {
            return DashboardAction.Refused($"The HTTP job is not valid, so nothing was created. {problem.Text}");
        }

        return null;
    }

    /// <summary>
    /// Refuses a launch whose payload the application's code failed over with <paramref name="answer"/>, a fixed text, and
    /// logs it: the exception's type at Warning, the exception at Debug, as its message could quote the payload.
    /// </summary>
    private DashboardAction PayloadFailed(JobRegistration registration, string step, string answer, Exception exception)
    {
        var exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
        DashboardLog.LaunchPayloadFailed(logger, _display, registration.Name, step, exceptionType);
        DashboardLog.LaunchPayloadFailedDetail(logger, _display, registration.Name, step, exception);
        return DashboardAction.Refused(answer);
    }

    /// <summary>Why the serializer cannot store the launcher as a job parameter, as the core would find it; null when it can.</summary>
    private string? FindLauncherProblem(string launchedBy)
    {
        try
        {
            new JobParameters(serializer, JobParameters.None).Set(JobParameters.LaunchedByKey, launchedBy);
            return null;
        }
        catch (ArgumentException)
        {
            return LauncherUnwritable;
        }
    }

    private async Task<DashboardActionResult> CreateAsync(Launch launch, DateTimeOffset? at, IJobStore store, CancellationToken ct)
    {
        EnqueueResult created;
        try
        {
            created = await actions.BellhopClient.LaunchAsync(launch.Job, at, launch.LaunchedBy, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (Refusal(exception) is { } refusal)
        {
            LogNotValid(launch.Registration, exception);
            throw refusal;
        }

        // A launch gives no unique key, so the client never answers a duplicate: the job is always new.
        var kind = at is null ? LaunchKind.RunNow : LaunchKind.Schedule;
        var jobId = created.JobId;
        var launchId = await RecordAsync(
            store,
            new NewLaunch
            {
                Kind = kind,
                JobName = launch.Registration.Name,
                JobId = jobId,
                LaunchedBy = launch.LaunchedBy,
                LaunchedAt = time.GetUtcNow(),
            },
            launch).ConfigureAwait(false);
        var logged = at is { } due
            ? string.Create(CultureInfo.InvariantCulture, $"job {jobId} scheduled for {due.UtcDateTime:O}")
            : $"job {jobId} enqueued";
        return Answer(kind, launch.Registration.Name, jobId, recurringJobName: null, launchId, logged);
    }

    private async Task<DashboardActionResult> AddRecurringAsync(
        Launch launch, string name, RecurringJobOptions recurringOptions, string schedule, IJobStore store, CancellationToken ct)
    {
        try
        {
            // A name that is taken is the core's 409, which says where the job is defined.
            await actions.BellhopRecurringJobs.AddAsync(name, schedule, launch.Registration.JobType, launch.Job, recurringOptions, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (Refusal(exception) is { } refusal)
        {
            LogNotValid(launch.Registration, exception);
            throw refusal;
        }

        var launchId = await RecordAsync(
            store,
            new NewLaunch
            {
                Kind = LaunchKind.Recurring,
                JobName = launch.Registration.Name,
                RecurringJobName = name,
                LaunchedBy = launch.LaunchedBy,
                LaunchedAt = time.GetUtcNow(),
            },
            launch).ConfigureAwait(false);
        return Answer(
            LaunchKind.Recurring, launch.Registration.Name, jobId: null, name, launchId, $"recurring job {DashboardActions.Quote(name)} added");
    }

    /// <summary>
    /// The refusal the dashboard answers for an exception of the core that says nothing was created, in its own words: the
    /// core's message can name the payload's size, and an application's enqueue middleware may throw any text.
    /// </summary>
    private static DashboardActionRefusedException? Refusal(Exception exception) => exception switch
    {
        JobPayloadTooLargeException => new(StatusCodes.Status413PayloadTooLarge, "PayloadTooLarge", PayloadTooLarge),
        ArgumentException => new(StatusCodes.Status400BadRequest, "NotValid", NotValid),
        _ => null,
    };

    /// <summary>
    /// Logs why a launch was not valid as a payload failure is logged: an application's enqueue middleware or the job's own
    /// code may have thrown the <see cref="ArgumentException"/> with a submitted value in its message, so only its type is
    /// logged at Warning and the exception itself at Debug.
    /// </summary>
    private void LogNotValid(JobRegistration registration, Exception exception)
    {
        if (exception is ArgumentException)
        {
            DashboardLog.LaunchPayloadFailed(logger, _display, registration.Name, _creatingStep, exception.GetType().FullName ?? exception.GetType().Name);
            DashboardLog.LaunchPayloadFailedDetail(logger, _display, registration.Name, _creatingStep, exception);
        }
    }

    /// <summary>
    /// Records the launch, whose job or recurring job exists by now: a failure only leaves it out of the list, so it is
    /// logged with what was launched and by whom, and the answer says so. Null when it was not recorded.
    /// </summary>
    private async Task<long?> RecordAsync(IJobStore store, NewLaunch record, Launch launch)
    {
        try
        {
            // Only the host's stop cancels it: a client that leaves once the job exists would otherwise leave it unlisted.
            return await store.RecordLaunchAsync(record, Keep, reads.HostStopping).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var launched = record.JobId is { } id ? $"job {id}" : $"recurring job {DashboardActions.Quote(record.RecurringJobName!)}";
            var principal = DashboardActions.Quote(launch.LaunchedBy);
            DashboardLog.LaunchNotRecorded(logger, _display, principal, launched, exception);
            return null;
        }
    }

    private static DashboardActionResult Answer(
        LaunchKind kind, string jobName, JobId? jobId, string? recurringJobName, long? launchId, string logged) =>
        new(logged, writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("kind", KindText(kind));
            writer.WriteString("jobName", jobName);
            WriteNullable(writer, "jobId", jobId?.Value);
            WriteNullable(writer, "recurringJobName", recurringJobName);
            writer.WriteBoolean("recorded", launchId is not null);
            if (launchId is { } id)
            {
                writer.WriteNumber("launchId", id);
            }
            else
            {
                writer.WriteNull("launchId");
            }

            writer.WriteEndObject();
        });

    private static Dictionary<string, IReadOnlyList<string>> Errors(string path, string message) =>
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [path] = [message] };

    private static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static string KindText(LaunchKind kind) => kind switch
    {
        LaunchKind.RunNow => LaunchRequest.Now,
        LaunchKind.Schedule => LaunchRequest.Schedule,
        LaunchKind.Recurring => LaunchRequest.Recurring,

        // A kind of a newer version is listed as its number, so the list still shows who launched what.
        var other => ((int)other).ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>A launch checked at the boundary: the job type, the payload read as it, and who launched it.</summary>
    private sealed record Launch(JobRegistration Registration, object Job, string LaunchedBy);
}
