namespace Bellhop.Packaging.Tests.Dependencies;

public sealed record ResolvedPackage(string TargetFramework, string Id, string Version, string? Authors);
