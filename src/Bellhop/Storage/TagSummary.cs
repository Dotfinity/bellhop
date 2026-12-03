using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// One tag of the store's namespace and how many of its jobs there are and how they ended
/// (<see cref="IJobStore.GetTagSummariesAsync"/>), counted over the jobs still stored, so deletion and retention lower
/// the counts.
/// </summary>
public sealed class TagSummary
{
    /// <summary>Gets the tag, exactly as it was set; a "key:value" tag is one tag, not grouped by its key.</summary>
    public required string Tag { get; init; }

    /// <summary>
    /// Gets the tag's entries in the secondary index: the number <see cref="IJobIndex.CountAsync"/> gives for
    /// <see cref="IJobIndex.TagIndex"/> and the tag, at least 1.
    /// </summary>
    public required long Jobs { get; init; }

    /// <summary>Gets how many of those jobs are <see cref="JobState.Succeeded"/>.</summary>
    public required long Succeeded { get; init; }

    /// <summary>
    /// Gets how many of those jobs are <see cref="JobState.DeadLettered"/>. A failed job awaiting a retry, a cancelled
    /// job and a job in any other state count neither here nor in <see cref="Succeeded"/>.
    /// </summary>
    public required long DeadLettered { get; init; }
}
