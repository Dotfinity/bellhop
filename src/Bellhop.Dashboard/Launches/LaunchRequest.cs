using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Launches;

/// <summary>
/// The body of <c>POST {path}/api/launch</c>, read with JsonDocument, which needs no reflection: the job type's name, the
/// payload as JSON text, the mode, and the mode's own properties, strings all, and the instant a schedule launch names.
/// A null value is taken as not given. A problem names the property and why, and never quotes what was sent, except a
/// time zone id the node does not know, checked for control characters and length first, as a recurring edit's is.
/// </summary>
/// <param name="JobName">The name of the job type to launch.</param>
/// <param name="Payload">The payload's JSON; <c>{}</c> when the request sent none.</param>
/// <param name="PayloadIsObject">Whether the payload is a JSON object, as it must be.</param>
/// <param name="Mode">"now", "schedule" or "recurring".</param>
/// <param name="Values">The mode's own properties that were given.</param>
internal sealed record LaunchRequest(
    string JobName, string Payload, bool PayloadIsObject, string Mode, IReadOnlyDictionary<string, string> Values)
{
    public const string Now = "now";
    public const string Schedule = "schedule";
    public const string Recurring = "recurring";

    public const string NotInTheFuture =
        "The body's date and time in timeZone are not later than now, so nothing was created; choose Run now to run the job at once.";

    /// <summary>The properties each mode takes besides jobName, payload and mode.</summary>
    public static readonly FrozenDictionary<string, ImmutableArray<string>> ModeProperties = new Dictionary<string, ImmutableArray<string>>
    {
        [Now] = [],
        [Schedule] = ["date", "time", "timeZone"],
        [Recurring] = ["name", "schedule", "timeMode", "timeZone"],
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Every property a launch's body takes.</summary>
    public static readonly ImmutableArray<string> Properties =
        ["jobName", "payload", "mode", "date", "time", "timeZone", "name", "schedule", "timeMode"];

    /// <summary>Reads <paramref name="json"/> into <paramref name="request"/>.</summary>
    /// <returns>Why the body is refused; null when it is read.</returns>
    public static string? FindProblem(ReadOnlyMemory<byte> json, out LaunchRequest? request)
    {
        request = null;
        var notAnObject = $"The body is not a JSON object of a launch's properties: {string.Join(", ", Properties)}.";
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return notAnObject;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return notAnObject;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var payload = "{}";
            var payloadIsObject = true;
            var given = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var name = property.Name;
                if (!Properties.Contains(name, StringComparer.Ordinal))
                {
                    return $"The body has a property a launch does not take; it takes only {string.Join(", ", Properties)}.";
                }

                if (!given.Add(name))
                {
                    return $"The body gives {name} more than once; give it at most once.";
                }

                var value = property.Value;
                if (value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (name == "payload")
                {
                    // Whether it is an object is the payload's own error, at its root.
                    payload = value.GetRawText();
                    payloadIsObject = value.ValueKind == JsonValueKind.Object;
                    continue;
                }

                if (value.ValueKind != JsonValueKind.String)
                {
                    return $"The body's {name} is not a string.";
                }

                try
                {
                    values[name] = value.GetString()!;
                }
                catch (InvalidOperationException)
                {
                    // An escape that is not valid UTF-16, such as a lone surrogate.
                    return notAnObject;
                }
            }

            if (!values.Remove("jobName", out var jobName))
            {
                return "The body has no jobName; give the name of a job type registered on this node.";
            }

            if (!values.Remove("mode", out var mode))
            {
                return "The body has no mode; give now, schedule or recurring.";
            }

            if (!ModeProperties.TryGetValue(mode, out var taken))
            {
                return "The body's mode is not now, schedule or recurring.";
            }

            if (values.Keys.FirstOrDefault(k => !taken.Contains(k, StringComparer.Ordinal)) is { } other)
            {
                return $"The body gives {other}, which the mode {mode} does not take; " +
                    (taken.IsEmpty ? "it takes only jobName, payload and mode." : $"besides jobName, payload and mode it takes only {string.Join(", ", taken)}.");
            }

            request = new LaunchRequest(jobName, payload, payloadIsObject, mode, values);
            return null;
        }
    }

    /// <summary>
    /// The instant the body's date, time and IANA zone name, read as recurring jobs read a wall-clock time: a time the
    /// zone skips is the end of the gap, and a time it repeats is its first instance. It must be later than <paramref name="now"/>.
    /// </summary>
    public static string? FindInstantProblem(IReadOnlyDictionary<string, string> values, DateTimeOffset now, out DateTimeOffset at)
    {
        at = default;
        if (!values.TryGetValue("date", out var dateText))
        {
            return "The body has no date; give the day as yyyy-MM-dd, such as 2026-12-24.";
        }

        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return "The body's date is not a day as yyyy-MM-dd, such as 2026-12-24.";
        }

        if (!values.TryGetValue("time", out var timeText))
        {
            return "The body has no time; give the time of day as HH:mm or HH:mm:ss, such as 09:00.";
        }

        if (!TimeOnly.TryParseExact(timeText, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var timeOfDay))
        {
            return "The body's time is not a time of day as HH:mm or HH:mm:ss, such as 09:00.";
        }

        if (!values.TryGetValue("timeZone", out var zoneId))
        {
            return "The body has no timeZone; give an IANA time zone id, such as Europe/Berlin, or UTC.";
        }

        // Checked before the core's explanation quotes it, so no control character reaches the page.
        if (NewJob.FindIdentifierProblem(zoneId, DashboardRecurring.MaxTimeZoneLength) is { } zoneText)
        {
            return $"The body's timeZone is not an IANA time zone id. {zoneText}";
        }

        TimeZoneInfo zone;
        try
        {
            zone = ScheduleTimeZone.FindIanaZone(zoneId);
        }
        catch (ArgumentException exception)
        {
            return RecurringJobManager.WithoutParameterName(exception);
        }

        try
        {
            at = CronSchedule.ToUtc(date.ToDateTime(timeOfDay), zone);
        }
        catch (ArgumentOutOfRangeException)
        {
            return "The body's date and time in timeZone are outside the times a job can be scheduled for.";
        }

        return at > now ? null : NotInTheFuture;
    }
}
