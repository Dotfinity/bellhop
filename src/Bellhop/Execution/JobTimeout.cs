using System.Globalization;

namespace Bellhop.Execution;

/// <summary>
/// The timeout of one attempt of a job: once a run has lasted longer than it, its handler's token is signalled, and a
/// handler still running TimeoutGracePeriod later is abandoned.
/// </summary>
internal static class JobTimeout
{
    /// <summary>The timeout of a job that sets none: 5 minutes.</summary>
    public static readonly TimeSpan Default = TimeSpan.FromMinutes(5);

    /// <summary>How long a handler gets after its timeout token is signalled when nothing sets it: 30 seconds.</summary>
    public static readonly TimeSpan DefaultGracePeriod = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The longest timeout: 30 days, as long as dead letters are kept by default. A timer cannot wait past about 49
    /// days, and an attempt meant to run longer than a month is more likely a mistake than a plan.
    /// </summary>
    public static readonly TimeSpan Max = TimeSpan.FromDays(30);

    /// <summary>The longest grace period: 1 day, the bound of Bellhop's other waits.</summary>
    public static readonly TimeSpan MaxGracePeriod = TimeSpan.FromDays(1);

    /// <summary>Why a timeout cannot be used, or null when it can.</summary>
    public static string? FindProblem(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return $"The timeout is {Format(timeout)}; it must be greater than zero. Every job has a timeout: give a long-running job a longer one.";
        }

        return timeout > Max ? $"The timeout is {Format(timeout)}; it must be at most 30 days." : null;
    }

    public static string Format(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);
}
