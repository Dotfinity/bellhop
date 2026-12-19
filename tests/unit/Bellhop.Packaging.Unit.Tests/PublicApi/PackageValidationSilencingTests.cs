using Bellhop.Packaging.Tests.TestSupport;

namespace Bellhop.Packaging.Tests.PublicApi;

/// <summary>
/// Package validation reads a CompatibilitySuppressions.xml beside a project with no setting naming it, so one generated
/// file would let breaking changes through unseen. Silencing it through NoWarn or ApiCompatSuppressionFile is an edit to
/// an MSBuild file, which review sees.
/// </summary>
public sealed class PackageValidationSilencingTests
{
    [Fact]
    [Trait("Req", "NFR-20")]
    public void NoCompatibilitySuppressionsFile_IsUnderSrc() =>
        Directory.GetFiles(Path.Combine(Repository.Root, "src"), "*.xml", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path).Equals("CompatibilitySuppressions.xml", StringComparison.OrdinalIgnoreCase))
            .Should().BeEmpty("package validation would apply the suppressions in it without any setting naming the file");
}
