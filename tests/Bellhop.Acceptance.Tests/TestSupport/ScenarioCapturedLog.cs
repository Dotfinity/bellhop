namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A job's captured log as a node of the scenario app read it from its store.</summary>
internal sealed record ScenarioCapturedLog(bool Truncated, IReadOnlyList<ScenarioCapturedLine> Lines);
