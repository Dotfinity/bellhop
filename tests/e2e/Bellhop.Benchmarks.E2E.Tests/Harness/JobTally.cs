namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// The jobs a measure enqueued and how many of them a handler ran, each counted once, with the repeat executions
/// counted apart as duplicates. A result comes only from a run whose jobs were executed, not only stored.
/// </summary>
public sealed record JobTally(int Enqueued, int Executed, int Duplicates)
{
    public bool AllExecuted => Executed >= Enqueued;
}
