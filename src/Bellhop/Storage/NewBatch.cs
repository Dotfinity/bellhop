using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>A batch to store (<see cref="IJobStore.CreateBatchAsync"/>): its name, its member jobs and its batch continuations.</summary>
public sealed class NewBatch
{
    /// <summary>Creates the request.</summary>
    /// <param name="name">
    /// The batch's name, a label: 1 to <see cref="BatchInfo.MaxNameLength"/> characters with no control character, no
    /// unpaired surrogate and no white space at either end.
    /// </param>
    /// <param name="members">The member jobs, in order; the store refuses an empty list.</param>
    /// <param name="continuations">The batch continuations, in order, possibly none.</param>
    /// <exception cref="ArgumentNullException">An argument, a member or a continuation is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a valid batch name.</exception>
    public NewBatch(string name, IReadOnlyList<NewJob> members, IReadOnlyList<NewBatchContinuation> continuations)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(continuations);
        if (NewJob.FindIdentifierProblem(name, BatchInfo.MaxNameLength) is { } problem)
        {
            throw new ArgumentException($"The batch name is not valid. {problem}", nameof(name));
        }

        for (var i = 0; i < members.Count; i++)
        {
            if (members[i] is null)
            {
                throw new ArgumentNullException(nameof(members), $"Member {i} of the batch is null.");
            }
        }

        for (var i = 0; i < continuations.Count; i++)
        {
            if (continuations[i] is null)
            {
                throw new ArgumentNullException(nameof(continuations), $"Continuation {i} of the batch is null.");
            }
        }

        Name = name;
        Members = [.. members];
        Continuations = [.. continuations];
    }

    /// <summary>Gets the batch's name.</summary>
    public string Name { get; }

    /// <summary>Gets the member jobs, in order; a copy, so the caller's later changes never reach the request.</summary>
    public IReadOnlyList<NewJob> Members { get; }

    /// <summary>Gets the batch continuations, in order; a copy, as <see cref="Members"/> is.</summary>
    public IReadOnlyList<NewBatchContinuation> Continuations { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{nameof(NewBatch)} \"{Name}\" ({Members.Count} members, {Continuations.Count} continuations)";
}
