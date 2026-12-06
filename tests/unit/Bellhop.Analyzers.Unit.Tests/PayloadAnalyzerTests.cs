using System.Globalization;
using System.Reflection;
using Bellhop.Analyzers.Tests.TestSupport;
using Bellhop.Jobs;
using Bellhop.Serialization;
using Microsoft.CodeAnalysis;

namespace Bellhop.Analyzers.Tests;

/// <summary>
/// The oracle is the default payload serializer itself: each corpus type is compiled, an instance with every member
/// set is serialized, and what throws must be flagged while what reads back to the same JSON must not be.
/// </summary>
public sealed class PayloadAnalyzerTests
{
    // One per kind of failure the analyzer claims to detect; each must throw when serialized.
    private static readonly string[] _unserializable =
    [
        "TypeMember", "DelegateMember", "FuncMember", "IntPtrMember", "UIntPtrMember", "NullableIntPtrMember",
        "MethodInfoMember", "SerializationInfoMember", "DelegateTypedMember", "TypeInList", "TypeInArray", "DelegateDictionaryValue",
        "NestedTypeMember", "InheritedTypeMember", "IncludedTypeField", "IncludedPrivateTypeProperty",
        "TypeIgnoredOnlyWhenNull", "KeyValuePairOfType", "InterfaceMemberWithType",
        "MultiDimensionalArray",
        "ClassKeyedDictionary", "StructKeyedDictionary", "TypeKeyedDictionary", "ClassKeyedReadOnlyDictionary", "InterfaceKeyedDictionary",
        "CollidingNames", "CollidingNamesInANestedType", "CollidingWithAnInheritedName",
    ];

    [Fact]
    [Trait("Req", "TECH-110")]
    public async Task Corpus_FlagsExactlyThePayloadsThatTheDefaultSerializerCannotWrite()
    {
        var compilation = AnalyzerRun.Compile(OutputKind.DynamicallyLinkedLibrary, PayloadCorpus.Source);
        var flagged = (await AnalyzerRun.DiagnosticsAsync(compilation))
            .Where(d => d.Id == "BELLHOP004")
            .Select(AnalyzerRun.Text)
            .ToHashSet(StringComparer.Ordinal);

        var verdicts = Load(compilation).Select(type => (type.Name, Verdict: Serialize(type))).ToList();

        verdicts.Should().HaveCountGreaterThan(_unserializable.Length, "the corpus holds payloads that round-trip too");
        verdicts.Where(v => v.Verdict is null).Select(v => v.Name).Should().BeEmpty(
            "every corpus payload either fails to serialize or reads back to the same JSON, so the oracle decides each");
        verdicts.Where(v => v.Verdict == false).Select(v => v.Name).Should().BeEquivalentTo(
            _unserializable, "the corpus's failing payloads are the ones listed, one per kind the analyzer claims");
        verdicts.Where(v => v.Verdict == true).Select(v => v.Name).Where(flagged.Contains).Should().BeEmpty("a payload that round-trips is never flagged");
        _unserializable.Where(name => !flagged.Contains(name)).Should().BeEmpty("every payload that fails to serialize is flagged");
    }

    [Fact]
    [Trait("Req", "TECH-110")]
    public async Task UnserializablePayload_IsAWarningAtTheJobType_NamingTheMember()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync("""
            [JobName("notify")]
            public sealed record Notify(string To, Settings Settings) : IJob;

            public sealed record Settings(List<Action> Callbacks);
            """);

        var flagged = diagnostics.Should().ContainSingle().Subject;
        flagged.Id.Should().Be("BELLHOP004");
        flagged.Severity.Should().Be(DiagnosticSeverity.Warning);
        AnalyzerRun.Text(flagged).Should().Be("Notify");
        flagged.GetMessage(CultureInfo.InvariantCulture).Should().Be(
            "The job type 'Notify' cannot be serialized by System.Text.Json: 'Settings.Callbacks[]' has the type 'System.Action', which it does not serialize");
    }

    [Fact]
    [Trait("Req", "TECH-110")]
    public async Task PayloadWithAConverter_IsLeftToItsConverter()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync("""
            using System.Text.Json;
            using System.Text.Json.Serialization;

            [JobName("convert"), JsonConverter(typeof(ConvertedConverter))]
            public sealed record Converted(Type Kind) : IJob;

            public sealed class ConvertedConverter : JsonConverter<Converted>
            {
                public override Converted Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                    new(Type.GetType(reader.GetString()!)!);

                public override void Write(Utf8JsonWriter writer, Converted value, JsonSerializerOptions options) =>
                    writer.WriteStringValue(value.Kind.AssemblyQualifiedName);
            }
            """);

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "TECH-110")]
    public async Task TypesThatHoldOrEnumerateThemselves_OrNestWithoutEnd_AreJudgedWithoutEndlessRecursion()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync("""
            using System.Collections;

            [JobName("expanding")]
            public sealed record Expanding(Wrap<int> Root, Token Token, Pair Pair) : IJob;

            public sealed class Wrap<T>
            {
                public T? Value { get; set; }
                public Wrap<Wrap<T>>? Next { get; set; }
            }

            public sealed class Token : IEnumerable<Token>
            {
                public Token? Parent { get; set; }
                public IEnumerator<Token> GetEnumerator() => Enumerable.Empty<Token>().GetEnumerator();
                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            }

            public sealed class Pair : IEnumerable<Pair[]>
            {
                public IEnumerator<Pair[]> GetEnumerator() => Enumerable.Empty<Pair[]>().GetEnumerator();
                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            }
            """, "global using System.Linq;");

        diagnostics.Should().BeEmpty();
    }

    private static IEnumerable<Type> Load(Compilation compilation)
    {
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image, cancellationToken: TestContext.Current.CancellationToken);
        emitted.Success.Should().BeTrue();

        return Assembly.Load(image.ToArray()).GetTypes()
            .Where(t => !t.IsAbstract && typeof(IJob).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal);
    }

    // False when serializing throws, true when the payload reads back to the same JSON, null for anything else.
    private static bool? Serialize(Type type)
    {
        var serializer = new SystemTextJsonJobSerializer();
        var sample = type.GetMethod("Sample", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null)
            ?? throw new InvalidOperationException($"The corpus type {type.Name} has no static Sample().");

        string json;
        try
        {
            json = serializer.Serialize(sample, type);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return false;
        }

        try
        {
            var read = serializer.Deserialize(json, type);
            return read is not null && serializer.Serialize(read, type) == json ? true : null;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
