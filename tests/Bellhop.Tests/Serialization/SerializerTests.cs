using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Bellhop.Jobs;
using Bellhop.Serialization;

namespace Bellhop.Tests.Serialization;

public sealed class SerializerTests
{
    [Fact]
    [Trait("Req", "TECH-5")]
    public void DefaultSerializer_WritesAPlainObjectOfTheTypesProperties_AndReadsItBack()
    {
        var (registration, payloads) = Setup<PlainJob>(new SystemTextJsonJobSerializer());
        var job = new PlainJob("a@example.com", 3);

        var payload = payloads.Write(registration, job);

        var root = JsonNode.Parse(payload).Should().BeOfType<JsonObject>().Subject;
        root.Select(p => p.Key).Should().BeEquivalentTo("To", "Count");
        payload.Should().NotContain("$type")
            .And.NotContain(typeof(PlainJob).FullName!)
            .And.NotContain(typeof(PlainJob).Assembly.GetName().Name!);
        payloads.Read(registration, payload).Should().Be(job);
    }

    [Fact]
    [Trait("Req", "TECH-6")]
    public void BaseTypedPropertyWithoutDerivedTypes_IsWrittenAsTheBaseOnly()
    {
        var (registration, payloads) = Setup<PetJob>(new SystemTextJsonJobSerializer());

        var payload = payloads.Write(registration, new PetJob(new Dog("Rex", "Collie")));

        JsonNode.Parse(payload)!["Pet"]!.AsObject().Select(p => p.Key).Should().Equal("Name");
        payload.Should().NotContain("$type").And.NotContain("Collie");
        payloads.Read(registration, payload).Should().BeOfType<PetJob>().Which.Pet.Should().BeOfType<Animal>();
    }

    [Fact]
    [Trait("Req", "TECH-6")]
    public void DeclaredDerivedType_RoundTripsAsTheDerivedType()
    {
        var (registration, payloads) = Setup<NotifyJob>(new SystemTextJsonJobSerializer());

        var payload = payloads.Write(registration, new NotifyJob(new SmsChannel("+100")));

        JsonNode.Parse(payload)!["Channel"]!["$type"]!.GetValue<string>().Should().Be("sms");
        payloads.Read(registration, payload).Should().Be(new NotifyJob(new SmsChannel("+100")));
    }

