using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Bellhop;

/// <summary>
/// Binds options from configuration and then applies the code configuration, in one step, so a value set in code wins
/// whichever was registered first.
/// </summary>
internal sealed class CodeOverConfiguration<TOptions>(
    IConfiguration? configuration,
    Action<IConfiguration, TOptions> bind,
    IReadOnlyList<Action<TOptions>> inCode) : IConfigureOptions<TOptions>
    where TOptions : class
{
    public void Configure(TOptions options)
    {
        if (configuration is not null)
        {
            bind(configuration, options);
        }

        foreach (var configure in inCode)
        {
            configure(options);
        }
    }
}

internal sealed class BellhopOptionsValidator : IValidateOptions<BellhopOptions>
{
    public ValidateOptionsResult Validate(string? name, BellhopOptions options)
    {
        if (options.PollInterval <= TimeSpan.Zero)
        {
            return ValidateOptionsResult.Fail(
                $"{BellhopOptions.SectionName}:{nameof(BellhopOptions.PollInterval)} is " +
                $"{options.PollInterval.ToString("c", CultureInfo.InvariantCulture)}; it must be greater than zero. " +
                "Set a positive duration such as 00:00:01, or remove it for the 1-second default.");
        }

        return ValidateOptionsResult.Success;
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
