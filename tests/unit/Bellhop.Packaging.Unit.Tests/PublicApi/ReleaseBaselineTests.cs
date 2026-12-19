namespace Bellhop.Packaging.Tests.PublicApi;

/// <summary>
/// The baseline setting is coherent with the build: never above it, and on another major only at that major's first
/// release. Every compatibility check skips across majors, so this check is the one that never skips.
/// </summary>
public sealed class ReleaseBaselineTests
{
    [Fact]
    [Trait("Req", "NFR-20")]
    public void TheRepositorysBaseline_IsCoherentWithThisBuild()
    {
        var baseline = ReleaseBaseline.Current;

        ReleaseBaseline.CoherenceViolations(baseline.Version, baseline.BuildVersion).Should().BeEmpty(
            "{0} names {1} ({2}), the release build {3} is compared with", ReleaseBaseline.Property, baseline.Reference, baseline.Version, baseline.BuildVersion);
    }

    [Theory]
    [Trait("Req", "NFR-20")]
    [InlineData("1.0.1", "1.0.0", "is above this build's")]
    [InlineData("1.4.2", "2.1.0", "must move BellhopReleaseBaseline")]
    public void ABaselineTheBuildCannotBeComparedWith_IsRefused(string baseline, string build, string expected) =>
        ReleaseBaseline.CoherenceViolations(baseline, build).Should().ContainSingle().Which.Should().Contain(expected);
}
