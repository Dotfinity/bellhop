namespace Bellhop.Analyzers.Tests.TestSupport;

/// <summary>
/// Payload types for the serializer oracle, each with a Sample() that sets every member. The failing ones cover each
/// kind of failure the analyzer claims; the rest round-trip, and sit close to a failing kind where one can.
/// </summary>
public static class PayloadCorpus
{
    public const string Source = """
        using System.Reflection;
        using System.Runtime.Serialization;
        using System.Text.Json;
        using System.Text.Json.Serialization;

        #pragma warning disable SYSLIB0050

        // A member of a type System.Text.Json never serializes.
        [JobName("c1")] public sealed record TypeMember(Type Kind) : IJob { public static object Sample() => new TypeMember(typeof(int)); }
        [JobName("c2")] public sealed record DelegateMember(Action Callback) : IJob { public static object Sample() => new DelegateMember(() => { }); }
        [JobName("c3")] public sealed record FuncMember(Func<int> Compute) : IJob { public static object Sample() => new FuncMember(() => 1); }
        [JobName("c4")] public sealed record IntPtrMember(nint Handle) : IJob { public static object Sample() => new IntPtrMember(1); }
        [JobName("c5")] public sealed record UIntPtrMember(UIntPtr Handle) : IJob { public static object Sample() => new UIntPtrMember(1); }
        [JobName("c6")] public sealed record NullableIntPtrMember(nint? Handle) : IJob { public static object Sample() => new NullableIntPtrMember(1); }
        [JobName("c7")] public sealed record MethodInfoMember(MethodInfo Method) : IJob { public static object Sample() => new MethodInfoMember(typeof(object).GetMethod("ToString")!); }
        [JobName("c8")] public sealed record SerializationInfoMember(SerializationInfo Info) : IJob { public static object Sample() => new SerializationInfoMember(new SerializationInfo(typeof(int), new FormatterConverter())); }
        [JobName("c9")] public sealed record TypeInList(List<Type> Kinds) : IJob { public static object Sample() => new TypeInList([typeof(int)]); }
        [JobName("c10")] public sealed record TypeInArray(Type[] Kinds) : IJob { public static object Sample() => new TypeInArray([typeof(int)]); }
        [JobName("c11")] public sealed record DelegateDictionaryValue(Dictionary<string, Action> Callbacks) : IJob { public static object Sample() => new DelegateDictionaryValue(new Dictionary<string, Action> { ["a"] = () => { } }); }
        [JobName("c12")] public sealed record NestedTypeMember(KindHolder Holder) : IJob { public static object Sample() => new NestedTypeMember(new KindHolder(typeof(int))); }
        [JobName("c13")] public sealed class InheritedTypeMember : KindBase, IJob { public static object Sample() => new InheritedTypeMember { Kind = typeof(int) }; }
        [JobName("c14")] public sealed class IncludedTypeField : IJob { [JsonInclude] public Type Kind = typeof(int); public static object Sample() => new IncludedTypeField(); }
        [JobName("c15")] public sealed class IncludedPrivateTypeProperty : IJob { [JsonInclude] private Type Kind { get; set; } = typeof(int); public static object Sample() => new IncludedPrivateTypeProperty(); }
        [JobName("c16")] public sealed class TypeIgnoredOnlyWhenNull : IJob { [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Type? Kind { get; set; } public static object Sample() => new TypeIgnoredOnlyWhenNull { Kind = typeof(int) }; }
        [JobName("c17")] public sealed record KeyValuePairOfType(KeyValuePair<Type, int> Pair) : IJob { public static object Sample() => new KeyValuePairOfType(new KeyValuePair<Type, int>(typeof(int), 1)); }
        [JobName("c18")] public sealed record InterfaceMemberWithType(IKindHolder Holder) : IJob { public static object Sample() => new InterfaceMemberWithType(new KindHolder(typeof(int))); }

        [JobName("c27")] public sealed record DelegateTypedMember(Delegate Run) : IJob { public static object Sample() => new DelegateTypedMember((Action)(() => { })); }

        // A multi-dimensional array.
        [JobName("c19")] public sealed record MultiDimensionalArray(int[,] Grid) : IJob { public static object Sample() => new MultiDimensionalArray(new int[1, 1]); }

        // A dictionary keyed by a type that has no conversion to a property name.
        [JobName("c20")] public sealed record ClassKeyedDictionary(Dictionary<Key, int> Counts) : IJob { public static object Sample() => new ClassKeyedDictionary(new Dictionary<Key, int> { [new Key(1)] = 1 }); }
        [JobName("c21")] public sealed record StructKeyedDictionary(Dictionary<StructKey, int> Counts) : IJob { public static object Sample() => new StructKeyedDictionary(new Dictionary<StructKey, int> { [new StructKey(1)] = 1 }); }
        [JobName("c22")] public sealed record TypeKeyedDictionary(Dictionary<Type, int> Counts) : IJob { public static object Sample() => new TypeKeyedDictionary(new Dictionary<Type, int> { [typeof(int)] = 1 }); }
        [JobName("c23")] public sealed record ClassKeyedReadOnlyDictionary(IReadOnlyDictionary<Key, int> Counts) : IJob { public static object Sample() => new ClassKeyedReadOnlyDictionary(new Dictionary<Key, int> { [new Key(1)] = 1 }); }

        [JobName("c28")] public sealed record InterfaceKeyedDictionary(Dictionary<IKindHolder, int> Counts) : IJob { public static object Sample() => new InterfaceKeyedDictionary(new Dictionary<IKindHolder, int> { [new KindHolder(typeof(int))] = 1 }); }

        // Two members with one JSON name.
        [JobName("c24")] public sealed class CollidingNames : IJob { [JsonPropertyName("B")] public int A { get; set; } public int B { get; set; } public static object Sample() => new CollidingNames { A = 1, B = 2 }; }
        [JobName("c25")] public sealed record CollidingNamesInANestedType(Clashing Inner) : IJob { public static object Sample() => new CollidingNamesInANestedType(new Clashing { A = 1, B = 2 }); }
        [JobName("c26")] public sealed class CollidingWithAnInheritedName : IdBase, IJob { [JsonPropertyName("Id")] public int Other { get; set; } public static object Sample() => new CollidingWithAnInheritedName { Id = 1, Other = 2 }; }

        // Payloads that round-trip.
        [JobName("r1")] public sealed record Primitives(int Count, string Name, Guid Id, DateTimeOffset At, TimeSpan Span, decimal Price, DayOfWeek Day, Uri Link, double Ratio, char Initial) : IJob
        {
            public static object Sample() => new Primitives(1, "a", Guid.Parse("8a1e6c2b-0d4f-4b8e-9c1a-2f3e4d5c6b7a"), new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), TimeSpan.FromMinutes(5), 1.5m, DayOfWeek.Monday, new Uri("https://example.com/"), 0.5, 'x');
        }

        [JobName("r2")] public sealed record Collections(List<int> List, int[] Array, int[][] Jagged, HashSet<string> Set, IReadOnlyList<string> ReadOnly) : IJob
        {
            public static object Sample() => new Collections([1], [2], [[3]], ["a"], ["b"]);
        }

        [JobName("r3")] public sealed record Dictionaries(Dictionary<string, int> ByName, Dictionary<Guid, string> ById, Dictionary<DayOfWeek, int> ByDay, Dictionary<int, List<string>> ByNumber, Dictionary<TimeSpan, int> BySpan) : IJob
        {
            public static object Sample() => new Dictionaries(new() { ["a"] = 1 }, new() { [Guid.Parse("8a1e6c2b-0d4f-4b8e-9c1a-2f3e4d5c6b7a")] = "b" }, new() { [DayOfWeek.Friday] = 2 }, new() { [3] = ["c"] }, new() { [TimeSpan.FromSeconds(1)] = 4 });
        }

        [JobName("r4")] public sealed record NestedRecords(Address Address) : IJob { public static object Sample() => new NestedRecords(new Address("Main", new Geo(1.5))); }
        [JobName("r5")] public sealed class IgnoredType : IJob { [JsonIgnore] public Type? Kind { get; set; } public int Count { get; set; } public static object Sample() => new IgnoredType { Kind = typeof(int), Count = 1 }; }
        [JobName("r6")] public sealed record ConvertedTypeMember([property: JsonConverter(typeof(TypeNameConverter))] Type Kind) : IJob { public static object Sample() => new ConvertedTypeMember(typeof(int)); }
        [JobName("r7")] public sealed class HiddenTypeMember : KindBase, IJob { public new string Kind { get; set; } = ""; public static object Sample() => new HiddenTypeMember { Kind = "int" }; }
        [JobName("r8")] public sealed class PrivateTypeMember : IJob { private Type Kind { get; } = typeof(int); public int Count { get; set; } public static object Sample() => new PrivateTypeMember { Count = 1 }; }
        [JobName("r9")] public struct PublicFieldsNotIncluded : IJob { public Type Kind; public int Count { get; set; } public static object Sample() => new PublicFieldsNotIncluded { Kind = typeof(int), Count = 1 }; }
        [JobName("r10")] public sealed class StaticTypeMember : IJob { public static Type Kind { get; } = typeof(int); public int Count { get; set; } public static object Sample() => new StaticTypeMember { Count = 1 }; }
        [JobName("r11")] public sealed class CaseDistinctNames : IJob { public int A { get; set; } [JsonPropertyName("a")] public int B { get; set; } public static object Sample() => new CaseDistinctNames { A = 1, B = 2 }; }
        [JobName("r12")] public sealed class WriteOnlyTypeMember : IJob { public Type Kind { set { } } public int Count { get; set; } public static object Sample() => new WriteOnlyTypeMember { Kind = typeof(int), Count = 1 }; }
        [JobName("r13")] public sealed record Tree(Node Root) : IJob { public static object Sample() => new Tree(new Node("root", [new Node("leaf", [])])); }
        [JobName("r14")] public sealed record ObjectMember(object Value) : IJob { public static object Sample() => new ObjectMember(5); }
        [JobName("r15")] public sealed record KeyValuePairOfStrings(KeyValuePair<string, int> Pair) : IJob { public static object Sample() => new KeyValuePairOfStrings(new KeyValuePair<string, int>("a", 1)); }
        [JobName("r16")] public sealed record NullableValues(int? Count, DateTime? At) : IJob { public static object Sample() => new NullableValues(1, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)); }
        [JobName("r17")] public sealed class ExplicitInterfaceType : IKindHolder, IJob { Type IKindHolder.Kind => typeof(int); public int Count { get; set; } public static object Sample() => new ExplicitInterfaceType { Count = 1 }; }
        [JobName("r18")] public sealed class IndexerOfTypes : IJob { public Type this[int index] => typeof(int); public int Count { get; set; } public static object Sample() => new IndexerOfTypes { Count = 1 }; }
        [JobName("r19")] public struct StructJob : IJob { public int X { get; set; } public string Y { get; set; } public static object Sample() => new StructJob { X = 1, Y = "a" }; }
        [JobName("r20")] public sealed record Compute(int X) : IJob<int> { public static object Sample() => new Compute(1); }
        [JobName("r21")] public sealed record EnumKeyedReadOnlyDictionary(IReadOnlyDictionary<DayOfWeek, Address> ByDay) : IJob { public static object Sample() => new EnumKeyedReadOnlyDictionary(new Dictionary<DayOfWeek, Address> { [DayOfWeek.Sunday] = new Address("Main", new Geo(1)) }); }
        [JobName("r22")] public sealed record JaggedOfRecords(Geo[][] Grid) : IJob { public static object Sample() => new JaggedOfRecords([[new Geo(2)]]); }

        [JobName("r23")] public sealed class TypeIgnoredWhenWriting : IJob { [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)] public Type? Kind { get; set; } public int Count { get; set; } public static object Sample() => new TypeIgnoredWhenWriting { Kind = typeof(int), Count = 1 }; }
        [JobName("r24")] public sealed record SelfEnumerating(Chain Links) : IJob { public static object Sample() => new SelfEnumerating(new Chain { new Chain() }); }
        [JobName("r25")] public sealed class CollectionPayload : List<int>, IJob { public Type Kind => typeof(int); public static object Sample() => new CollectionPayload { 1 }; }

        // Types the payloads use.
        public sealed record KindHolder(Type Kind) : IKindHolder;
        public interface IKindHolder { Type Kind { get; } }
        public class KindBase { public Type? Kind { get; set; } }
        public sealed record Key(int Id);
        public readonly record struct StructKey(int Id);
        public sealed class Clashing { [JsonPropertyName("x")] public int A { get; set; } [JsonPropertyName("x")] public int B { get; set; } }
        public class IdBase { public int Id { get; set; } }
        public sealed record Address(string Street, Geo Geo);
        public sealed record Geo(double Lat);
        public sealed record Node(string Name, List<Node> Children);
        public sealed class Chain : List<Chain>;

        public sealed class TypeNameConverter : JsonConverter<Type>
        {
            public override Type Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => Type.GetType(reader.GetString()!)!;

            public override void Write(Utf8JsonWriter writer, Type value, JsonSerializerOptions options) => writer.WriteStringValue(value.AssemblyQualifiedName);
        }
        """;
}
