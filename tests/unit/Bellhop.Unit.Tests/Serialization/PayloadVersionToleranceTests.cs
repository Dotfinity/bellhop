using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Bellhop.Jobs;
using Bellhop.Serialization;

namespace Bellhop.Tests.Serialization;

public sealed class PayloadVersionToleranceTests
{
    public static TheoryData<string> Serializers => ["default", "strict options", "context", "strict context"];

    [Theory]
    [Trait("Req", "INV-121")]
    [MemberData(nameof(Serializers))]
    public void PayloadFromAnotherVersion_ReadsKeptPropertiesAndDefaultsTheRest_ForRandomPayloads(string serializer)
    {
        var payloads = new JobPayloads(Create(serializer));

        RandomCases.ForAll(300, random => CheckRandomPayload(random, payloads, _readerProperties));
        RandomCases.ForAll(300, random => CheckRandomPayload(random, payloads, _recordProperties));
    }

    [Theory]
    [Trait("Req", "INV-121")]
    [MemberData(nameof(Serializers))]
    public void PropertyTheTypeNoLongerHas_IsIgnored(string serializer)
    {
        var (registration, payloads) = Setup<StrictReader>(Create(serializer));

        var job = (StrictReader)payloads.Read(registration, """{"Removed":{"Deep":[1,2]},"Count":5,"Gone":"x"}""");

        job.Count.Should().Be(5);
    }

    [Theory]
    [Trait("Req", "INV-121")]
    [MemberData(nameof(Serializers))]
    public void MissingProperties_GetTheirTypesDefault_OrTheDefaultTheTypeDeclares(string serializer)
    {
        var (registration, payloads) = Setup<Reader>(Create(serializer));

        var job = (Reader)payloads.Read(registration, """{"Name":"kept"}""");

        job.Name.Should().Be("kept");
        job.Count.Should().Be(0);
        job.Flag.Should().BeFalse();
        job.Tags.Should().BeNull();
        job.WithInitializer.Should().Be(42);
        job.RequiredText.Should().BeNull("a required property missing from an older payload is not an error");
    }

    [Theory]
    [Trait("Req", "INV-121")]
    [MemberData(nameof(Serializers))]
    public void MissingConstructorParameter_GetsItsDeclaredDefault(string serializer)
    {
        var (registration, payloads) = Setup<RecordReader>(Create(serializer));

        payloads.Read(registration, """{"Name":"kept"}""").Should().Be(new RecordReader("kept", 7, false));
        payloads.Read(registration, "{}").Should().Be(new RecordReader(null, 7, false));
    }

    [Theory]
    [Trait("Req", "INV-121")]
    [InlineData("default", 9, 11, 12)]
    [InlineData("strict options", 9, 11, 12)]
#if NET11_0_OR_GREATER
    // From .NET 11 the source generator keeps an init-only initializer, as reflection does, but not a required one.
    [InlineData("context", 9, 0, 0)]
    [InlineData("strict context", 9, 0, 0)]
#else
    [InlineData("context", 0, 0, 0)]
    [InlineData("strict context", 0, 0, 0)]
#endif
    public void MissingInitOnlyOrRequiredProperty_KeepsItsInitializer_OnlyWithReflection(
        string serializer, int initOnly, int requiredInit, int requiredSettable)
    {
        var (registration, payloads) = Setup<InitializedReader>(Create(serializer));

        var job = (InitializedReader)payloads.Read(registration, """{"Name":"kept"}""");

        job.Name.Should().Be("kept");
        job.InitOnly.Should().Be(initOnly);
        job.RequiredInit.Should().Be(requiredInit);
        job.RequiredSettable.Should().Be(requiredSettable);
        job.Settable.Should().Be(13, "a settable property's initializer is kept on every path");
    }

    [Theory]
    [Trait("Req", "INV-121")]
    [MemberData(nameof(Serializers))]
    public void MissingJsonRequiredProperty_IsNotAnError(string serializer)
    {
        var (registration, payloads) = Setup<JsonRequiredReader>(Create(serializer));

        var job = (JsonRequiredReader)payloads.Read(registration, """{"Name":"kept"}""");

        job.Count.Should().Be(0);
        job.Name.Should().Be("kept");
    }

    [Fact]
    [Trait("Req", "INV-121")]
    [Trait("Req", "TECH-6")]
    public void PreservedReferences_AreRejected_BecauseTheyMakeMetadataPropertiesFailReads()
    {
        var options = new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.Preserve };

