using Bellhop.Jobs;
using Bellhop.Scheduling;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// How punctually a one-second recurring schedule started over a window. Its due instants are the whole UTC seconds
/// from the window's start, inclusive, to its end, exclusive. A due instant is on time when an occurrence for exactly
/// that instant enqueued a job whose handler started less than the bound after it; every other due instant stays in
/// the count: one with no occurrence, or whose occurrence enqueued no job, is missing; one whose job never ran is not
/// run; one whose job started at or after the bound is late.
/// </summary>
public sealed record CronAccounting
{
    public required int Due { get; init; }

    public required int OnTime { get; init; }

    public required int Late { get; init; }

    public required int Missing { get; init; }

    public required int NotRun { get; init; }

    /// <summary>The jobs the window's occurrences enqueued.</summary>
    public required int Enqueued { get; init; }

    /// <summary>The jobs of <see cref="Enqueued"/> whose handler started.</summary>
    public required int Executed { get; init; }

    /// <summary>Handler start minus due instant, in milliseconds, of every due instant whose job ran, in instant order.</summary>
    public required IReadOnlyList<double> LagsMilliseconds { get; init; }

    /// <summary>The on-time due instants as a percentage of all of them; 0 for a window with none.</summary>
    public double OnTimePercent => Due == 0 ? 0 : 100.0 * OnTime / Due;

    /// <param name="windowStart">The window's start, inclusive.</param>
    /// <param name="windowEnd">The window's end, exclusive.</param>
    /// <param name="occurrences">The recurring job's occurrences, as the store returns them.</param>
    /// <param name="handlerStarts">When the handler of each job that ran first started, by the job's id.</param>
    /// <param name="onTimeBound">A start this long or longer after its due instant is late.</param>
    /// <exception cref="ArgumentException">The window ends before it starts.</exception>
    public static CronAccounting Account(
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        IReadOnlyList<RecurringOccurrence> occurrences,
        IReadOnlyDictionary<JobId, DateTimeOffset> handlerStarts,
        TimeSpan onTimeBound)
    {
        ArgumentNullException.ThrowIfNull(occurrences);
        ArgumentNullException.ThrowIfNull(handlerStarts);
        if (windowEnd < windowStart)
        {
            throw new ArgumentException("The window ends before it starts.", nameof(windowEnd));
        }

        var jobsByInstant = occurrences
            .Where(o => o.JobId is not null)
            .GroupBy(o => o.ScheduledFor.UtcTicks)
            .ToDictionary(g => g.Key, g => g.Select(o => o.JobId!).Distinct().ToList());

        int due = 0, onTime = 0, late = 0, missing = 0, notRun = 0, enqueued = 0, executed = 0;
        var lags = new List<double>();
        for (var instant = FirstWholeSecond(windowStart); instant < windowEnd.UtcTicks; instant += TimeSpan.TicksPerSecond)
        {
            due++;
            if (!jobsByInstant.TryGetValue(instant, out var jobs))
            {
                missing++;
                continue;
            }

            enqueued += jobs.Count;
            var starts = jobs.Where(handlerStarts.ContainsKey).Select(j => handlerStarts[j]).ToList();
            executed += starts.Count;
            if (starts.Count == 0)
            {
                notRun++;
                continue;
            }

            var lag = starts.Min() - new DateTimeOffset(instant, TimeSpan.Zero);
            lags.Add(lag.TotalMilliseconds);
            if (lag < onTimeBound)
            {
                onTime++;
            }
            else
            {
                late++;
            }
        }

        return new CronAccounting
        {
            Due = due,
            OnTime = onTime,
            Late = late,
            Missing = missing,
            NotRun = notRun,
            Enqueued = enqueued,
            Executed = executed,
            LagsMilliseconds = lags,
        };
    }

    private static long FirstWholeSecond(DateTimeOffset start)
    {
        var ticks = start.UtcTicks;
        var past = ticks % TimeSpan.TicksPerSecond;
        return past == 0 ? ticks : ticks - past + TimeSpan.TicksPerSecond;
    }
}
