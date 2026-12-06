using System.CodeDom.Compiler;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Bellhop.StaticState.Tests;

/// <summary>The scan's rule, on fixture fields whose verdict is known, so a pass of the real scan means something.</summary>
public sealed class StaticStateScanTests
{
    private const BindingFlags _statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    public static TheoryData<string, string> SharedState => new()
    {
        { nameof(StaticFixtures.NotReadonly), "not readonly" },
        { nameof(StaticFixtures.ArrayWithElements), "array with elements" },
        { nameof(StaticFixtures.List), "field List`1.* of the value is not readonly" },
        { nameof(StaticFixtures.CompletedTask), "Task" },
        { nameof(StaticFixtures.AsyncLocal), "AsyncLocal" },
        { nameof(StaticFixtures.ThreadLocal), "ThreadLocal" },
        { nameof(StaticFixtures.ActivitySource), "field ActivitySource.* of the value*" },
        { nameof(StaticFixtures.Meter), "field Meter.* of the value*" },
        { nameof(StaticFixtures.SettableClass), "field Settable.<Value>k__BackingField of the value is not readonly" },
        { nameof(StaticFixtures.Closure), "target of the delegate: field *.list of the value is not readonly" },
        { nameof(StaticFixtures.WrappedLists), "element 0 of the ReadOnlyCollection`1: field List`1.* of the value is not readonly" },
        { nameof(StaticFixtures.Seeded), "Random" },
        { nameof(StaticFixtures.SharedRandom), "target of the delegate: Random" },
        { nameof(StaticFixtures.PerThread), "ThreadStatic" },
        { nameof(StaticFixtures.FromAnotherGenerator), "field List`1.* of the value is not readonly" },
        { nameof(StaticFixtures.Changed), "not readonly" },
        { "<Items>k__BackingField", "field List`1.* of the value is not readonly" },
    };

    public static TheoryData<string> NotSharedState => new()
    {
        nameof(StaticFixtures.Constant),
        nameof(StaticFixtures.Interval),
        nameof(StaticFixtures.Id),
        nameof(StaticFixtures.Name),
        nameof(StaticFixtures.Empty),
        nameof(StaticFixtures.Wrapped),
        nameof(StaticFixtures.EmptyDictionary),
        nameof(StaticFixtures.Frozen),
        nameof(StaticFixtures.FrozenMap),
        nameof(StaticFixtures.Immutable),
        nameof(StaticFixtures.DefaultImmutable),
        nameof(StaticFixtures.CollectionExpression),
        nameof(StaticFixtures.Pair),
        nameof(StaticFixtures.Record),
        nameof(StaticFixtures.Cycle),
        nameof(StaticFixtures.Reflected),
        nameof(StaticFixtures.Letters),
        nameof(StaticFixtures.FromTheLoggingGenerator),
    };

    [Theory]
    [MemberData(nameof(SharedState))]
    [Trait("Req", "NFR-53")]
    public void Judge_AFieldThatIsOrHoldsSharedState_GivesTheReason(string fieldName, string reason)
    {
        var field = Field(typeof(StaticFixtures), fieldName);

        StaticStateScan.Judge(field).Should().Match(reason);
    }

    [Theory]
    [MemberData(nameof(NotSharedState))]
    [Trait("Req", "NFR-53")]
    public void Judge_AFieldThatNothingCanChange_GivesNoReason(string fieldName)
    {
        var field = Field(typeof(StaticFixtures), fieldName);

        StaticStateScan.Judge(field).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "NFR-53")]
    public void Judge_LambdasAndComparersWithNoCapture_GiveNoReason()
    {
        var fields = typeof(StaticFixtures.Lambdas).GetFields(_statics);

        fields.Should().HaveCount(3).And.AllSatisfy(field => StaticStateScan.Judge(field).Should().BeNull(field.Name));
    }

    [Fact]
    [Trait("Req", "NFR-53")]
    public void Scan_SkipsTheCompilersLambdaCaches_ThoughTheyAreNotReadonly()
    {
        var caches = typeof(StaticFixtures.Lambdas).GetNestedTypes(BindingFlags.NonPublic)
            .Where(type => type.IsDefined(typeof(CompilerGeneratedAttribute)))
            .SelectMany(type => type.GetFields(_statics))
            .ToList();

        caches.Should().Contain(field => !field.IsInitOnly, "else this test proves nothing");
        StaticStateScan.Scan(typeof(StaticFixtures.Lambdas)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "NFR-53")]
    public void Judge_OnAnOpenGenericType_JudgesTheFieldByItsDeclaredType()
    {
        var generic = typeof(StaticFixtures.Generic<>);

        StaticStateScan.Judge(Field(generic, nameof(StaticFixtures.Generic<int>.Readable))).Should().BeNull();
        StaticStateScan.Judge(Field(generic, nameof(StaticFixtures.Generic<int>.Items))).Should().Be("List`1 on an open generic type, whose value cannot be read");
    }

    [Theory]
    [InlineData("Address", "pointer")]
    [InlineData("Function", "pointer")]
    [InlineData("Holder", "field Box.Address of the value: pointer")]
    [Trait("Req", "NFR-53")]
    public void Judge_APointerField_IsSharedState_AndIsNotReadThrough(string fieldName, string reason)
    {
        var field = Field(typeof(StaticFixtures.Pointers), fieldName);

        StaticStateScan.Judge(field).Should().Be(reason);
    }

    [Fact]
    [Trait("Req", "NFR-53")]
    public void Scan_ReportsEachOffender_WithItsAssemblyTypeFieldAndReason_AndSkipsConstants()
    {
        StaticStateScan.Scan(typeof(StaticFixtures.OneOffender)).Should().Equal(
            "Bellhop.StaticState.Unit.Tests: Bellhop.StaticState.Tests.StaticFixtures.OneOffender.Count — not readonly");
    }

    [Fact]
    [Trait("Req", "NFR-53")]
    public void Judge_RefusesAnInstanceField()
    {
        var field = typeof(StaticFixtures.Point).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)[0];

        FluentActions.Invoking(() => StaticStateScan.Judge(field)).Should().Throw<ArgumentException>();
    }

    [Fact]
    [Trait("Req", "NFR-53")]
    public void TheGeneratorsTheScanTrusts_MarkTheirFieldsInTheBellhopAssemblies_SoTheExemptionMatchesSomething()
    {
        var tools = BellhopAssemblies.Load().Assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .SelectMany(type => type.GetFields(_statics).Select(field => (Field: field, Tool: ToolOf(field))))
            .Where(found => found.Tool is not null)
            .ToList();

        string[] trusted = ["Microsoft.Extensions.Logging.Generators", "Microsoft.Extensions.Configuration.Binder.SourceGeneration"];
        tools.Select(found => found.Tool).Distinct().Should().Contain(trusted, "LoggerMessage caches its formatters, and the binder its key sets, in static fields");
        tools.Where(found => trusted.Contains(found.Tool))
            .Should().AllSatisfy(found => StaticStateScan.IsExempt(found.Field).Should().BeTrue(found.Field.Name));

        static string? ToolOf(FieldInfo field)
        {
            for (MemberInfo? member = field; member is not null; member = member.DeclaringType)
            {
                if (member.GetCustomAttribute<GeneratedCodeAttribute>() is { } generated)
                {
                    return generated.Tool;
                }
            }

            return null;
        }
    }

    private static FieldInfo Field(Type type, string name) =>
        type.GetField(name, _statics) ?? throw new InvalidOperationException($"{type.Name} has no static field {name}.");
}
