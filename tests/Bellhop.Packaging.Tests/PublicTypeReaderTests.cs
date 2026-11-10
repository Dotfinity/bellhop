namespace Bellhop.Packaging.Tests;

public sealed class PublicTypeReaderTests
{
    [Fact]
    [Trait("Req", "TECH-124")]
    public void Read_ListsPublicAndVisibleNestedTypes_AndSkipsInternalOnes()
    {
        using var stream = File.OpenRead(typeof(PublicTypeReaderTests).Assembly.Location);

        var types = PublicTypeReader.Read(stream);

        types.Should().Contain(new PublicType("Bellhop.Packaging.Tests", nameof(PublicTypeReaderTests), false));
        types.Should().Contain(new PublicType("Bellhop.Packaging.Tests", nameof(VisibleNested), false));
        types.Should().Contain(new PublicType("Bellhop.Packaging.Tests", nameof(PackageRules), true));
        types.Should().NotContain(t => t.Name == nameof(Nuspec) || t.Name == nameof(HiddenNested) || t.Name == "<Module>");
    }

    public sealed class VisibleNested;

    internal sealed class HiddenNested;
}
