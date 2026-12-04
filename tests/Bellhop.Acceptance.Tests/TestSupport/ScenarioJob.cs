using Bellhop.Jobs;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A job as a node of the scenario app read it through <see cref="IJobClient.GetAsync"/>.</summary>
internal sealed record ScenarioJob(
    string Id,
    string Name,
    JobState State,
    int Attempt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ScheduledAt,
    string? ParentId,
    string? ContinuationCondition,
    string? BatchId,
    string? UniqueKey,
    IReadOnlyList<string> Tags,
    string? CorrelationId,
    double? ProgressFraction,
    string? ProgressMessage)
{
    public override string ToString() => $"{Id} {Name} {State} attempt {Attempt}";
}
