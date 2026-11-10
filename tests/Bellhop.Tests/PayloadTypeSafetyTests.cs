using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json.Nodes;

namespace Bellhop.Tests;

public sealed class PayloadTypeSafetyTests
{
    private const string MissingAssembly = "Bellhop.Evil.Payloads";

    private static readonly Type[] Pool =
    [
        typeof(PlainJob), typeof(SendWelcomeEmail), typeof(SumJob), typeof(NotifyJob), typeof(PetJob), typeof(BareJob),
    ];

    private static readonly string[] TypeNamesInData =
    [
        typeof(Tripwire).AssemblyQualifiedName!,
        typeof(Tripwire).FullName!,
        "Tripwire",
        typeof(BareJob).AssemblyQualifiedName!,
        typeof(SmsChannel).AssemblyQualifiedName!,
        "System.Diagnostics.Process, System.Diagnostics.Process",
        "System.IO.FileInfo, System.Runtime",
        $"Bellhop.Evil.Gadget, {MissingAssembly}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
        "email",
        "sms",
    ];

    [Fact]
    [Trait("Req", "INV-120")]
    public void ReadingByStoredName_GivesOnlyTheRegisteredType_AndLoadsNoTypeNamedInTheData()
    {
        var resolveRequests = new List<string>();
        ResolveEventHandler onResolve = (_, args) =>
        {
            lock (resolveRequests)
            {
                resolveRequests.Add(args.Name);
            }

            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve += onResolve;
        var tripwiresBefore = Tripwire.Constructed;

        try
        {
            RandomCases.ForAll(500, CheckRandomRead);
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= onResolve;
        }

        Tripwire.Constructed.Should().Be(tripwiresBefore, "no payload may instantiate a type it names");
        resolveRequests.Should().NotContain(n => n.Contains(MissingAssembly, StringComparison.Ordinal));
        AppDomain.CurrentDomain.GetAssemblies().Should().NotContain(a => a.GetName().Name == MissingAssembly);
    }

    [Theory]
    [Trait("Req", "INV-120")]
    [InlineData(false)]
    [InlineData(true)]
    public void StoredNameThatIsATypesFullName_ResolvesNoHandler(bool assemblyQualified)
    {
        var registry = new JobRegistry();
        registry.Register(typeof(PlainJob), typeof(PlainJobHandler));

        var storedName = assemblyQualified ? typeof(PlainJob).AssemblyQualifiedName : typeof(PlainJob).FullName;

        registry.TryResolve(storedName, out var registration).Should().BeFalse();
        registration.Should().BeNull();
        registry.TryResolve(typeof(Tripwire).FullName, out _).Should().BeFalse();
    }

    [Theory]
    [Trait("Req", "INV-120")]
    [Trait("Req", "TECH-6")]
    [InlineData("Bellhop.Tests.EmailChannel, Bellhop.Tests")]
    [InlineData("Bellhop.Tests.Tripwire, Bellhop.Tests")]
    [InlineData("EmailChannel")]
    public void DerivedType_IsChosenOnlyFromDeclaredDiscriminators(string typeName)
    {
        var registration = new JobRegistry().Register(typeof(NotifyJob), typeof(NoopHandler<NotifyJob>));
        var payloads = new JobPayloads(new SystemTextJsonJobSerializer());

        var act = () => payloads.Read(registration, $$$"""{"Channel":{"$type":"{{{typeName}}}","Address":"a@example.com"}}""");

        act.Should().Throw<JobPayloadException>();
        payloads.Read(registration, """{"Channel":{"$type":"email","Address":"a@example.com"}}""")
            .Should().Be(new NotifyJob(new EmailChannel("a@example.com")));
    }

    [Fact]
    [Trait("Req", "INV-120")]
    public void CoreAssembly_ReferencesNoApiThatTurnsAStringIntoAType()
    {
        string[] banned =
        [
            "System.Type.GetType",
            "System.Type.GetTypeFromProgID",
            "System.Type.GetTypeFromCLSID",
            "System.Type.ReflectionOnlyGetType",
            "System.Reflection.Assembly.Load",
            "System.Reflection.Assembly.LoadFrom",
            "System.Reflection.Assembly.LoadFile",
            "System.Reflection.Assembly.UnsafeLoadFrom",
            "System.Reflection.Assembly.GetType",
            "System.Reflection.Assembly.CreateInstance",
            "System.Reflection.Module.GetType",
            "System.Activator.CreateInstanceFrom",
            "System.AppDomain.CreateInstance",
            "System.AppDomain.CreateInstanceAndUnwrap",
            "System.Runtime.Loader.AssemblyLoadContext.LoadFromAssemblyName",
            "System.Runtime.Loader.AssemblyLoadContext.LoadFromAssemblyPath",
            "System.Reflection.Metadata.TypeName.Parse",
            "System.Reflection.Metadata.TypeName.TryParse",
        ];

        var referenced = ReferencedMembers(typeof(IJob).Assembly.Location);

        referenced.Should().NotBeEmpty();
        referenced.Should().NotIntersectWith(banned);
    }

    private static void CheckRandomRead(Random random)
    {
        var registry = new JobRegistry();
        var registered = Pool.Where(_ => random.Chance()).ToList();
        foreach (var type in registered)
        {
            registry.Register(type, HandlerFor(type));
        }

        var payloads = new JobPayloads(new SystemTextJsonJobSerializer());
        var poolType = random.Pick(Pool);
        var storedName = random.Next(5) switch
        {
            0 => poolType.FullName!,
            1 => poolType.AssemblyQualifiedName!,
            2 => random.Pick(TypeNamesInData),
            3 => random.Pick(["send-welcome-email", "welcome-email", "SendWelcome"]),
            _ => poolType.Name,
        };

        if (!registry.TryResolve(storedName, out var registration))
        {
            registered.Should().NotContain(t => IdentifiersOf(t).Contains(storedName), $"\"{storedName}\" is registered");
            return;
        }

        registered.Should().Contain(registration.JobType);
        IdentifiersOf(registration.JobType).Should().Contain(storedName);
        var payload = PayloadWithTypeMetadata(random, registration.JobType);

        object job;
        try
        {
            job = payloads.Read(registration, payload);
        }
        catch (JobPayloadException)
        {
            // Only a polymorphic member can refuse a $type, and only when it is not a declared discriminator.
            registration.JobType.Should().Be<NotifyJob>($"only NotifyJob has a polymorphic member; payload {payload}");
            return;
        }

        job.Should().BeOfType(registration.JobType, $"payload {payload} was read by its stored name");
        if (job is NotifyJob notify)
        {
            notify.Channel.Should().Match<Channel>(c => c is EmailChannel || c is SmsChannel);
        }
    }

    private static string PayloadWithTypeMetadata(Random random, Type jobType)
    {
        var payload = jobType.Name switch
        {
            nameof(PlainJob) => new JsonObject { ["To"] = "a@example.com", ["Count"] = 1 },
            nameof(SendWelcomeEmail) => new JsonObject { ["Email"] = "a@example.com" },
            nameof(SumJob) => new JsonObject { ["A"] = 1, ["B"] = 2 },
            nameof(NotifyJob) => new JsonObject
            {
                ["Channel"] = new JsonObject { ["$type"] = random.Pick(TypeNamesInData), ["Address"] = "a", ["Number"] = "1" },
            },
            nameof(PetJob) => new JsonObject { ["Pet"] = new JsonObject { ["$type"] = random.Pick(TypeNamesInData), ["Name"] = "Rex" } },
            _ => new JsonObject(),
        };

        var withMetadata = new JsonObject();
        if (random.Chance())
        {
            withMetadata["$type"] = random.Pick(TypeNamesInData);
        }

        foreach (var (name, value) in payload)
        {
            withMetadata[name] = value?.DeepClone();
        }

        withMetadata[random.Pick(["$type", "__type", "type", "assembly"])] = random.Pick(TypeNamesInData);
        return withMetadata.ToJsonString();
    }

    private static string[] IdentifiersOf(Type jobType) =>
        jobType.GetCustomAttribute<JobNameAttribute>() is { } attribute ? [attribute.Name, .. attribute.Aliases] : [jobType.Name];

    private static Type HandlerFor(Type jobType) =>
        jobType == typeof(SumJob) ? typeof(SumJobHandler) : Handlers.Noop(jobType);

    private static HashSet<string> ReferencedMembers(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var members = new HashSet<string>(StringComparer.Ordinal);

        foreach (var handle in reader.MemberReferences)
        {
            var member = reader.GetMemberReference(handle);
            var parent = member.Parent.Kind switch
            {
                HandleKind.TypeReference => TypeName(reader, (TypeReferenceHandle)member.Parent),
                HandleKind.TypeSpecification => "(generic)",
                _ => "(other)",
            };
            members.Add($"{parent}.{reader.GetString(member.Name)}");
        }

        return members;
    }

    private static string TypeName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var type = reader.GetTypeReference(handle);
        var name = reader.GetString(type.Name);
        return type.ResolutionScope.Kind == HandleKind.TypeReference
            ? $"{TypeName(reader, (TypeReferenceHandle)type.ResolutionScope)}.{name}"
            : $"{reader.GetString(type.Namespace)}.{name}";
    }
}
