namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>One line of a job's captured log: its level's name, its category, its message and the attempt that wrote it.</summary>
internal sealed record ScenarioCapturedLine(string Level, string Category, string Message, int Attempt);
