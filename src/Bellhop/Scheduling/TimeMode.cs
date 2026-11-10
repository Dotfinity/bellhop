namespace Bellhop.Scheduling;

/// <summary>Which clock a recurring job's schedule is evaluated on.</summary>
public enum TimeMode
{
    /// <summary>UTC, the default. Daylight saving never moves an occurrence.</summary>
    Utc = 0,

    /// <summary>
    /// The wall clock of the IANA time zone the job names; never the node's own zone. A local time skipped by a
    /// daylight-saving change occurs once at the end of the gap, and a repeated local time occurs once, at its
    /// first instance. Interval schedules are not affected.
    /// </summary>
    Local = 1,
}
