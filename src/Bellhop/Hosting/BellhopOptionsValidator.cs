using System.Globalization;
using Bellhop.Execution;
using Bellhop.Http;
using Bellhop.Storage;
using Microsoft.Extensions.Options;

namespace Bellhop.Hosting;

internal sealed class BellhopOptionsValidator : IValidateOptions<BellhopOptions>
{
    // Each health window keeps up to its threshold + 1 times, so the bound caps that memory.
    private const int _maxHealthCount = 100_000;
    private const int _maxMinNodesAlive = 1000;
    private const int _maxHealthyAfterPasses = 100;

    // HttpClient's own limit when it follows redirects itself is 50; a chain longer than this is a loop, not a move.
    private const int _maxRedirects = 20;

    // Past 20 attempts, 10 minutes apart from the fourth, an alert arrives hours late: it is no longer an alert.
    private const int _maxNotificationAttempts = 20;

    // A digest follows the cap, so a larger cap is a flood the digest was meant to replace.
    private const int _maxNotificationDeliveriesPerCooldown = 1000;

    // Longer is almost always the bare-number trap ("30" is 30 days), and a timer cannot wait past about 49 days.
    private static readonly TimeSpan _maxPollInterval = TimeSpan.FromDays(1);

    // Shorter than a store round trip, renewals could not keep up; longer has the same traps as PollInterval.
    private static readonly TimeSpan _minLeaseDuration = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _maxLeaseDuration = TimeSpan.FromDays(1);

    // NodeLostAfter and UnroutableAfter: shorter would outpace the heartbeats; longer has PollInterval's traps. The
    // health check's windows and lag threshold share the bounds: below a second they would judge single store calls.
    private static readonly TimeSpan _minWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _maxWait = TimeSpan.FromDays(1);

    // Shorter would remove a job before its caller could read how it ended; ten years is past any history worth keeping.
    private static readonly TimeSpan _minRetention = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _maxRetention = TimeSpan.FromDays(3650);

