using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop;

/// <summary>
/// Registers an options type so that a value set in code wins over configuration: the section is bound before every
/// code configuration, whoever registered it and whether before or after Bellhop.
/// </summary>
internal static class CodeOverConfiguration
{
    public static void Add<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
        IServiceCollection services,
        Action<IConfiguration, TOptions> bind,
        IReadOnlyList<Action<TOptions>> inCode)
        where TOptions : class
    {
        services.AddOptions<TOptions>().ValidateOnStart();

        // The options factory runs IConfigureOptions in registration order, so the binding goes first in the collection,
        // ahead of any services.Configure the application called before AddBellhop.
        services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<TOptions>>(provider =>
            new ConfigurationBinding<TOptions>(provider.GetService<IConfiguration>(), bind)));
        services.Configure<TOptions>(options =>
        {
            foreach (var configure in inCode)
            {
                configure(options);
            }
        });
    }

    private sealed class ConfigurationBinding<TOptions>(IConfiguration? configuration, Action<IConfiguration, TOptions> bind)
        : IConfigureOptions<TOptions>
        where TOptions : class
    {
        public void Configure(TOptions options)
        {
            if (configuration is not null)
            {
                bind(configuration, options);
            }
        }
    }
}

internal sealed class BellhopOptionsValidator : IValidateOptions<BellhopOptions>
{
    // Longer is almost always the bare-number trap ("30" is 30 days), and a timer cannot wait past about 49 days.
    private static readonly TimeSpan MaxPollInterval = TimeSpan.FromDays(1);

    // Shorter than a store round trip, renewals could not keep up; longer has the same traps as PollInterval.
    private static readonly TimeSpan MinLeaseDuration = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxLeaseDuration = TimeSpan.FromDays(1);

    // NodeLostAfter and UnroutableAfter: shorter would outpace the heartbeats; longer has PollInterval's traps.
    private static readonly TimeSpan MinWait = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxWait = TimeSpan.FromDays(1);

    public ValidateOptionsResult Validate(string? name, BellhopOptions options)
    {
        if (options.PollInterval <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.PollInterval)} is " +
                $"{options.PollInterval.ToString("c", CultureInfo.InvariantCulture)}; it must be greater than zero. " +
                "Set a positive duration such as 00:00:01, or remove it for the 1-second default.");
        }

        if (options.PollInterval > MaxPollInterval)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.PollInterval)} is " +
                $"{options.PollInterval.ToString("c", CultureInfo.InvariantCulture)}; it must be at most 1 day. " +
                "A bare number is read as days: write 00:00:30 for 30 seconds.");
        }

        const string Lease = $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.LeaseDuration)}";
        if (options.LeaseDuration < MinLeaseDuration)
        {
            return ValidateOptionsResult.Fail(
                $"{Lease} is {options.LeaseDuration.ToString("c", CultureInfo.InvariantCulture)}; it must be at least 1 second. " +
                "Set a duration such as 00:01:00, or remove it for the 60-second default.");
        }

        if (options.LeaseDuration > MaxLeaseDuration)
        {
            return ValidateOptionsResult.Fail(
                $"{Lease} is {options.LeaseDuration.ToString("c", CultureInfo.InvariantCulture)}; it must be at most 1 day. " +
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

        const string Soft = $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.PayloadSoftLimit)}";
        const string Hard = $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.PayloadHardLimit)}";
        if (options.PayloadSoftLimit < 1)
        {
            return ValidateOptionsResult.Fail(
                $"{Soft} is {options.PayloadSoftLimit}; it must be at least 1. Give a size in bytes, or remove it for the 64 KB default.");
        }

        if (options.PayloadHardLimit < 1)
        {
            return ValidateOptionsResult.Fail(
                $"{Hard} is {options.PayloadHardLimit}; it must be at least 1. Give a size in bytes, or remove it for the 1 MB default.");
        }

        if (options.PayloadSoftLimit > options.PayloadHardLimit)
        {
            return ValidateOptionsResult.Fail(
                $"{Soft} is {options.PayloadSoftLimit}; it must not be larger than {Hard}, which is {options.PayloadHardLimit}. " +
                "Lower the soft limit or raise the hard limit; both are sizes in bytes.");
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

        return ValidateOptionsResult.Success;
    }

    /// <summary>Why a wait whose default is 5 minutes is not valid; null when it is.</summary>
    private static string? FindWaitProblem(string option, TimeSpan value)
    {
        var name = $"{BellhopOptions.SectionName}:{option}";
        var text = value.ToString("c", CultureInfo.InvariantCulture);
        if (value < MinWait)
        {
            return $"{name} is {text}; it must be at least 1 second. Set a duration such as 00:05:00, or remove it for the 5-minute default.";
        }

        return value > MaxWait
            ? $"{name} is {text}; it must be at most 1 day. A bare number is read as days: write 00:05:00 for 5 minutes."
            : null;
    }
}

internal sealed class BellhopWorkerOptionsValidator : IValidateOptions<BellhopWorkerOptions>
{
    private const string Section = BellhopWorkerOptions.SectionName;

    public ValidateOptionsResult Validate(string? name, BellhopWorkerOptions options)
    {
        var failures = new List<string>();

        if (options.Queues is null)
        {
            failures.Add($"{Section}:{nameof(BellhopWorkerOptions.Queues)} is null. Give a list of queue names, or an empty one for \"{BellhopWorkerOptions.DefaultQueue}\".");
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < options.Queues.Count; i++)
            {
                var queue = options.Queues[i];
                if (!JobMetadataRules.IsValidIdentifier(queue))
                {
                    failures.Add($"{Section}:{nameof(BellhopWorkerOptions.Queues)}:{i} is {JobMetadataRules.Quote(queue)}; a queue name must not be blank or start or end with whitespace.");
                }
                else if (NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } problem)
                {
                    // Not quoted: it may hold control characters.
                    failures.Add($"{Section}:{nameof(BellhopWorkerOptions.Queues)}:{i} is not a valid queue name. {problem}");
                }
                else if (!seen.Add(queue))
                {
                    failures.Add($"{Section}:{nameof(BellhopWorkerOptions.Queues)} lists \"{queue}\" more than once; list each queue once, in the order to drain them.");
                }
            }
        }

        if (options.Concurrency < 1)
        {
            failures.Add($"{Section}:{nameof(BellhopWorkerOptions.Concurrency)} is {options.Concurrency}; it must be at least 1. Remove it for the node default.");
        }

        if (options.LongRunningLimit < 1)
        {
            failures.Add($"{Section}:{nameof(BellhopWorkerOptions.LongRunningLimit)} is {options.LongRunningLimit}; it must be at least 1. Remove it for no separate limit.");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
