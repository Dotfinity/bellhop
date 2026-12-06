using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Bellhop.Serialization;

/// <summary>
/// The default <see cref="IJobSerializer"/>: System.Text.Json, writing plain JSON objects without type names.
/// A derived type is written and read only where the declared type opts in with <see cref="JsonDerivedTypeAttribute"/>.
/// </summary>
/// <remarks>
/// Reads are tolerant whatever the options say, so a payload written by another version of a job type still reads:
/// properties the type no longer has are skipped, and properties missing from the payload keep the value the type
/// gives them (an initializer or a constructor parameter default, otherwise the default of their type), even when
/// they are marked <see langword="required"/> or <see cref="JsonRequiredAttribute"/>. Through a
/// <see cref="JsonSerializerContext"/>, a missing <see langword="init"/>-only or <see langword="required"/> property
/// gets the default of its type rather than its initializer, because the generated code sets it in the constructor
/// call. Options that preserve references are rejected. Its metadata, a context's included, also says which payload
/// members are marked <see cref="Attributes.SensitiveAttribute"/>, for Bellhop to mask.
/// </remarks>
public sealed class SystemTextJsonJobSerializer : IJobSerializer
{
    private const string _reflectionMessage =
        "Reflection-based System.Text.Json needs the job types' members at run time. " +
        "Pass a JsonSerializerContext to stay safe for trimming and Native AOT.";

    private readonly JsonSerializerOptions _options;

    /// <summary>Creates the serializer with System.Text.Json's general defaults and reflection-based metadata.</summary>
    [RequiresUnreferencedCode(_reflectionMessage)]
    [RequiresDynamicCode(_reflectionMessage)]
    public SystemTextJsonJobSerializer()
        : this(new JsonSerializerOptions())
    {
    }

    /// <summary>
    /// Creates the serializer with the given options, such as a naming policy. The options are copied, so later
    /// changes to them have no effect. Without a type info resolver, reflection-based metadata is used.
    /// </summary>
    /// <param name="options">The serializer options.</param>
    /// <exception cref="ArgumentException">The options preserve references.</exception>
    [RequiresUnreferencedCode(_reflectionMessage)]
    [RequiresDynamicCode(_reflectionMessage)]
    public SystemTextJsonJobSerializer(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = Tolerant(options, options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver(), nameof(options));
    }

    /// <summary>
    /// Creates the serializer over a source-generated context, using its options and only its metadata. A job type
    /// the context does not include cannot be written or read.
    /// </summary>
    /// <param name="context">The serializer context.</param>
    /// <exception cref="ArgumentException">The context's options preserve references.</exception>
    public SystemTextJsonJobSerializer(JsonSerializerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _options = Tolerant(context.Options, context, nameof(context));
    }

    /// <summary>The read-only options the serializer writes and reads with, whose metadata says which members are [Sensitive].</summary>
    internal JsonSerializerOptions Options => _options;

    /// <inheritdoc />
    public string Serialize(object job, Type jobType)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(jobType);
        return JsonSerializer.Serialize(job, _options.GetTypeInfo(jobType));
    }

    /// <inheritdoc />
    public object? Deserialize(string payload, Type jobType)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(jobType);
        return JsonSerializer.Deserialize(payload, _options.GetTypeInfo(jobType));
    }

    private static JsonSerializerOptions Tolerant(
        JsonSerializerOptions options, IJsonTypeInfoResolver resolver, string paramName)
    {
        // Preserve fails a read on any unknown $-prefixed property, and no modifier can relax that.
        if (options.ReferenceHandler is not null && options.ReferenceHandler != ReferenceHandler.IgnoreCycles)
        {
            throw new ArgumentException(
                "Job payloads cannot preserve references: ReferenceHandler.Preserve writes $id and $ref metadata " +
                "into stored payloads and fails reads that meet an unknown $-prefixed property. " +
                "Use ReferenceHandler.IgnoreCycles or no ReferenceHandler.",
                paramName);
        }

        var tolerant = new JsonSerializerOptions(options)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
            TypeInfoResolver = resolver.WithAddedModifier(TolerateVersionDrift),
            RespectRequiredConstructorParameters = false,
        };
        tolerant.MakeReadOnly();
        return tolerant;
    }

    private static void TolerateVersionDrift(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        // A type-level [JsonUnmappedMemberHandling(Disallow)] would otherwise beat the options.
        typeInfo.UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip;
        foreach (var property in typeInfo.Properties)
        {
            property.IsRequired = false;
        }
    }
}
