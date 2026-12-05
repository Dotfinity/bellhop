using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Bellhop.Attributes;
using Bellhop.Serialization;

namespace Bellhop.Tests.Serialization;

/// <summary>
/// A job type's payload mask, read from the System.Text.Json metadata of the serializer that writes its payloads: a
/// JsonSerializerContext's, reflection-based metadata, or, for another serializer, reflection-based metadata when
/// reflection is enabled (as it is in tests). Each payload is written by that serializer, then masked as the dashboard
/// shows it; a payload stored by anyone is masked by its JSON names in any letter case.
/// </summary>
public sealed class PayloadMaskTests
{
    private const string _sourceGenerated = "a JsonSerializerContext";
    private const string _reflection = "reflection-based metadata";
    private const string _another = "another serializer, with reflection enabled";

    private static readonly string _backslash = ((char)92).ToString();

    public static TheoryData<string> Serializers => new() { _sourceGenerated, _reflection, _another };

    public static TheoryData<string> SystemTextJsonSerializers => new() { _sourceGenerated, _reflection };

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void APositionalRecordsParameter_IsMasked_MarkedWithOrWithoutThePropertyTarget_AndTheOtherMembersAreShown(string how)
    {
        var masked = Masked(how, new Positional("shown-name", "token-1", "pin-2"));

        ShouldBeJson(masked, """{"Name":"shown-name","Token":"***","Pin":"***"}""", how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void SensitiveMembersOfNestedObjects_CollectionElements_AndDictionaryValues_AreMasked_WhileDictionaryKeysAreKept(string how)
    {
        var job = new Nested
        {
            Name = "shown",
            Login = new Credentials { User = "u1", Secret = "s1" },
            Backups = [new Credentials { User = "u2", Secret = "s2" }, new Credentials { User = "u3" }],
            Spares = [new Credentials { User = "u4", Secret = "s4" }],
            ByRegion = new Dictionary<string, Credentials>
            {
                ["Secret"] = new() { User = "u5", Secret = "s5" },
                ["eu"] = new() { User = "u6", Secret = "s6" },
            },
            Grid = [[new Credentials { User = "u7", Secret = "s7" }]],
            Labels = new Dictionary<string, string> { ["Secret"] = "a label, not a member" },
        };

        var masked = Masked(how, job);

        ShouldBeJson(
            masked,
            """
            {
              "Name": "shown",
              "Login": {"User": "u1", "Secret": "***"},
              "Backups": [{"User": "u2", "Secret": "***"}, {"User": "u3", "Secret": null}],
              "Spares": [{"User": "u4", "Secret": "***"}],
              "ByRegion": {"Secret": {"User": "u5", "Secret": "***"}, "eu": {"User": "u6", "Secret": "***"}},
              "Grid": [[{"User": "u7", "Secret": "***"}]],
              "Labels": {"Secret": "a label, not a member"}
            }
            """,
            how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void AMemberOfADerivedTypeDeclaredWithJsonDerivedType_IsMasked_InAMemberAndInACollection(string how)
    {
        var job = new Polymorphic
        {
            Primary = new Card { Label = "main", Number = "4111-1111" },
            Others = [new Bank { Label = "savings", Iban = "DE-shown" }, new Card { Label = "spare", Number = "5500-0000" }],
        };

        var masked = Masked(how, job);

        ShouldBeJson(
            masked,
            """
            {
              "Primary": {"$type": "card", "Label": "main", "Number": "***"},
              "Others": [{"$type": "bank", "Label": "savings", "Iban": "DE-shown"}, {"$type": "card", "Label": "spare", "Number": "***"}]
            }
            """,
            how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void TheDerivedTypes_AreMatchedByName_SoAMemberAnotherDerivedTypeMarks_IsMaskedToo(string how)
    {
        // A bank has no Number, but a card's is marked: the union of the declared types masks more, never less.
        var mask = MaskOf<Polymorphic>(how);

        var masked = mask.MaskJson("""{"Primary":{"$type":"bank","Label":"savings","Iban":"DE-shown","Number":"stray"}}""");

        masked.Should().Be("""{"Primary":{"$type":"bank","Label":"savings","Iban":"DE-shown","Number":"***"}}""", how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void ARecursiveType_IsMaskedAtEveryDepth(string how)
    {
        var job = new Tree
        {
            Label = "root",
            Key = "k0",
            Children = [new Tree { Label = "child", Key = "k1", Next = new Tree { Label = "next", Key = "k2", Children = [new Tree { Label = "leaf", Key = "k3" }] } }],
        };

        var masked = Masked(how, job);

        ShouldBeJson(
            masked,
            """
            {
              "Label": "root", "Key": "***", "Next": null,
              "Children": [{
                "Label": "child", "Key": "***", "Children": null,
                "Next": {"Label": "next", "Key": "***", "Next": null, "Children": [{"Label": "leaf", "Key": "***", "Children": null, "Next": null}]}
              }]
            }
            """,
            how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void ASensitiveValueOfAnyJsonType_BecomesTheMask_AnObjectOrArrayWhole_WhileANullStaysNull(string how)
    {
        var set = new AnyValues
        {
            Pin = 4821,
            Amount = 12.50m,
            Flag = false,
            Whole = new Credentials { User = "inside-user", Secret = "inside-secret" },
            Codes = ["c-1", "c-2"],
            Headers = new Dictionary<string, string> { ["X-Key"] = "header-value" },
            Plain = "shown",
        };
        var unset = new AnyValues { Plain = "shown" };

        ShouldBeJson(
            Masked(how, set),
            """{"Pin":"***","Amount":"***","Flag":"***","Whole":"***","Codes":"***","Headers":"***","Missing":null,"Plain":"shown"}""",
            how);
        ShouldBeJson(
            Masked(how, unset),
            """{"Pin":null,"Amount":"***","Flag":"***","Whole":null,"Codes":null,"Headers":null,"Missing":null,"Plain":"shown"}""",
            "a nullable value type, an object, a collection and a string that are null stay null, " + how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void AMemberRenamedWithJsonPropertyName_IsMaskedUnderItsJsonName(string how)
    {
        var masked = Masked(how, new Renamed { ApiKey = "renamed-secret", ApiKeyHint = "hint" });

        ShouldBeJson(masked, """{"api_key_v2":"***","ApiKeyHint":"hint"}""", how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(SystemTextJsonSerializers))]
    public void ANamingPolicy_IsHonoured_SoAMemberWrittenInSnakeCase_IsMasked(string how)
    {
        IJobSerializer serializer = how == _sourceGenerated
            ? new SystemTextJsonJobSerializer(SnakePayloadMaskContext.Default)
            : new SystemTextJsonJobSerializer(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        var payload = serializer.Serialize(new SnakeCased { ApiKey = "snake-secret", ApiKeyHint = "hint" }, typeof(SnakeCased));

        var masked = new PayloadMasks(serializer).For(typeof(SnakeCased)).MaskJson(payload);

        payload.Should().Contain("\"api_key\"", "the policy wrote the member's name");
        ShouldBeJson(masked, """{"api_key":"***","api_key_hint":"hint"}""", how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void AnOverrideOfAPropertyMarkedInItsBaseType_IsMasked(string how)
    {
        var masked = Masked(how, new DerivedAccount { Secret = "overridden-secret", Owner = "owner" });

        ShouldBeJson(masked, """{"Secret":"***","Owner":"owner"}""", how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void AMemberNameRepeatedInAnyLetterCase_IsMaskedEveryTimeItOccurs_AtTheTopAndNested(string how)
    {
        var mask = MaskOf<Nested>(how);
        const string stored = """{"Name":"n","login":{"user":"a","SECRET":"x1","secret":"x2"},"LOGIN":{"Secret":"x3","sEcReT":"x4"},"Login":null}""";

        var masked = mask.MaskJson(stored);

        masked.Should().Be(
            """{"Name":"n","login":{"user":"a","SECRET":"***","secret":"***"},"LOGIN":{"Secret":"***","sEcReT":"***"},"Login":null}""",
            "a serializer may read any of them ({0})",
            how);
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void ATypeWithNoSensitiveMember_HasNoMask_AndItsPayloadIsReturnedExactlyAsStored(string how)
    {
        var mask = MaskOf<Unmarked>(how);
        var odd = "{ \"Name\" : \"a" + _backslash + "u0041\" , \"Name\":1,\"Tags\" :[ 1 ,2 ] }";

        mask.Should().BeSameAs(PayloadMask.None, how);
        mask.IsEmpty.Should().BeTrue();
        foreach (var stored in new[] { odd, "not json at all", string.Empty, Serializer(how).Serialize(new Unmarked("n", 1, ["t"]), typeof(Unmarked)) })
        {
            mask.MaskJson(stored).Should().BeSameAs(stored, "a payload with nothing to mask is shown byte for byte as stored");
            mask.SensitiveValues(stored).Should().BeEmpty();
            mask.MaskerFor(stored).Should().BeNull();
        }
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void APayloadThatIsNotValidJson_ForATypeWithAMask_IsReplacedByTheNotice_AndGivesNoValueToMaskElsewhere(string how)
    {
        var mask = MaskOf<Credentials>(how);

        foreach (var stored in new[] { "not json at all", """{"Secret": "cut-off-secret" """, string.Empty, "{\"Secret\": 'single-quoted'}" })
        {
            mask.MaskJson(stored).Should().Be(PayloadMask.UnreadablePayload, "a payload that cannot be read cannot be masked: {0}", stored);
            mask.SensitiveValues(stored).Should().BeEmpty(stored);
            mask.MaskerFor(stored).Should().BeNull(stored);
        }
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void AValueStoredInAShapeItsTypeCannotHave_ByAWriterOtherThanTheSerializer_IsMaskedWhole(string how)
    {
        var mask = MaskOf<Nested>(how);
        const string stored = """{"Name":"shown","Login":[{"Secret":"array-secret"}],"Backups":{"Secret":"object-secret"},"Spares":"scalar-secret"}""";

        var masked = mask.MaskJson(stored);

        ShouldBeJson(masked, """{"Name":"shown","Login":"***","Backups":"***","Spares":"***"}""", how);
        mask.SensitiveValues(stored).Should().Contain(["array-secret", "object-secret", "scalar-secret"]);
    }

    [Fact]
    [Trait("Req", "INV-124")]
    public void AJobTypeTheContextDoesNotInclude_IsUnreadable_SoItsPayloadIsNotShown_AndNoValueIsMaskedElsewhere()
    {
        var masks = new PayloadMasks(new SystemTextJsonJobSerializer(PayloadMaskContext.Default));
        const string stored = """{"Secret":"not-in-context-secret"}""";

        var mask = masks.For(typeof(NotInContext));

        mask.Should().BeSameAs(PayloadMask.Unreadable);
        mask.IsEmpty.Should().BeFalse("the type may have marked members");
        mask.MaskJson(stored).Should().Be(PayloadMask.UnreadablePayload);
        mask.SensitiveValues(stored).Should().BeEmpty("no value can be told apart");
        mask.MaskerFor(stored).Should().BeNull();
        masks.For(typeof(Credentials)).IsEmpty.Should().BeFalse("a type the context includes is read");
    }

    [Theory]
    [Trait("Req", "INV-124")]
    [MemberData(nameof(Serializers))]
    public void TheSensitiveValues_AreTheStringsAndNumbersUnderSensitiveMembers_AsReadAndAsEscaped_DistinctAndLongestFirst(string how)
    {
        var e = (char)0xE9;
        var escapedE = _backslash + "u00e9";
        var stored =
            "{\"Text\":\"long-secret-text\",\"Quoted\":\"say " + _backslash + "\"hi" + _backslash + "\" <b>\",\"Number\":40213,\"Amount\":12.50," +
            "\"Flag\":true,\"Missing\":null,\"Empty\":\"\",\"Codes\":[\"c-1\",\"long-secret-text\",\"c-22\",\"" + escapedE + "t" + escapedE + "-code\"]," +
            "\"Whole\":{\"User\":\"whole-user\",\"Secret\":\"ws\"},\"Plain\":\"plain-text\",\"Login\":{\"User\":\"login-user\",\"Secret\":\"login-secret\"}}";

        var values = MaskOf<Secrets>(how).SensitiveValues(stored);

        values.Should().Equal(
            [
                escapedE + "t" + escapedE + "-code",
                "long-secret-text",
                "say " + _backslash + "\"hi" + _backslash + "\" <b>",
                "login-secret",
                "say \"hi\" <b>",
                "whole-user",
                $"{e}t{e}-code",
                "12.50",
                "40213",
                "c-22",
                "c-1",
                "ws",
            ],
            "strings as they read and as escaped in the stored JSON, numbers as written; no boolean, null or empty string; each once, longest first ({0})",
            how);
    }

    private static IJobSerializer Serializer(string how) => how switch
    {
        _sourceGenerated => new SystemTextJsonJobSerializer(PayloadMaskContext.Default),
        _reflection => new SystemTextJsonJobSerializer(),
        _ => new ReflectionSerializer(),
    };

    private static PayloadMask MaskOf<T>(string how) => new PayloadMasks(Serializer(how)).For(typeof(T));

    private static string Masked<T>(string how, T job)
        where T : notnull
    {
        var serializer = Serializer(how);
        return new PayloadMasks(serializer).For(typeof(T)).MaskJson(serializer.Serialize(job, typeof(T)));
    }

    private static void ShouldBeJson(string actual, string expected, string because) =>
        JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected)).Should().BeTrue(
            "the mask gives {0} ({1}), expected {2}", actual, because, expected);

    /// <summary>A serializer that is not the System.Text.Json one Bellhop knows, writing with reflection-based defaults.</summary>
    private sealed class ReflectionSerializer : IJobSerializer
    {
        public string Serialize(object job, Type jobType) => JsonSerializer.Serialize(job, jobType);

        public object? Deserialize(string payload, Type jobType) => JsonSerializer.Deserialize(payload, jobType);
    }

    public sealed record Positional(string Name, [Sensitive] string Token, [property: Sensitive] string Pin);

    public sealed class Credentials
    {
        public string? User { get; init; }

        [Sensitive]
        public string? Secret { get; init; }
    }

    public sealed class Nested
    {
        public string? Name { get; init; }

        public Credentials? Login { get; init; }

        public List<Credentials>? Backups { get; init; }

        public Credentials[]? Spares { get; init; }

        public Dictionary<string, Credentials>? ByRegion { get; init; }

        public List<List<Credentials>>? Grid { get; init; }

        public Dictionary<string, string>? Labels { get; init; }
    }

    [JsonDerivedType(typeof(Card), "card")]
    [JsonDerivedType(typeof(Bank), "bank")]
    public abstract class PayMethod
    {
        public string? Label { get; init; }
    }

    public sealed class Card : PayMethod
    {
        [Sensitive]
        public string? Number { get; init; }
    }

    public sealed class Bank : PayMethod
    {
        public string? Iban { get; init; }
    }

    public sealed class Polymorphic
    {
        public PayMethod? Primary { get; init; }

        public List<PayMethod>? Others { get; init; }
    }

    public sealed class Tree
    {
        public string? Label { get; init; }

        [Sensitive]
        public string? Key { get; init; }

        public List<Tree>? Children { get; init; }

        public Tree? Next { get; init; }
    }

    public sealed class AnyValues
    {
        [Sensitive]
        public int? Pin { get; init; }

        [Sensitive]
        public decimal Amount { get; init; }

        [Sensitive]
        public bool Flag { get; init; }

        [Sensitive]
        public Credentials? Whole { get; init; }

        [Sensitive]
        public List<string>? Codes { get; init; }

        [Sensitive]
        public Dictionary<string, string>? Headers { get; init; }

        [Sensitive]
        public string? Missing { get; init; }

        public string? Plain { get; init; }
    }

    public sealed class Renamed
    {
        [Sensitive]
        [JsonPropertyName("api_key_v2")]
        public string? ApiKey { get; init; }

        public string? ApiKeyHint { get; init; }
    }

    public sealed class SnakeCased
    {
        [Sensitive]
        public string? ApiKey { get; init; }

        public string? ApiKeyHint { get; init; }
    }

    public class BaseAccount
    {
        [Sensitive]
        public virtual string? Secret { get; init; }

        public string? Owner { get; init; }
    }

    public sealed class DerivedAccount : BaseAccount
    {
        public override string? Secret { get; init; }
    }

    public sealed record Unmarked(string Name, int Count, List<string> Tags);

    public sealed class Secrets
    {
        [Sensitive]
        public string? Text { get; init; }

        [Sensitive]
        public string? Quoted { get; init; }

        [Sensitive]
        public long Number { get; init; }

        [Sensitive]
        public decimal Amount { get; init; }

        [Sensitive]
        public bool Flag { get; init; }

        [Sensitive]
        public string? Missing { get; init; }

        [Sensitive]
        public string? Empty { get; init; }

        [Sensitive]
        public List<string>? Codes { get; init; }

        [Sensitive]
        public Credentials? Whole { get; init; }

        public string? Plain { get; init; }

        public Credentials? Login { get; init; }
    }

    public sealed class NotInContext
    {
        [Sensitive]
        public string? Secret { get; init; }
    }
}

[JsonSerializable(typeof(PayloadMaskTests.Positional))]
[JsonSerializable(typeof(PayloadMaskTests.Nested))]
[JsonSerializable(typeof(PayloadMaskTests.Polymorphic))]
[JsonSerializable(typeof(PayloadMaskTests.Tree))]
[JsonSerializable(typeof(PayloadMaskTests.AnyValues))]
[JsonSerializable(typeof(PayloadMaskTests.Renamed))]
[JsonSerializable(typeof(PayloadMaskTests.DerivedAccount))]
[JsonSerializable(typeof(PayloadMaskTests.Unmarked))]
[JsonSerializable(typeof(PayloadMaskTests.Secrets))]
internal sealed partial class PayloadMaskContext : JsonSerializerContext;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(PayloadMaskTests.SnakeCased))]
internal sealed partial class SnakePayloadMaskContext : JsonSerializerContext;
