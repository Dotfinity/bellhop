namespace Bellhop.Execution;

/// <summary>How an execution ended: why it failed, or null when it returned, and the parameters it set, or null.</summary>
internal readonly record struct ExecutionOutcome(Exception? Failure, IReadOnlyDictionary<string, string>? Parameters);
