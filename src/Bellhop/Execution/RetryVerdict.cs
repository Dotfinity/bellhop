using Bellhop.Storage;

namespace Bellhop.Execution;

/// <summary>How a failed attempt ends: retried after <see cref="Delay"/>, or dead-lettered when it is null, and why.</summary>
internal readonly record struct RetryVerdict(TimeSpan? Delay, JobTransitionReason Reason);
