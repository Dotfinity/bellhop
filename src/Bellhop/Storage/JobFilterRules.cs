using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// The checks <see cref="JobQuery"/> and <see cref="DeadLetterQuery"/> share for the criteria both take, each throwing
/// with the same message under the caller's parameter name. The caller runs them in its own order.
/// </summary>
internal static class JobFilterRules
{
    /// <summary>Checks the stored job names a job may have.</summary>
    /// <returns>A copy of the names; null for any name.</returns>
    /// <exception cref="ArgumentException">The names are empty, or one is not a name every store keeps.</exception>
    public static IReadOnlyList<string>? RequireNames(IReadOnlyCollection<string>? names, string paramName)
    {
        if (names is null)
        {
            return null;
        }

        if (names.Count == 0)
        {
            throw new ArgumentException("The names are empty, so no job could match; pass null for any name.", paramName);
        }

        foreach (var name in names)
        {
            ArgumentNullException.ThrowIfNull(name, paramName);
            if (NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength) is { } problem)
            {
                throw new ArgumentException($"A name is not one every store keeps. {problem}", paramName);
            }
        }

        return [.. names];
    }

    /// <summary>Checks the queue a job must be in; null is any queue.</summary>
    /// <exception cref="ArgumentException">The queue is not a queue name every store keeps.</exception>
    public static void RequireQueue(string? queue, string paramName)
    {
        if (queue is not null && NewJob.FindIdentifierProblem(queue, NewJob.MaxQueueLength) is { } problem)
        {
            throw new ArgumentException($"The queue is not one every store keeps. {problem}", paramName);
        }
    }

    /// <summary>Checks the value a job must be filed under in the tag index; null is any.</summary>
    /// <exception cref="ArgumentException">The tag is not a value the index keeps.</exception>
    public static void RequireTag(string? tag, string paramName)
    {
        if (tag is not null && StoreText.FindProblem(tag, IJobIndex.MaxValueLength, allowBlank: true) is { } problem)
        {
            throw new ArgumentException($"The tag is not a value the index keeps. {problem}", paramName);
        }
    }

    /// <summary>Checks a time range; a null bound is no bound.</summary>
    /// <exception cref="ArgumentException"><paramref name="from"/> is not earlier than <paramref name="before"/>.</exception>
    public static void RequireRange(DateTimeOffset? from, DateTimeOffset? before, string paramName)
    {
        if (from >= before)
        {
            throw new ArgumentException(
                $"The time range starts at {from:O}, which is not earlier than its end {before:O}, so no job could match.",
                paramName);
        }
    }
}
