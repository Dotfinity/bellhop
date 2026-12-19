namespace Bellhop.Acceptance.Tests.TestSupport;

internal sealed record RuntimeDependencies(IReadOnlyList<ResolvedPackage> Packages, IReadOnlyList<string> FrameworkReferences);
