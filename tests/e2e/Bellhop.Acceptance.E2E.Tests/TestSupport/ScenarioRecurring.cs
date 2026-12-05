namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A recurring job as a node of the scenario app read it from its store.</summary>
internal sealed record ScenarioRecurring(
    string Name,
    string Origin,
    string State,
    string Schedule,
    DateTimeOffset? NextRunAt,
    DateTimeOffset? ActiveFrom,
    DateTimeOffset? ActiveUntil);
