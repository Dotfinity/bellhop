namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>A job's captured log as a node of the M2 app read it from its store.</summary>
internal sealed record M2CapturedLog(bool Truncated, IReadOnlyList<M2CapturedLine> Lines);
