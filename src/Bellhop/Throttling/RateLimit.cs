using System.Globalization;

namespace Bellhop.Throttling;

/// <summary>
/// At most <see cref="Limit"/> starts of jobs with one rate-limit key in each window of <see cref="Window"/>, across
/// every node sharing the store. Every claim counts as a start: a retry's and a recovered job's included.
/// </summary>
/// <remarks>Windows are judged on the store's clock, never a node's.</remarks>
public sealed record RateLimit
{
    /// <summary>The longest window: 30 days.</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);

    /// <summary>Creates the limit.</summary>
    /// <param name="limit">The most starts in one window, at least 1.</param>
    /// <param name="window">The window's length, in whole milliseconds, from 1 millisecond to <see cref="MaxWindow"/>.</param>
    /// <param name="kind">Whether the windows are fixed or sliding.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="limit"/> is less than 1, <paramref name="window"/> is shorter than 1 millisecond, longer than
    /// <see cref="MaxWindow"/> or not a whole number of milliseconds, or <paramref name="kind"/> is not a defined value.
    /// </exception>
    public RateLimit(int limit, TimeSpan window, RateLimitWindow kind)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        if (FindWindowProblem(window) is { } problem)
        {
            throw new ArgumentOutOfRangeException(nameof(window), window, problem);
        }

        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "The window kind is not a defined value.");
        }

        Limit = limit;
        Window = window;
        Kind = kind;
    }

    /// <summary>Gets the most starts in one window.</summary>
    public int Limit { get; }

    /// <summary>Gets the window's length.</summary>
    public TimeSpan Window { get; }

    /// <summary>Gets whether the windows are fixed or sliding.</summary>
    public RateLimitWindow Kind { get; }

    /// <summary>
    /// The earliest start time that lies in the window current at <paramref name="now"/>: the start of the fixed window
    /// holding it, or one tick after <paramref name="now"/> minus the window for a sliding one.
    /// </summary>
    internal DateTimeOffset WindowStart(DateTimeOffset now)
    {
        if (Kind == RateLimitWindow.Sliding)
        {
            return now - Window + TimeSpan.FromTicks(1);
        }

        var sinceEpoch = (now - DateTimeOffset.UnixEpoch).Ticks;
        var windows = Math.DivRem(sinceEpoch, Window.Ticks, out var remainder);
        if (remainder < 0)
        {
            windows--;
        }

        return DateTimeOffset.UnixEpoch + TimeSpan.FromTicks(windows * Window.Ticks);
    }

    private static string? FindWindowProblem(TimeSpan window)
    {
        if (window < TimeSpan.FromMilliseconds(1))
        {
            return $"The window is {Format(window)}; it must be at least 1 millisecond.";
        }

        if (window > MaxWindow)
        {
            return $"The window is {Format(window)}; it must be at most 30 days.";
        }

        return window.Ticks % TimeSpan.TicksPerMillisecond != 0
            ? $"The window is {Format(window)}; it must be a whole number of milliseconds."
            : null;
    }

    private static string Format(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);
}
