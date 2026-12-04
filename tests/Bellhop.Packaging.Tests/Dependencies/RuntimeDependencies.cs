namespace Bellhop.Packaging.Tests.Dependencies;

public sealed record RuntimeDependencies(IReadOnlyList<ResolvedPackage> Packages, IReadOnlyList<string> FrameworkReferences);
