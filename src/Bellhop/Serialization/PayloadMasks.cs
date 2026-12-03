using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Bellhop.Attributes;

namespace Bellhop.Serialization;

/// <summary>
/// The payload masks of the job types, read once per type from the System.Text.Json metadata
/// <see cref="PayloadMetadata"/> chooses. Without any, no [Sensitive] member can be found and nothing is masked.
/// </summary>
/// <remarks>
/// <para>
/// A member is sensitive when <see cref="SensitiveAttribute"/> is on it or on the constructor parameter it is read
/// from. Any other member is followed into its type: the members of an object, the elements of a collection, the values
/// of a dictionary (never its keys) and, for a polymorphic type, the members of every derived type it declares, matched
/// by name, which can mask more than the type at hand holds but never less. A member written by its own converter, or
/// declared as a type whose shape the metadata does not give (object, a type with a custom converter), is masked only
/// when it is marked itself.
/// </para>
/// <para>
/// When the metadata of a reachable type cannot be read, or a reachable type marks its [JsonExtensionData] member, whose
/// entries are written as the type's own members under names it does not declare, the job type's mask is
/// <see cref="PayloadMask.Unreadable"/>: the dashboard does not show its payload. Safe to use from any thread.
/// </para>
/// </remarks>
internal sealed class PayloadMasks
{
    private readonly JsonSerializerOptions? _options;
    private readonly ConcurrentDictionary<Type, PayloadMask> _masks = new();

    public PayloadMasks(IJobSerializer serializer)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        _options = PayloadMetadata.OptionsFor(serializer);
    }

    /// <summary>The mask of payloads of <paramref name="jobType"/>.</summary>
    public PayloadMask For(Type jobType)
    {
        ArgumentNullException.ThrowIfNull(jobType);
        return _options is null ? PayloadMask.None : _masks.GetOrAdd(jobType, Read, _options);
    }

    private static PayloadMask Read(Type jobType, JsonSerializerOptions options)
    {
        var nodes = new Dictionary<Type, PayloadMaskNode>();
        PayloadMaskNode root;
        try
        {
            root = NodeOf(jobType, options, nodes);
        }
        catch (Exception)
        {
            // The resolver has no metadata for a type, such as one a JsonSerializerContext leaves out, or refuses it. Not
            // thrown: masking must not fail the job's run or its dashboard page, so the dashboard withholds the payload.
            return PayloadMask.Unreadable;
        }

        // Every node read is reachable from the root. Masking every member such a type does not declare would also mask
        // the members the serializer adds itself, such as a type discriminator, and their values in every other text.
        if (nodes.Values.Any(static n => n.HasSensitiveExtensionData))
        {
            return PayloadMask.Unreadable;
        }

        PayloadMaskNode.MarkReaching(nodes.Values);
        return PayloadMask.Of(root);
    }

    /// <summary>The node of a type, created once per read so types that refer to each other end.</summary>
    private static PayloadMaskNode NodeOf(Type type, JsonSerializerOptions options, Dictionary<Type, PayloadMaskNode> nodes)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (nodes.TryGetValue(type, out var known))
        {
            return known;
        }

        var info = options.GetTypeInfo(type);
        var node = new PayloadMaskNode(info.Kind);
        nodes[type] = node;
        switch (info.Kind)
        {
            case JsonTypeInfoKind.Object:
                foreach (var property in info.Properties)
                {
                    if (PayloadMetadata.IsSensitive(property))
                    {
                        node.AddSensitive(property.Name);
                        node.HasSensitiveExtensionData |= property.IsExtensionData;
                    }
                    else if (property.CustomConverter is null)
                    {
                        node.AddMember(property.Name, NodeOf(property.PropertyType, options, nodes));
                    }
                }

                break;
            case JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary when info.ElementType is { } elementType:
                node.Items = NodeOf(elementType, options, nodes);
                break;
        }

        if (info.PolymorphismOptions is { } polymorphism)
        {
            foreach (var derived in polymorphism.DerivedTypes)
            {
                if (derived.DerivedType != type)
                {
                    node.AddAlternative(NodeOf(derived.DerivedType, options, nodes));
                }
            }
        }

        return node;
    }
}
