using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Bellhop.Tests;

public sealed class PayloadVersionToleranceTests
{
    public static TheoryData<string> Serializers => ["default", "strict options"];

    [Theory]
    [Trait("Req", "INV-121")]
    [MemberData(nameof(Serializers))]
    public void PayloadFromAnotherVersion_ReadsKeptPropertiesAndDefaultsTheRest_ForRandomPayloads(string serializer)
    {
        var payloads = new JobPayloads(Create(serializer));

        RandomCases.ForAll(300, random => CheckRandomPayload(random, payloads, ReaderProperties));
        RandomCases.ForAll(300, random => CheckRandomPayload(random, payloads, RecordProperties));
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
    [MemberData(nameof(Serializers))]
    public void MissingJsonRequiredProperty_IsNotAnError(string serializer)
    {
        var (registration, payloads) = Setup<JsonRequiredReader>(Create(serializer));

        var job = (JsonRequiredReader)payloads.Read(registration, """{"Name":"kept"}""");

        job.Count.Should().Be(0);
        job.Name.Should().Be("kept");
    }

    [Theory]
    [Trait("Req", "INV-121")]
    [Trait("Req", "INV-120")]
    [InlineData("""{"To":"secret-value","Count":"not a number"}""", "a property whose type changed")]
    [InlineData("""{"To":"secret-value","Count":""", "malformed JSON")]
    [InlineData("""["secret-value"]""", "an array")]
    [InlineData("", "an empty payload")]
    public void UnreadablePayload_FailsWithTheJobNamedAndNoPayloadContent(string payload, string because)
    {
        var (registration, payloads) = Setup<PlainJob>(new SystemTextJsonJobSerializer());

        var act = () => payloads.Read(registration, payload);

        var failure = act.Should().Throw<JobPayloadException>(because).Which;
        failure.JobName.Should().Be("PlainJob");
        failure.Message.Should().Be("The stored payload of job \"PlainJob\" could not be read as Bellhop.Tests.PlainJob.");
        failure.InnerException.Should().BeOfType<JsonException>();
        failure.ToString().Should().NotContain("secret-value");
    }

    [Fact]
    [Trait("Req", "INV-121")]
    public void NullPayload_IsNotAJob()
    {
        var (registration, payloads) = Setup<PlainJob>(new SystemTextJsonJobSerializer());

        var act = () => payloads.Read(registration, "null");

        act.Should().Throw<JobPayloadException>().WithMessage("*as null, not a Bellhop.Tests.PlainJob*");
    }

    private static readonly Prop<Reader>[] ReaderProperties =
    [
        new("Name", RandomString, r => r.Name, null),
        new("Count", r => r.Next(), r => r.Count, 0),
        new("Flag", r => r.Chance(), r => r.Flag, false),
        new("Tags", r => new JsonArray(Enumerable.Range(0, r.Next(4)).Select(_ => (JsonNode?)RandomString(r)).ToArray()), r => r.Tags, null),
        new("Address", r => new JsonObject { ["Street"] = RandomString(r), ["Number"] = r.Next(1000) }, r => r.Address, null),
        new("WithInitializer", r => r.Next(), r => r.WithInitializer, 42),
        new("RequiredText", RandomString, r => r.RequiredText, null),
    ];

    private static readonly Prop<RecordReader>[] RecordProperties =
    [
        new("Name", RandomString, r => r.Name, null),
        new("Count", r => r.Next(), r => r.Count, 7),
        new("Flag", r => r.Chance(), r => r.Flag, false),
    ];

    // Properties only another version of the type has.
    private static readonly string[] ExtraNames = ["Removed", "OldCount", "$type", "__type", "Legacy"];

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

        foreach (var extra in ExtraNames.Where(_ => random.Chance()))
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
        _ => new SystemTextJsonJobSerializer(StrictOptions()),
    };

    private static JsonSerializerOptions StrictOptions()
    {
        var options = new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
#if NET9_0_OR_GREATER
        options.RespectRequiredConstructorParameters = true;
#endif
        return options;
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

    public sealed class JsonRequiredReader : IJob
    {
        [JsonRequired]
        public int Count { get; set; }

        public string? Name { get; set; }
    }
}
