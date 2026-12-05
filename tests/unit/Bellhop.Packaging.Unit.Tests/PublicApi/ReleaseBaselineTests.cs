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
    [InlineData("0.1.0", "0.1.0")]
    [InlineData("0.1.0", "1.0.0")]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("1.0.0", "1.3.0")]
    [InlineData("1.4.2", "2.0.0")]
    [InlineData("1.4.2", "3.0.0")]
    [InlineData("2.0.0", "2.0.0")]
    public void ABaseline_NotAboveTheBuild_AndOnItsMajorPastItsFirstRelease_IsCoherent(string baseline, string build) =>
        ReleaseBaseline.CoherenceViolations(baseline, build).Should().BeEmpty();

    [Theory]
    [Trait("Req", "NFR-20")]
    [InlineData("1.0.1", "1.0.0")]
    [InlineData("2.0.0", "1.9.0")]
    public void ABaselineAboveTheBuild_IsRefused(string baseline, string build) =>
        ReleaseBaseline.CoherenceViolations(baseline, build).Should().ContainSingle()
            .Which.Should().Be($"The baseline's version {baseline} is above this build's {build}: BellhopReleaseBaseline in src/Directory.Build.props must name a release this build follows.");

    [Theory]
    [Trait("Req", "NFR-20")]
    [InlineData("0.1.0", "1.0.1")]
    [InlineData("0.1.0", "1.1.0")]
    [InlineData("1.4.2", "2.0.1")]
    [InlineData("1.4.2", "2.1.0")]
    public void ABaselineOnAnEarlierMajor_PastTheBuildsFirstRelease_IsRefused_AskingToMoveIt(string baseline, string build) =>
        ReleaseBaseline.CoherenceViolations(baseline, build).Should().ContainSingle()
            .Which.Should().Contain($"the release owner must move BellhopReleaseBaseline in src/Directory.Build.props to the last release, {ReleaseBaseline.Major(build)}.0.0 or later");
}
