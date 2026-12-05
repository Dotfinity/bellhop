namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// The server a measure ran against: its kind and the version it reports, and its image and location as the run
/// describes them. Never its connection string.
/// </summary>
public sealed record ServerInfo(string Kind, string Version, string? Image, string? Location);