    public ValidateOptionsResult Validate(string? name, BellhopOptions options)
    {
        if (!StoreNamespace.IsValid(options.Namespace))
        {
            var value = options.Namespace is null ? "null" : ConfigurationText.Quote(options.Namespace);
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.Namespace)} is {value}; {StoreNamespace.Rule}. " +
                $"Set a name such as \"orders\", the same on every node of this application, or remove it for the " +
                $"\"{StoreNamespace.Default}\" default.");
        }

        if (options.PollInterval <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.PollInterval)} is " +
                $"{options.PollInterval.ToString("c", CultureInfo.InvariantCulture)}; it must be greater than zero. " +
                "Set a positive duration such as 00:00:01, or remove it for the 1-second default.");
        }

        if (options.PollInterval > _maxPollInterval)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.PollInterval)} is " +
                $"{options.PollInterval.ToString("c", CultureInfo.InvariantCulture)}; it must be at most 1 day. " +
                "A bare number is read as days: write 00:00:30 for 30 seconds.");
        }

        const string lease = $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.LeaseDuration)}";
        if (options.LeaseDuration < _minLeaseDuration)
        {
            return ValidateOptionsResult.Fail(
                $"{lease} is {options.LeaseDuration.ToString("c", CultureInfo.InvariantCulture)}; it must be at least 1 second. " +
                "Set a duration such as 00:01:00, or remove it for the 60-second default.");
        }

        if (options.LeaseDuration > _maxLeaseDuration)
        {
            return ValidateOptionsResult.Fail(
                $"{lease} is {options.LeaseDuration.ToString("c", CultureInfo.InvariantCulture)}; it must be at most 1 day. " +
                "A bare number is read as days: write 00:01:00 for 60 seconds.");
        }

        if (FindWaitProblem(nameof(BellhopOptions.NodeLostAfter), options.NodeLostAfter) is { } nodeLost)
        {
            return ValidateOptionsResult.Fail(nodeLost);
        }

        if (FindWaitProblem(nameof(BellhopOptions.UnroutableAfter), options.UnroutableAfter) is { } unroutable)
        {
            return ValidateOptionsResult.Fail(unroutable);
        }

        if (FindWaitProblem(nameof(BellhopOptions.ClockSkewThreshold), options.ClockSkewThreshold, "00:00:05", "5 seconds", "5-second") is { } skew)
        {
            return ValidateOptionsResult.Fail(skew);
        }

        if (FindWaitProblem(nameof(BellhopOptions.MisfireThreshold), options.MisfireThreshold, "00:01:00", "60 seconds", "60-second") is { } misfire)
        {
            return ValidateOptionsResult.Fail(misfire);
        }

        const string soft = $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.PayloadSoftLimit)}";
        const string hard = $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.PayloadHardLimit)}";
        if (options.PayloadSoftLimit < 1)
        {
            return ValidateOptionsResult.Fail(
                $"{soft} is {options.PayloadSoftLimit}; it must be at least 1. Give a size in bytes, or remove it for the 64 KB default.");
        }

        if (options.PayloadHardLimit < 1)
        {
            return ValidateOptionsResult.Fail(
                $"{hard} is {options.PayloadHardLimit}; it must be at least 1. Give a size in bytes, or remove it for the " +
                "store's default.");
        }

        if (options.PayloadSoftLimit > options.PayloadHardLimit)
        {
            return ValidateOptionsResult.Fail(
                $"{soft} is {options.PayloadSoftLimit}; it must not be larger than {hard}, which is {options.PayloadHardLimit}. " +
                "Lower the soft limit or raise the hard limit; both are sizes in bytes.");
        }

        if (options.ResultSizeLimit < 1)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.ResultSizeLimit)} is {options.ResultSizeLimit}; it must be at " +
                "least 1. Give a size in bytes, or remove it for the 1 MB default.");
        }

        if (!Enum.IsDefined(options.CapturedLogLevel))
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.CapturedLogLevel)} is {(int)options.CapturedLogLevel}, which is not a log level. " +
                "Give a level such as Information or Warning, None to keep no log lines, or remove it for the Information default.");
        }

        if (options.CapturedLogLimit < 1)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.CapturedLogLimit)} is {options.CapturedLogLimit}; it must be at least 1. " +
                $"Give a size in bytes, set {nameof(BellhopOptions.CapturedLogLevel)} to None to keep no log lines, or remove it for the 256 KB default.");
        }

        if (options.MaxAttempts < 1)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.MaxAttempts)} is {options.MaxAttempts}; it must be at least 1. " +
                "Give the number of attempts in all, the first one included, or remove it for the default of 5.");
        }

        if (options.RetryDelays is { } delays && RetryBackoff.FindProblem(delays) is { } problem)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.RetryDelays)} is not valid. {problem} " +
                "Give durations such as 00:00:10, or remove it for 10 s, 1 min, 5 min and 30 min.");
        }

        if (JobTimeout.FindProblem(options.DefaultJobTimeout) is { } timeoutProblem)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.DefaultJobTimeout)} is not valid. {timeoutProblem} " +
                "Give a duration such as 00:05:00 (a bare number is read as days), or remove it for the 5-minute default.");
        }

        const string grace = $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.TimeoutGracePeriod)}";
        if (options.TimeoutGracePeriod <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail(
                $"{grace} is {JobTimeout.Format(options.TimeoutGracePeriod)}; it must be greater than zero. " +
                "Set a duration such as 00:00:30, or remove it for the 30-second default.");
        }

        if (options.TimeoutGracePeriod > JobTimeout.MaxGracePeriod)
        {
            return ValidateOptionsResult.Fail(
                $"{grace} is {JobTimeout.Format(options.TimeoutGracePeriod)}; it must be at most 1 day. " +
                "A bare number is read as days: write 00:00:30 for 30 seconds.");
        }

        if (FindWaitProblem(nameof(BellhopOptions.ShutdownTimeout), options.ShutdownTimeout, "00:00:30", "30 seconds", "30-second") is { } shutdown)
        {
            return ValidateOptionsResult.Fail(shutdown);
        }

        if (FindRetentionProblem(nameof(BellhopOptions.RetentionSucceeded), options.RetentionSucceeded, "7") is { } succeeded)
        {
            return ValidateOptionsResult.Fail(succeeded);
        }

        if (FindRetentionProblem(nameof(BellhopOptions.RetentionCancelled), options.RetentionCancelled, "7") is { } cancelled)
        {
            return ValidateOptionsResult.Fail(cancelled);
        }

        if (FindRetentionProblem(nameof(BellhopOptions.RetentionDeadLettered), options.RetentionDeadLettered, "30") is { } deadLettered)
        {
            return ValidateOptionsResult.Fail(deadLettered);
        }

        if (FindWaitProblem(nameof(BellhopOptions.NodeSampleInterval), options.NodeSampleInterval, "00:00:15", "15 seconds", "15-second") is { } sampleInterval)
        {
            return ValidateOptionsResult.Fail(sampleInterval);
        }

        if (FindSampleRetentionProblem(options.NodeSampleRetention) is { } sampleRetention)
        {
            return ValidateOptionsResult.Fail(sampleRetention);
        }

        if (OutboundAllowlist.FindProblem(options.DestinationAllowlist) is { } allowlist)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.DestinationAllowlist)} is not valid. {allowlist} Give host " +
                "names such as api.example.com, IP addresses, or wildcards such as *.example.com, without a scheme, port or path.");
        }

        if (FindCountProblem(nameof(BellhopOptions.MaxRedirects), options.MaxRedirects, 0, _maxRedirects, "0") is { } redirects)
        {
            return ValidateOptionsResult.Fail(redirects);
        }

        if (FindCountProblem(
            nameof(BellhopOptions.NotificationMaxAttempts),
            options.NotificationMaxAttempts,
            1,
            _maxNotificationAttempts,
            BellhopOptions.DefaultNotificationMaxAttempts.ToString(CultureInfo.InvariantCulture)) is { } notificationAttempts)
        {
            return ValidateOptionsResult.Fail(notificationAttempts);
        }

        if (FindCountProblem(
            nameof(BellhopOptions.NotificationMaxDeliveriesPerCooldown),
            options.NotificationMaxDeliveriesPerCooldown,
            1,
            _maxNotificationDeliveriesPerCooldown,
            BellhopOptions.DefaultNotificationMaxDeliveriesPerCooldown.ToString(CultureInfo.InvariantCulture)) is { } deliveriesPerCooldown)
        {
            return ValidateOptionsResult.Fail(deliveriesPerCooldown);
        }

        if (options.CorrelationIdHeader is { } header && !IsHeaderName(header))
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.CorrelationIdHeader)} is not a header name: a name is one " +
                "or more letters, digits and !#$%&'*+-.^_`|~, such as X-Correlation-Id. Correct it, or remove it to read no header.");
        }

        return FindHealthProblem(options) is { } health ? ValidateOptionsResult.Fail(health) : ValidateOptionsResult.Success;
    }

    /// <summary>Whether the text is an HTTP header name: a token of RFC 9110's tchar characters.</summary>
    private static bool IsHeaderName(string text)
    {
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Why a retention of at least 1 minute and at most 3,650 days is not valid; null when it is.</summary>
    private static string? FindRetentionProblem(string option, TimeSpan value, string defaultDays)
    {
        var name = $"{BellhopOptions.SectionName}:{option}";
        var text = value.ToString("c", CultureInfo.InvariantCulture);
        if (value < _minRetention)
        {
            return $"{name} is {text}; it must be at least 1 minute, so a finished job can still be read. " +
                $"Give a number of days such as {defaultDays}, or remove it for the {defaultDays}-day default.";
        }

        return value > _maxRetention
            ? $"{name} is {text}; it must be at most 3650 days. Give a number of days such as {defaultDays}, or remove it for the {defaultDays}-day default."
            : null;
    }

    /// <summary>Why a node sample retention of at least 1 minute and at most 3,650 days is not valid; null when it is.</summary>
    private static string? FindSampleRetentionProblem(TimeSpan value)
    {
        var name = $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.NodeSampleRetention)}";
        var text = value.ToString("c", CultureInfo.InvariantCulture);
        if (value < _minRetention)
        {
            return $"{name} is {text}; it must be at least 1 minute. Give a number of days such as 7, or remove it for the 7-day default.";
        }

        return value > _maxRetention
            ? $"{name} is {text}; it must be at most 3650 days. Give a number of days such as 7, or remove it for the 7-day default."
            : null;
    }

    /// <summary>Why one of the health check's thresholds is not valid; null when all are.</summary>
    private static string? FindHealthProblem(BellhopOptions options) =>
        FindWaitProblem(nameof(BellhopOptions.SchedulingLagThreshold), options.SchedulingLagThreshold, "00:01:00", "60 seconds", "60-second")
        ?? FindCountProblem(nameof(BellhopOptions.DeadLetterGrowthThreshold), options.DeadLetterGrowthThreshold, 0, _maxHealthCount, "100")
        ?? FindWaitProblem(nameof(BellhopOptions.DeadLetterGrowthWindow), options.DeadLetterGrowthWindow, "00:15:00", "15 minutes", "15-minute")
        ?? FindCountProblem(nameof(BellhopOptions.FailureThreshold), options.FailureThreshold, 0, _maxHealthCount, "50")
        ?? FindWaitProblem(nameof(BellhopOptions.FailureWindow), options.FailureWindow, "00:05:00", "5 minutes", "5-minute")
        ?? FindCountProblem(nameof(BellhopOptions.MinNodesAlive), options.MinNodesAlive, 1, _maxMinNodesAlive, "1")
        ?? FindCountProblem(nameof(BellhopOptions.HealthyAfterPasses), options.HealthyAfterPasses, 1, _maxHealthyAfterPasses, "3");

    /// <summary>Why a wait of at least 1 second and at most 1 day is not valid; null when it is.</summary>
    private static string? FindWaitProblem(
        string option, TimeSpan value, string example = "00:05:00", string exampleWords = "5 minutes", string defaultText = "5-minute")
    {
        var name = $"{BellhopOptions.SectionName}:{option}";
        var text = value.ToString("c", CultureInfo.InvariantCulture);
        if (value < _minWait)
        {
            return $"{name} is {text}; it must be at least 1 second. Set a duration such as {example}, or remove it for the {defaultText} default.";
        }

        return value > _maxWait
            ? $"{name} is {text}; it must be at most 1 day. A bare number is read as days: write {example} for {exampleWords}."
            : null;
    }

    private static string? FindCountProblem(string option, int value, int min, int max, string defaultText) =>
        value < min || value > max
            ? $"{BellhopOptions.SectionName}:{option} is {value}; it must be from {min} to {max}. Give a whole number, or remove it for the default of {defaultText}."
            : null;
}
