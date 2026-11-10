namespace Bellhop;

/// <summary>Turns a recurring job's time mode and zone into the zone its schedule is evaluated in.</summary>
/// <remarks>
/// The zone rules come from the host's own time zone data. The machine's local zone is never used, because nodes
/// in different regions would then compute different instants for one job.
/// </remarks>
internal static class ScheduleTimeZone
{
    /// <summary>Gives UTC for <see cref="TimeMode.Utc"/>, and the named IANA zone for <see cref="TimeMode.Local"/>.</summary>
    /// <exception cref="ArgumentException">The combination is not valid; the message says what is wrong.</exception>
    public static TimeZoneInfo Resolve(TimeMode timeMode, string? timeZoneId) => timeMode switch
    {
        TimeMode.Utc when timeZoneId is not null => throw new ArgumentException(
            $"The time zone \"{timeZoneId}\" is given but the time mode is Utc; set the time mode to Local to use it, or leave the zone out.",
            nameof(timeZoneId)),
        TimeMode.Utc => TimeZoneInfo.Utc,
        TimeMode.Local when string.IsNullOrWhiteSpace(timeZoneId) => throw new ArgumentException(
            "The time mode is Local, which needs an IANA time zone id such as \"Europe/Berlin\".",
            nameof(timeZoneId)),
        TimeMode.Local => FindIanaZone(timeZoneId),
        _ => throw new ArgumentOutOfRangeException(nameof(timeMode), timeMode, "The time mode is not defined."),
    };

    /// <summary>Finds a zone by its exact IANA id; Windows ids are refused even where the platform converts them.</summary>
    /// <exception cref="ArgumentException">The id is not an IANA id this host knows.</exception>
    public static TimeZoneInfo FindIanaZone(string timeZoneId)
    {
        ArgumentNullException.ThrowIfNull(timeZoneId);

        TimeZoneInfo? zone = null;
        Exception? lookupFailure = null;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException exception)
        {
            lookupFailure = exception;
        }
        catch (InvalidTimeZoneException exception)
        {
            throw new ArgumentException(
                $"\"{timeZoneId}\" is not an IANA time zone id this host can read: its time zone data is invalid.",
                nameof(timeZoneId),
                exception);
        }

        // Windows matches ids case-insensitively and converts Windows ids; Linux does neither. Only the exact IANA
        // id is accepted, so every node reads the same id the same way.
        if (zone is { HasIanaId: true } && string.Equals(zone.Id, timeZoneId, StringComparison.Ordinal))
        {
            return zone;
        }

        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(timeZoneId, out var ianaId))
        {
            throw new ArgumentException(
                $"\"{timeZoneId}\" is not an IANA time zone id but a Windows one; use \"{ianaId}\" instead.", nameof(timeZoneId));
        }

        if (zone is { HasIanaId: true })
        {
            throw new ArgumentException(
                $"\"{timeZoneId}\" is not an IANA time zone id; IANA ids are exact and case-sensitive, so use \"{zone.Id}\".",
                nameof(timeZoneId));
        }

        throw new ArgumentException(
            $"\"{timeZoneId}\" is not an IANA time zone id known to this host's time zone data.", nameof(timeZoneId), lookupFailure);
    }
}
