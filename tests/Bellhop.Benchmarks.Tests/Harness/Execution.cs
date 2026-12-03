namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>A bench job's first execution, and how many times its handler ran in all.</summary>
/// <param name="Sequence">The job's sequence number.</param>
/// <param name="StartedAt">The handler's start by the wall clock, to compare with due instants.</param>
/// <param name="StartTimestamp">The handler's start as a monotonic timestamp, for durations.</param>
/// <param name="EndTimestamp">The handler's end as a monotonic timestamp; null until it ended.</param>
/// <param name="Runs">How many times a handler ran the job; more than 1 is a duplicate execution.</param>
public readonly record struct Execution(long Sequence, DateTimeOffset StartedAt, long StartTimestamp, long? EndTimestamp, int Runs);
