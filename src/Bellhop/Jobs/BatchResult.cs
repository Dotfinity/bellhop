namespace Bellhop.Jobs;

/// <summary>What <see cref="IJobClient.CreateBatchAsync"/> stored.</summary>
/// <param name="BatchId">The new batch's id, which <see cref="IJobClient.GetBatchAsync"/> reads.</param>
/// <param name="Jobs">
/// One result for each member job given, in order: the new job's id, or, when an active job held its unique key and it
/// was not created, that job's id with <see cref="EnqueueResult.WasDuplicate"/> set. Such a job is not a member.
/// </param>
/// <param name="Continuations">One result for each batch continuation given, in order, as for <paramref name="Jobs"/>.</param>
public sealed record BatchResult(string BatchId, IReadOnlyList<EnqueueResult> Jobs, IReadOnlyList<EnqueueResult> Continuations);
