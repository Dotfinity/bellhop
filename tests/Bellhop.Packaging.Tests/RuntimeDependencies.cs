namespace Bellhop.Packaging.Tests;

public sealed record RuntimeDependencies(IReadOnlyList<ResolvedPackage> Packages, IReadOnlyList<string> FrameworkReferences);
