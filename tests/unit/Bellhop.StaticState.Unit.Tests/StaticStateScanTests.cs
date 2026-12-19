using System.Reflection;

namespace Bellhop.StaticState.Tests;

/// <summary>The scan's rule, on fixture fields whose verdict is known, so a pass of the real scan means something.</summary>
public sealed class StaticStateScanTests
{
    private const BindingFlags _statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    // Each is a different way a static holds state the judge must find; missing one would let it through unseen.
    public static TheoryData<Type, string> SharedState => new()
    {
        { typeof(StaticFixtures), nameof(StaticFixtures.NotReadonly) },
        { typeof(StaticFixtures), nameof(StaticFixtures.ArrayWithElements) },
        { typeof(StaticFixtures), nameof(StaticFixtures.List) },
        { typeof(StaticFixtures), nameof(StaticFixtures.CompletedTask) },
        { typeof(StaticFixtures), nameof(StaticFixtures.AsyncLocal) },
        { typeof(StaticFixtures), nameof(StaticFixtures.ThreadLocal) },
        { typeof(StaticFixtures), nameof(StaticFixtures.ActivitySource) },
        { typeof(StaticFixtures), nameof(StaticFixtures.Meter) },
        { typeof(StaticFixtures), nameof(StaticFixtures.SettableClass) },
        { typeof(StaticFixtures), nameof(StaticFixtures.Closure) },
        { typeof(StaticFixtures), nameof(StaticFixtures.WrappedLists) },
        { typeof(StaticFixtures), nameof(StaticFixtures.Seeded) },
        { typeof(StaticFixtures), nameof(StaticFixtures.SharedRandom) },
        { typeof(StaticFixtures), nameof(StaticFixtures.PerThread) },
        { typeof(StaticFixtures), nameof(StaticFixtures.FromAnotherGenerator) },
        { typeof(StaticFixtures), nameof(StaticFixtures.Changed) },
        { typeof(StaticFixtures), "<Items>k__BackingField" },
        { typeof(StaticFixtures.Generic<>), nameof(StaticFixtures.Generic<int>.Items) },
        { typeof(StaticFixtures.Pointers), nameof(StaticFixtures.Pointers.Address) },
        { typeof(StaticFixtures.Pointers), nameof(StaticFixtures.Pointers.Holder) },
    };

    [Theory]
    [MemberData(nameof(SharedState))]
    [Trait("Req", "NFR-53")]
    public void Judge_AFieldThatIsOrHoldsSharedState_GivesAReason(Type type, string fieldName) =>
        StaticStateScan.Judge(Field(type, fieldName)).Should().NotBeNull();

    [Fact]
    [Trait("Req", "NFR-53")]
    public void Scan_ReportsEachOffender_WithItsTypeAndField()
    {
        StaticStateScan.Scan(typeof(StaticFixtures.OneOffender)).Should().ContainSingle()
            .Which.Should().Contain("StaticFixtures.OneOffender.Count");
    }

    private static FieldInfo Field(Type type, string name) =>
        type.GetField(name, _statics) ?? throw new InvalidOperationException($"{type.Name} has no static field {name}.");
}
