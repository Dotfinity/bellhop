namespace Bellhop.StaticState.Tests;

/// <summary>
/// Two Bellhop instances in one process share nothing but what every static field holds, so no Bellhop assembly may
/// hold a static that can change.
/// </summary>
public sealed class NoStaticStateTests
{
    [Fact]
    [Trait("Req", "NFR-53")]
    public void TheScan_ReadsTheAssemblyOfEveryPackageUnderSrc()
    {
        var loaded = BellhopAssemblies.Load();

        loaded.Missing.Should().BeEmpty();
        loaded.Assemblies.Select(assembly => assembly.GetName().Name).Should().BeEquivalentTo(loaded.Packages);
        loaded.Packages.Should().Contain("Bellhop", "the packages are found from the repository's src/ folder");
    }

    [Fact]
    [Trait("Req", "NFR-53")]
    public void EveryBellhopAssembly_HoldsNoMutableStaticField()
    {
        var loaded = BellhopAssemblies.Load();
        loaded.Missing.Should().BeEmpty("a package the scan cannot load would pass unread");

        var offenders = loaded.Assemblies.SelectMany(StaticStateScan.Scan).ToList();

        offenders.Should().BeEmpty(
            "each is shared by every Bellhop instance in the process; make it readonly and immutable, or move it onto an instance:{0}{1}",
            Environment.NewLine,
            string.Join(Environment.NewLine, offenders));
    }
}
