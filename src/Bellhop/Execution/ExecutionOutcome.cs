using Bellhop.Storage;

namespace Bellhop.Execution;

/// <summary>
/// How an execution ended: why it failed, or null when it returned; the parameters it set, or null; and, for a job type
/// with a result whose handler returned, the result as a store keeps it, or null when there is none to keep.
/// </summary>
internal readonly record struct ExecutionOutcome(
    Exception? Failure, IReadOnlyDictionary<string, string>? Parameters, StoredResult? Result = null);
