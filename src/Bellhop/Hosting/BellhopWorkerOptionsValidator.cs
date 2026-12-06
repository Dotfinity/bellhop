using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Options;

namespace Bellhop.Hosting;

internal sealed class BellhopWorkerOptionsValidator : IValidateOptions<BellhopWorkerOptions>
{
    private const string _section = BellhopWorkerOptions.SectionName;

    public ValidateOptionsResult Validate(string? name, BellhopWorkerOptions options)
    {
        var failures = new List<string>();

        if (options.Queues is null)
        {
            failures.Add($"{_section}:{nameof(BellhopWorkerOptions.Queues)} is null. Give a list of queue names, or an empty one for \"{BellhopWorkerOptions.DefaultQueue}\".");
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < options.Queues.Count; i++)
            {
                var queue = options.Queues[i];
                if (!JobMetadataRules.IsValidIdentifier(queue))
                {
                    failures.Add($"{_section}:{nameof(BellhopWorkerOptions.Queues)}:{i} is {JobMetadataRules.Quote(queue)}; a queue name must not be blank or start or end with whitespace.");
                }
                else if (NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } problem)
                {
                    // Not quoted: it may hold control characters.
                    failures.Add($"{_section}:{nameof(BellhopWorkerOptions.Queues)}:{i} is not a valid queue name. {problem}");
                }
                else if (!seen.Add(queue))
                {
                    failures.Add($"{_section}:{nameof(BellhopWorkerOptions.Queues)} lists \"{queue}\" more than once; list each queue once, in the order to drain them.");
                }
            }
        }

        if (options.Concurrency < 1)
        {
            failures.Add($"{_section}:{nameof(BellhopWorkerOptions.Concurrency)} is {options.Concurrency}; it must be at least 1. Remove it for the node default.");
        }

        if (options.LongRunningLimit < 1)
        {
            failures.Add($"{_section}:{nameof(BellhopWorkerOptions.LongRunningLimit)} is {options.LongRunningLimit}; it must be at least 1. Remove it for no separate limit.");
        }

        ValidateQueueWeights(options, failures);
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void ValidateQueueWeights(BellhopWorkerOptions options, List<string> failures)
    {
        const string weights = $"{_section}:{nameof(BellhopWorkerOptions.QueueWeights)}";
        if (options.QueueWeights is null)
        {
            failures.Add($"{weights} is null. Give a weight for each queue, or an empty set for strict queue order.");
            return;
        }

        if (options.QueueWeights.Count == 0 || options.Queues is null)
        {
            return;
        }

        IReadOnlyList<string> queues = options.Queues.Count == 0 ? [BellhopWorkerOptions.DefaultQueue] : options.Queues;
        foreach (var queue in queues.Distinct(StringComparer.Ordinal))
        {
            if (NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is not null)
            {
                continue;
            }

            if (!options.QueueWeights.TryGetValue(queue, out var weight))
            {
                failures.Add($"{weights} has no weight for queue \"{queue}\"; with weights, give every queue the worker drains one of at least 1, or remove {weights} for strict queue order.");
            }
            else if (weight < 1)
            {
                failures.Add($"{weights}:{queue} is {weight}; a queue's weight must be at least 1. Remove the queue from {_section}:{nameof(BellhopWorkerOptions.Queues)} to stop draining it.");
            }
        }

        var listed = queues.ToHashSet(StringComparer.Ordinal);
        foreach (var queue in options.QueueWeights.Keys.Where(q => !listed.Contains(q)).Order(StringComparer.Ordinal))
        {
            // Not quoted when it is no valid queue name: it may hold control characters.
            var named = NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is null ? $"\"{queue}\"" : "a queue name that is not valid";
            failures.Add($"{weights} gives a weight to {named}, which the worker does not drain; give weights only to the queues in {_section}:{nameof(BellhopWorkerOptions.Queues)}.");
        }
    }
}
