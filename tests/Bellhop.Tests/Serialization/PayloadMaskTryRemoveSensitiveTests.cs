using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Serialization;

namespace Bellhop.Tests.Serialization;

/// <summary>
/// <see cref="PayloadMask.TryRemoveSensitive"/>, which gives a job's payload with its [Sensitive] members left out, name
/// and value, so a job read from it holds none of their values: by the same walk as <see cref="PayloadMask.MaskJson"/>,
/// and false wherever that could not show the payload member by member. Each payload is written by the serializer whose
/// metadata gives the mask, as in <see cref="PayloadMaskTests"/>.
/// </summary>
public sealed class PayloadMaskTryRemoveSensitiveTests
{
    private const string _sourceGenerated = "a JsonSerializerContext";
    private const string _reflection = "reflection-based metadata";
    private const string _another = "another serializer, with reflection enabled";

    public static TheoryData<string> Serializers => new() { _sourceGenerated, _reflection, _another };

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-318")]
    [MemberData(nameof(Serializers))]
    public void MarkedMembers_OfNestedObjectsListElementsAndDictionaryValues_AreLeftOut_WhileDictionaryKeysAndTheRestAreKept(string how)
    {
        var job = new PayloadMaskTests.Nested
        {
            Name = "shown",
            Login = new PayloadMaskTests.Credentials { User = "u1", Secret = "s1" },
            Backups = [new PayloadMaskTests.Credentials { User = "u2", Secret = "s2" }, new PayloadMaskTests.Credentials { User = "u3" }],
            Spares = [new PayloadMaskTests.Credentials { User = "u4", Secret = "s4" }],
            ByRegion = new Dictionary<string, PayloadMaskTests.Credentials>
            {
                ["Secret"] = new() { User = "u5", Secret = "s5" },
                ["eu"] = new() { User = "u6", Secret = "s6" },
            },
            Grid = [[new PayloadMaskTests.Credentials { User = "u7", Secret = "s7" }]],
            Labels = new Dictionary<string, string> { ["Secret"] = "a label, not a member" },
        };

        var without = Removed(how, job);

        ShouldBeJson(
            without,
            """
            {
              "Name": "shown",
              "Login": {"User": "u1"},
              "Backups": [{"User": "u2"}, {"User": "u3"}],
              "Spares": [{"User": "u4"}],
              "ByRegion": {"Secret": {"User": "u5"}, "eu": {"User": "u6"}},
              "Grid": [[{"User": "u7"}]],
              "Labels": {"Secret": "a label, not a member"}
            }
            """,
            how);
        var read = (PayloadMaskTests.Nested)Serializer(how).Deserialize(without, typeof(PayloadMaskTests.Nested))!;
        new[] { read.Login, read.Backups![0], read.Spares![0], read.ByRegion!["eu"], read.Grid![0][0] }.Should().OnlyContain(
            c => c!.Secret == null, "a job read from it holds no marked value ({0})", how);
        read.Login!.User.Should().Be("u1");
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [Trait("Req", "REQ-318")]
    [MemberData(nameof(Serializers))]
    public void AMarkedMemberOfADeclaredDerivedType_IsLeftOut_InAMemberAndInACollection_AndAPositionalRecordReadsItsDefault(string how)
    {
        var job = new PayloadMaskTests.Polymorphic
        {
            Primary = new PayloadMaskTests.Card { Label = "main", Number = "4111-1111" },
            Others = [new PayloadMaskTests.Bank { Label = "savings", Iban = "DE-shown" }, new PayloadMaskTests.Card { Label = "spare", Number = "5500-0000" }],
        };

        ShouldBeJson(
            Removed(how, job),
            """
            {
              "Primary": {"$type": "card", "Label": "main"},
              "Others": [{"$type": "bank", "Label": "savings", "Iban": "DE-shown"}, {"$type": "card", "Label": "spare"}]
            }
            """,
            how);

        var positional = Removed(how, new PayloadMaskTests.Positional("shown-name", "token-1", "pin-2"));
        ShouldBeJson(positional, """{"Name":"shown-name"}""", how);
        Serializer(how).Deserialize(positional, typeof(PayloadMaskTests.Positional)).Should().Be(
            new PayloadMaskTests.Positional("shown-name", null!, null!), "its marked parameters read their defaults ({0})", how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void ANullIsKept_AMarkedMemberInAnyLetterCaseIsLeftOut_AndAWholeMarkedValueGoesWithItsName(string how)
    {
        var mask = MaskOf<PayloadMaskTests.Nested>(how);

        mask.TryRemoveSensitive("""{"Name":null,"Login":null,"Backups":[null,{"secret":"a","SECRET":"b","User":"u"}]}""", out var without).Should().BeTrue();

        ShouldBeJson(without!, """{"Name":null,"Login":null,"Backups":[null,{"User":"u"}]}""", how);
        MaskOf<PayloadMaskTests.AnyValues>(how).TryRemoveSensitive(
            """{"Pin":7,"Amount":1.5,"Flag":true,"Whole":{"User":"w","Secret":"x"},"Codes":["c"],"Headers":{"h":"v"},"Missing":null,"Plain":"p"}""",
            out var values).Should().BeTrue();
        ShouldBeJson(values!, """{"Plain":"p"}""", how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void ATypeWithNothingMarked_GivesThePayloadExactlyAsStored_WhateverItHolds(string how)
    {
        var mask = MaskOf<PayloadMaskTests.Unmarked>(how);

        foreach (var stored in new[] { "not json at all", string.Empty, "{ \"Name\" : \"n\" , \"Name\":1 }", Serializer(how).Serialize(new PayloadMaskTests.Unmarked("n", 1, ["t"]), typeof(PayloadMaskTests.Unmarked)) })
        {
            mask.TryRemoveSensitive(stored, out var without).Should().BeTrue(stored);
            without.Should().BeSameAs(stored, "nothing is left out, so the payload is given as stored");
        }
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void APayloadThatIsNotValidJson_OrHoldsAValueInAShapeItsTypeCannotHave_GivesFalse(string how)
    {
        var credentials = MaskOf<PayloadMaskTests.Credentials>(how);
        var nested = MaskOf<PayloadMaskTests.Nested>(how);

        foreach (var (mask, stored) in new[]
        {
            (credentials, "not json at all"),
            (credentials, """{"Secret": "cut-off-secret" """),
            (credentials, string.Empty),
            (credentials, "{\"Secret\": 'single-quoted'}"),
            (nested, """{"Name":"shown","Login":[{"Secret":"array-secret"}]}"""),
            (nested, """{"Name":"shown","Backups":{"Secret":"object-secret"}}"""),
            (nested, """{"Name":"shown","Spares":"scalar-secret"}"""),
        })
        {
            mask.TryRemoveSensitive(stored, out var without).Should().BeFalse("MaskJson could not show {0} member by member ({1})", stored, how);
            without.Should().BeNull();
        }
    }

    [Fact]
    [Trait("Req", "INV-124")]
    public void AnUnreadableMask_AndAMarkedExtensionDataMember_GiveFalse()
    {
        var notInContext = new PayloadMasks(new SystemTextJsonJobSerializer(PayloadMaskContext.Default)).For(typeof(PayloadMaskTests.NotInContext));
        var extras = new SystemTextJsonJobSerializer(ExtensionDataMaskContext.Default);
        var markedExtras = new PayloadMasks(extras).For(typeof(ExtensionDataMaskTests.MarkedExtras));
        var stored = extras.Serialize(
            new ExtensionDataMaskTests.MarkedExtras
            {
                Name = "shown",
                Extras = new(StringComparer.Ordinal) { ["apiKey"] = JsonSerializer.SerializeToElement("extra-secret", ExtensionDataMaskContext.Default.String) },
            },
            typeof(ExtensionDataMaskTests.MarkedExtras));

        notInContext.TryRemoveSensitive("""{"Secret":"not-in-context-secret"}""", out var unread).Should().BeFalse("no member can be told apart");
        unread.Should().BeNull();
        markedExtras.TryRemoveSensitive(stored, out var extra).Should().BeFalse("the entries cannot be told apart from the type's own members by name");
        extra.Should().BeNull();
        FluentActions.Invoking(() => notInContext.TryRemoveSensitive(null!, out _)).Should().ThrowExactly<ArgumentNullException>();
    }

    private static IJobSerializer Serializer(string how) => how switch
    {
        _sourceGenerated => new SystemTextJsonJobSerializer(PayloadMaskContext.Default),
        _reflection => new SystemTextJsonJobSerializer(),
        _ => new ReflectionSerializer(),
    };

    private static PayloadMask MaskOf<T>(string how) => new PayloadMasks(Serializer(how)).For(typeof(T));

    private static string Removed<T>(string how, T job)
        where T : notnull
    {
        var serializer = Serializer(how);
        new PayloadMasks(serializer).For(typeof(T)).TryRemoveSensitive(serializer.Serialize(job, typeof(T)), out var without).Should().BeTrue(how);
        return without!;
    }

    private static void ShouldBeJson(string actual, string expected, string because) =>
        JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected)).Should().BeTrue(
            "the payload without its marked members is {0} ({1}), expected {2}", actual, because, expected);

    /// <summary>A serializer that is not the System.Text.Json one Bellhop knows, writing with reflection-based defaults.</summary>
    private sealed class ReflectionSerializer : IJobSerializer
    {
        public string Serialize(object job, Type jobType) => JsonSerializer.Serialize(job, jobType);

        public object? Deserialize(string payload, Type jobType) => JsonSerializer.Deserialize(payload, jobType);
    }
}
