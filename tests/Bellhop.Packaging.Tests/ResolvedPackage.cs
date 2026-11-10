namespace Bellhop.Packaging.Tests;

public sealed record ResolvedPackage(string TargetFramework, string Id, string Version, string? Authors);
