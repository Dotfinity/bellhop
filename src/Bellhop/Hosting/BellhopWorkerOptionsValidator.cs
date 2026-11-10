using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Options;

namespace Bellhop.Hosting;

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