    [Fact]
    [Trait("Req", "TECH-6")]
    public void UserOptions_ShapeTheStoredPayload()
    {
        var serializer = new SystemTextJsonJobSerializer(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var (registration, payloads) = Setup<PlainJob>(serializer);

        var payload = payloads.Write(registration, new PlainJob("a@example.com", 3));

        JsonNode.Parse(payload)!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("to", "count");
        payloads.Read(registration, payload).Should().Be(new PlainJob("a@example.com", 3));
    }

    [Fact]
    [Trait("Req", "TECH-6")]
    public void UserOptions_AreCopied_SoLaterChangesHaveNoEffect()
    {
        var options = new JsonSerializerOptions();
        var serializer = new SystemTextJsonJobSerializer(options);

        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;

        serializer.Serialize(new PlainJob("x", 1), typeof(PlainJob)).Should().Contain("\"To\"");
    }

    [Fact]
    [Trait("Req", "TECH-6")]
    public void Context_WritesAndReadsThroughItsMetadata()
    {
        var (registration, payloads) = Setup<ContextJob>(new SystemTextJsonJobSerializer(TestJsonContext.Default));
        var job = new ContextJob("a@example.com", 2);

        var payload = payloads.Write(registration, job);

        JsonNode.Parse(payload)!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("recipient_address", "retry_count");
        payloads.Read(registration, payload).Should().Be(job);
    }

    [Fact]
    [Trait("Req", "TECH-6")]
    public void Context_DoesNotFallBackToReflection_ForATypeItDoesNotInclude()
    {
        var (registration, payloads) = Setup<PlainJob>(new SystemTextJsonJobSerializer(TestJsonContext.Default));

        var write = () => payloads.Write(registration, new PlainJob("x", 1));
        var read = () => payloads.Read(registration, "{}");

        write.Should().Throw<JobPayloadException>().WithMessage("*could not be written*");
        read.Should().Throw<JobPayloadException>().WithMessage("*could not be read*");
    }

    [Fact]
    [Trait("Req", "TECH-7")]
    public void ReplacedSerializer_WritesAndReadsEveryPayload()
    {
        var serializer = new RecordingSerializer();
        var (registration, payloads) = Setup<PlainJob>(serializer);
        var job = new PlainJob("a@example.com", 3);

        var payload = payloads.Write(registration, job);
        var read = payloads.Read(registration, payload);

        payload.Should().Be("custom:a@example.com:3");
        read.Should().Be(job);
        serializer.Calls.Should().Equal("Serialize PlainJob", "Deserialize PlainJob", "Deserialize PlainJob");
    }

    [Fact]
    [Trait("Req", "TECH-7")]
    [Trait("Req", "INV-121")]
    public void FirstWriteOfAJobType_IsReadBackOnce()
    {
        var serializer = new RecordingSerializer();
        var (registration, payloads) = Setup<PlainJob>(serializer);

        payloads.Write(registration, new PlainJob("a", 1));
        payloads.Write(registration, new PlainJob("b", 2));

        serializer.Calls.Should().Equal("Serialize PlainJob", "Deserialize PlainJob", "Serialize PlainJob");
    }

    [Theory]
    [Trait("Req", "TECH-7")]
    [Trait("Req", "INV-121")]
    [InlineData(typeof(IInterfaceJob), "an interface without polymorphism")]
    [InlineData(typeof(TwoConstructorsJob), "a type with two constructors and none chosen")]
    public void JobTypeTheSerializerCannotRead_FailsItsFirstWrite(Type jobType, string because)
    {
        var registration = new JobRegistry().Register(jobType, Handlers.Noop(jobType));
        var payloads = new JobPayloads(new SystemTextJsonJobSerializer());

        var act = () => payloads.Write(registration, new TwoConstructorsJob("secret-value", 1));

        var failure = act.Should().Throw<JobPayloadException>(because).Which;
        failure.Message.Should().Contain("cannot read back").And.NotContain("secret-value");
        act.Should().Throw<JobPayloadException>("a type that failed is checked again, not remembered as readable");
    }

    [Fact]
    [Trait("Req", "TECH-6")]
    public void AbstractJobTypeWithDeclaredDerivedTypes_IsWrittenAndRead()
    {
        var (registration, payloads) = Setup<PolymorphicJob>(new SystemTextJsonJobSerializer());

        var payload = payloads.Write(registration, new ConcretePolymorphicJob(4));

        payloads.Read(registration, payload).Should().Be(new ConcretePolymorphicJob(4));
    }

    [Fact]
    [Trait("Req", "TECH-7")]
    public void SerializerThatThrowsOnWrite_FailsWithTheJobNamed()
    {
        var (registration, payloads) = Setup<PlainJob>(new RecordingSerializer { Throw = true });

        var act = () => payloads.Write(registration, new PlainJob("x", 1));

        var failure = act.Should().Throw<JobPayloadException>()
            .Where(e => e.JobName == "PlainJob")
            .WithMessage("*job \"PlainJob\"*could not be written by*RecordingSerializer: System.FormatException.")
            .Which;
        failure.InnerException.Should().BeNull("the serializer's message can quote payload content");
        failure.ToString().Should().NotContain("secret-value");
    }

    [Theory]
    [Trait("Req", "TECH-7")]
    [InlineData(null)]
    [InlineData("")]
    public void SerializerThatWritesNothing_Fails(string? produced)
    {
        var (registration, payloads) = Setup<PlainJob>(new RecordingSerializer { Produce = _ => produced! });

        var act = () => payloads.Write(registration, new PlainJob("x", 1));

        act.Should().Throw<JobPayloadException>().WithMessage("*wrote an empty payload*");
    }

    [Fact]
    [Trait("Req", "TECH-7")]
    public void Write_JobOfAnotherType_IsRejected()
    {
        var (registration, payloads) = Setup<PlainJob>(new RecordingSerializer());

        var act = () => payloads.Write(registration, new BareJob());

        act.Should().Throw<ArgumentException>().WithParameterName("job");
    }

    [Fact]
    [Trait("Req", "TECH-7")]
    [Trait("Req", "INV-120")]
    public void SerializerThatReadsAnotherType_IsRejected()
    {
        var (registration, payloads) = Setup<PlainJob>(new RecordingSerializer { Read = _ => new BareJob() });

        var act = () => payloads.Read(registration, "custom:x:1");

        act.Should().Throw<JobPayloadException>().WithMessage("*as a Bellhop.Tests.TestSupport.BareJob, not a Bellhop.Tests.TestSupport.PlainJob*");
    }

    public interface IInterfaceJob : IJob
    {
        string? A { get; }
    }

    public sealed class TwoConstructorsJob : IInterfaceJob
    {
        public TwoConstructorsJob(string a) => A = a;

        public TwoConstructorsJob(string a, int b)
            : this(a) => B = b;

        public string? A { get; }

        public int B { get; }
    }

    [JsonDerivedType(typeof(ConcretePolymorphicJob), "concrete")]
    public abstract record PolymorphicJob : IJob;

    public sealed record ConcretePolymorphicJob(int Value) : PolymorphicJob;

    private static (JobRegistration Registration, JobPayloads Payloads) Setup<TJob>(IJobSerializer serializer)
        where TJob : IJob
    {
        var registration = new JobRegistry().Register(typeof(TJob), typeof(NoopHandler<TJob>));
        return (registration, new JobPayloads(serializer));
    }

    private sealed class RecordingSerializer : IJobSerializer
    {
        public List<string> Calls { get; } = [];

        public bool Throw { get; init; }

        public Func<object, string>? Produce { get; init; }

        public Func<string, object?>? Read { get; init; }

        public string Serialize(object job, Type jobType)
        {
            Calls.Add($"Serialize {jobType.Name}");
            if (Throw)
            {
                throw new FormatException("boom at secret-value");
            }

            if (Produce is not null)
            {
                return Produce(job);
            }

            var plain = (PlainJob)job;
            return $"custom:{plain.To}:{plain.Count}";
        }

        public object? Deserialize(string payload, Type jobType)
        {
            Calls.Add($"Deserialize {jobType.Name}");
            if (Read is not null)
            {
                return Read(payload);
            }

            var parts = payload.Split(':');
            return new PlainJob(parts[1], int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
