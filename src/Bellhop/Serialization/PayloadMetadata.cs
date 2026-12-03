using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Bellhop.Attributes;

namespace Bellhop.Serialization;

/// <summary>
/// Where Bellhop reads the shape of payload types from, for the payload masks and the dashboard's launch form: the
/// System.Text.Json metadata of the registered <see cref="SystemTextJsonJobSerializer"/>, or, for another serializer,
/// reflection-based metadata when the application has reflection-based System.Text.Json enabled. Without either, there
/// is none.
/// </summary>
internal static class PayloadMetadata
{
    /// <summary>The options whose metadata describes the payloads <paramref name="serializer"/> writes; null for none.</summary>
    public static JsonSerializerOptions? OptionsFor(IJobSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        return serializer is SystemTextJsonJobSerializer json ? json.Options : ReflectionOptions();
    }

    /// <summary>Whether <see cref="SensitiveAttribute"/> is on the member or on the constructor parameter it is read from.</summary>
    public static bool IsSensitive(JsonPropertyInfo property)
    {
        ArgumentNullException.ThrowIfNull(property);
        return IsMarked(property.AttributeProvider) || IsMarked(property.AssociatedParameter?.AttributeProvider);
    }

    /// <summary>
    /// The attributes of <typeparamref name="T"/> on the member and on the constructor parameter it is read from, the
    /// member's first: a positional record's attribute without a target is on the parameter only.
    /// </summary>
    public static IEnumerable<T> Attributes<T>(JsonPropertyInfo property)
        where T : Attribute
    {
        ArgumentNullException.ThrowIfNull(property);
        return AttributesOf<T>(property.AttributeProvider).Concat(AttributesOf<T>(property.AssociatedParameter?.AttributeProvider));
    }

    // Trimmed and Native AOT applications turn reflection-based System.Text.Json off by default, and the trimmer then
    // removes this branch; an application that turns it back on accepts the reflection, as its serializer does.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only reached when reflection-based serialization is enabled.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only reached when reflection-based serialization is enabled.")]
    private static JsonSerializerOptions? ReflectionOptions()
    {
        if (!JsonSerializer.IsReflectionEnabledByDefault)
        {
            return null;
        }

        var options = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        options.MakeReadOnly();
        return options;
    }

    // Through Attribute, which looks up overridden properties' bases too; a PropertyInfo's own IsDefined ignores inherit.
    private static bool IsMarked(ICustomAttributeProvider? provider) => provider switch
    {
        null => false,
        MemberInfo member => Attribute.IsDefined(member, typeof(SensitiveAttribute), inherit: true),
        ParameterInfo parameter => Attribute.IsDefined(parameter, typeof(SensitiveAttribute), inherit: true),
        _ => provider.IsDefined(typeof(SensitiveAttribute), inherit: true),
    };

    private static IEnumerable<T> AttributesOf<T>(ICustomAttributeProvider? provider)
        where T : Attribute => provider switch
    {
        null => [],
        MemberInfo member => Attribute.GetCustomAttributes(member, typeof(T), inherit: true).OfType<T>(),
        ParameterInfo parameter => Attribute.GetCustomAttributes(parameter, typeof(T), inherit: true).OfType<T>(),
        _ => provider.GetCustomAttributes(typeof(T), inherit: true).OfType<T>(),
    };
}