        var act = () => new SystemTextJsonJobSerializer(options);

        act.Should().Throw<ArgumentException>().WithParameterName("options").WithMessage("*ReferenceHandler*");
    }

    [Fact]
    [Trait("Req", "INV-121")]
    [Trait("Req", "TECH-6")]
    public void IgnoredCycles_StillReadAnUnknownMetadataProperty()
    {
        var serializer = new SystemTextJsonJobSerializer(new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.IgnoreCycles });
        var (registration, payloads) = Setup<StrictReader>(serializer);

        var job = (StrictReader)payloads.Read(registration, """{"Count":5,"$type":"x","$id":"1"}""");

        job.Count.Should().Be(5);
    }

    [Theory]
    [Trait("Req", "INV-121")]
    [Trait("Req", "INV-120")]
    [InlineData("""{"To":"secret-value","Count":"not a number"}""", "a property whose type changed")]
    [InlineData("""{"To":"secret-value","Count":""", "malformed JSON")]
    [InlineData("""["secret-value"]""", "an array")]
    [InlineData("", "an empty payload")]
    [InlineData("""{"Channel":{"$type":"secret-value\nFAKE LOG LINE","Number":"1"}}""", "an undeclared discriminator")]
    [InlineData("""{"Limits":{"secret-value":"not a number"}}""", "a dictionary key in the path")]
    public void UnreadablePayload_FailsWithTheJobNamedAndNoPayloadContent(string payload, string because)
    {
        var (registration, payloads) = Setup<SecretJob>(new SystemTextJsonJobSerializer());

        var act = () => payloads.Read(registration, payload);

        var failure = act.Should().Throw<JobPayloadException>(because).Which;
        failure.JobName.Should().Be("SecretJob");
        failure.ToString().Should().NotContain("secret-value").And.NotContain("FAKE LOG LINE");
        failure.Message.Should().StartWith($"The stored payload of job \"SecretJob\" could not be read as {typeof(SecretJob).FullName}: System.Text.Json.JsonException");
    }

    [Fact]
    [Trait("Req", "INV-121")]
    public void NullPayload_IsNotAJob()
    {
        var (registration, payloads) = Setup<PlainJob>(new SystemTextJsonJobSerializer());

        var act = () => payloads.Read(registration, "null");

        act.Should().Throw<JobPayloadException>().WithMessage("*as null, not a Bellhop.Tests.TestSupport.PlainJob*");
    }

    private static readonly Prop<Reader>[] _readerProperties =
    [
        new("Name", RandomString, r => r.Name, null),
        new("Count", r => r.Next(), r => r.Count, 0),
        new("Flag", r => r.Chance(), r => r.Flag, false),
        new("Tags", r => new JsonArray(Enumerable.Range(0, r.Next(4)).Select(_ => (JsonNode?)RandomString(r)).ToArray()), r => r.Tags, null),
        new("Address", r => new JsonObject { ["Street"] = RandomString(r), ["Number"] = r.Next(1000) }, r => r.Address, null),
        new("WithInitializer", r => r.Next(), r => r.WithInitializer, 42),
        new("RequiredText", RandomString, r => r.RequiredText, null),
    ];

    private static readonly Prop<RecordReader>[] _recordProperties =
    [
        new("Name", RandomString, r => r.Name, null),
        new("Count", r => r.Next(), r => r.Count, 7),
        new("Flag", r => r.Chance(), r => r.Flag, false),
    ];

    // Properties only another version of the type has.
    private static readonly string[] _extraNames = ["Removed", "OldCount", "$type", "__type", "Legacy"];

    private static void CheckRandomPayload<T>(Random random, JobPayloads payloads, Prop<T>[] properties)
        where T : IJob
    {
        var registration = new JobRegistry().Register(typeof(T), typeof(NoopHandler<T>));
        var written = new JsonObject();
        var expected = new Dictionary<string, JsonNode?>();

        foreach (var property in properties.OrderBy(_ => random.Next()))
        {
            if (random.Chance())
            {
                var value = property.Generate(random);
                expected[property.Name] = value?.DeepClone();
                written[property.Name] = value;
            }
        }

        foreach (var extra in _extraNames.Where(_ => random.Chance()))
        {
            written[extra] = RandomValue(random, depth: 0);
        }

        var job = (T)payloads.Read(registration, written.ToJsonString());

        foreach (var property in properties)
        {
            var actual = JsonSerializer.SerializeToNode(property.Actual(job));
            var wanted = expected.TryGetValue(property.Name, out var stored) ? stored : JsonSerializer.SerializeToNode(property.Default);
            JsonNode.DeepEquals(actual, wanted).Should().BeTrue(
                $"{typeof(T).Name}.{property.Name} read from {written.ToJsonString()} is {actual?.ToJsonString() ?? "null"}");
        }
    }

    private static JsonNode? RandomValue(Random random, int depth) => random.Next(depth > 2 ? 4 : 6) switch
    {
        0 => null,
        1 => random.Next(),
        2 => RandomString(random),
        3 => random.Chance(),
        4 => new JsonArray(Enumerable.Range(0, random.Next(3)).Select(_ => RandomValue(random, depth + 1)).ToArray()),
        _ => new JsonObject
        {
            ["$type"] = "System.Diagnostics.Process, System.Diagnostics.Process",
            ["Inner"] = RandomValue(random, depth + 1),
        },
    };

    private static JsonNode RandomString(Random random)
    {
        const string alphabet = "abcXYZ019 \"\\/é\u2028\t{}[]$";
        return new string(Enumerable.Range(0, random.Next(12)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
    }

    private static SystemTextJsonJobSerializer Create(string serializer) => serializer switch
    {
        "default" => new SystemTextJsonJobSerializer(),
        "strict options" => new SystemTextJsonJobSerializer(StrictOptions()),
        "context" => new SystemTextJsonJobSerializer(ToleranceContext.Default),
        "strict context" => new SystemTextJsonJobSerializer(StrictToleranceContext.Default),
        _ => throw new ArgumentOutOfRangeException(nameof(serializer), serializer, null),
    };

    private static JsonSerializerOptions StrictOptions()
    {
        return new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
        };
    }

    private static (JobRegistration Registration, JobPayloads Payloads) Setup<TJob>(IJobSerializer serializer)
        where TJob : IJob =>
        (new JobRegistry().Register(typeof(TJob), typeof(NoopHandler<TJob>)), new JobPayloads(serializer));

    private sealed record Prop<T>(string Name, Func<Random, JsonNode?> Generate, Func<T, object?> Actual, object? Default);

    public sealed class Reader : IJob
    {
        public string? Name { get; set; }

        public int Count { get; set; }

        public bool Flag { get; set; }

        public List<string>? Tags { get; set; }

        public Address? Address { get; set; }

        public int WithInitializer { get; set; } = 42;

        public required string RequiredText { get; set; }
    }

    public sealed record Address(string Street, int Number);

    public sealed record RecordReader(string? Name, int Count = 7, bool Flag = false) : IJob;

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed class StrictReader : IJob
    {
        public int Count { get; set; }
    }

    public sealed record SecretJob(string? To, int Count, Channel? Channel, Dictionary<string, int>? Limits) : IJob;

    public sealed class InitializedReader : IJob
    {
        public string? Name { get; init; }

        public int InitOnly { get; init; } = 9;

        public required int RequiredInit { get; init; } = 11;

        public required int RequiredSettable { get; set; } = 12;

        public int Settable { get; set; } = 13;
    }

    public sealed class JsonRequiredReader : IJob
    {
        [JsonRequired]
        public int Count { get; set; }

        public string? Name { get; set; }
    }
}

[JsonSerializable(typeof(PayloadVersionToleranceTests.Reader))]
[JsonSerializable(typeof(PayloadVersionToleranceTests.RecordReader))]
[JsonSerializable(typeof(PayloadVersionToleranceTests.StrictReader))]
[JsonSerializable(typeof(PayloadVersionToleranceTests.JsonRequiredReader))]
[JsonSerializable(typeof(PayloadVersionToleranceTests.InitializedReader))]
internal sealed partial class ToleranceContext : JsonSerializerContext;

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(PayloadVersionToleranceTests.Reader))]
[JsonSerializable(typeof(PayloadVersionToleranceTests.RecordReader))]
[JsonSerializable(typeof(PayloadVersionToleranceTests.StrictReader))]
[JsonSerializable(typeof(PayloadVersionToleranceTests.JsonRequiredReader))]
[JsonSerializable(typeof(PayloadVersionToleranceTests.InitializedReader))]
internal sealed partial class StrictToleranceContext : JsonSerializerContext;
