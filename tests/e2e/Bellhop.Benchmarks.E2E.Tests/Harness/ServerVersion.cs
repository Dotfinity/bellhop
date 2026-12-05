namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>A Redis-compatible server's family, Redis or Valkey, and its version as text.</summary>
public sealed record ServerVersion(string Kind, string Text);
