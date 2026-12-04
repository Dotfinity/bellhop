using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Packaging.Tests.Deprecation;

/// <summary>
/// Reads every <see cref="ObsoleteAttribute"/> on the APIs of an assembly from its metadata, so the assembly is never
/// loaded: on its types, methods and constructors, properties, fields and events.
/// </summary>
/// <remarks>
/// Only APIs an application can use are read: public and protected members of public types and of types nested public
/// or protected in them, as those are the APIs a deprecation warns about and the API comparison covers. Internal and
/// private ones are left out; a use of one inside the repository fails its build anyway, as warnings are errors. The
/// attribute the compiler puts on the constructors of a type with required members, and on ref structs, for compilers
/// too old to know them, is left out too: an error, beside <c>CompilerFeatureRequiredAttribute</c>, that deprecates
/// nothing. An [Obsolete] the code puts on such a constructor replaces the compiler's, and is read.
/// </remarks>
public static class DeprecationReader
{
    public static IReadOnlyList<Deprecation> Read(Stream assembly)
    {
        using var buffer = new MemoryStream();
        assembly.CopyTo(buffer);
        buffer.Position = 0;

        using var pe = new PEReader(buffer);
        var reader = pe.GetMetadataReader();
        var deprecations = new List<Deprecation>();
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            if (!PublicTypeReader.IsVisible(reader, type))
            {
                continue;
            }

            var name = FullName(reader, type);
            Add(reader, type.GetCustomAttributes(), name, deprecations);
            foreach (var method in type.GetMethods().Select(reader.GetMethodDefinition).Where(m => Visible(m.Attributes)))
            {
                Add(reader, method.GetCustomAttributes(), $"{name}.{reader.GetString(method.Name)}", deprecations);
            }

            foreach (var field in type.GetFields().Select(reader.GetFieldDefinition).Where(f => Visible(f.Attributes)))
            {
                Add(reader, field.GetCustomAttributes(), $"{name}.{reader.GetString(field.Name)}", deprecations);
            }

            foreach (var property in type.GetProperties().Select(reader.GetPropertyDefinition))
            {
                var accessors = property.GetAccessors();
                if (Visible(reader, accessors.Getter, accessors.Setter))
                {
                    Add(reader, property.GetCustomAttributes(), $"{name}.{reader.GetString(property.Name)}", deprecations);
                }
            }

            foreach (var @event in type.GetEvents().Select(reader.GetEventDefinition))
            {
                var accessors = @event.GetAccessors();
                if (Visible(reader, accessors.Adder, accessors.Remover, accessors.Raiser))
                {
                    Add(reader, @event.GetCustomAttributes(), $"{name}.{reader.GetString(@event.Name)}", deprecations);
                }
            }
        }

        return deprecations;
    }

    private static void Add(MetadataReader reader, CustomAttributeHandleCollection handles, string api, List<Deprecation> deprecations)
    {
        var attributes = handles.Select(reader.GetCustomAttribute).ToList();
        var compilerFeature = attributes.Any(a => Is(reader, a, "System.Runtime.CompilerServices", "CompilerFeatureRequiredAttribute"));
        foreach (var attribute in attributes.Where(a => Is(reader, a, "System", nameof(ObsoleteAttribute))))
        {
            var value = attribute.DecodeValue(new AttributeTypes());
            if (compilerFeature && value.FixedArguments is [_, { Value: true }])
            {
                continue;
            }

            deprecations.Add(new Deprecation(
                api,
                value.FixedArguments.Length > 0 ? value.FixedArguments[0].Value as string : null,
                Named(value, nameof(ObsoleteAttribute.DiagnosticId)),
                Named(value, nameof(ObsoleteAttribute.UrlFormat))));
        }
    }

    private static string? Named(CustomAttributeValue<string> value, string name) =>
        value.NamedArguments.FirstOrDefault(argument => argument.Name == name).Value as string;

    private static bool Is(MetadataReader reader, CustomAttribute attribute, string @namespace, string name)
    {
        var type = attribute.Constructor.Kind switch
        {
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
            HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
            _ => default(EntityHandle),
        };
        return type.Kind switch
        {
            HandleKind.TypeReference when reader.GetTypeReference((TypeReferenceHandle)type) is var reference =>
                reader.StringComparer.Equals(reference.Namespace, @namespace) && reader.StringComparer.Equals(reference.Name, name),
            HandleKind.TypeDefinition when reader.GetTypeDefinition((TypeDefinitionHandle)type) is var definition =>
                reader.StringComparer.Equals(definition.Namespace, @namespace) && reader.StringComparer.Equals(definition.Name, name),
            _ => false,
        };
    }

    private static bool Visible(MethodAttributes attributes) =>
        (attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;

    private static bool Visible(FieldAttributes attributes) =>
        (attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem;

    // A property or event is as visible as its most visible accessor.
    private static bool Visible(MetadataReader reader, params MethodDefinitionHandle[] accessors) =>
        accessors.Any(accessor => !accessor.IsNil && Visible(reader.GetMethodDefinition(accessor).Attributes));

    private static string FullName(MetadataReader reader, TypeDefinition type)
    {
        var name = reader.GetString(type.Name);
        return type.GetDeclaringType() is { IsNil: false } outer
            ? $"{FullName(reader, reader.GetTypeDefinition(outer))}.{name}"
            : type.Namespace.IsNil ? name : $"{reader.GetString(type.Namespace)}.{name}";
    }

    // ObsoleteAttribute's arguments are strings and a bool; types are named only as far as decoding needs them.
    private sealed class AttributeTypes : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSystemType() => "System.Type";

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeDefinition(handle).Name);

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeReference(handle).Name);

        public string GetTypeFromSerializedName(string name) => name;

        public PrimitiveTypeCode GetUnderlyingEnumType(string type) =>
            throw new NotSupportedException($"An attribute argument of the enum {type}: ObsoleteAttribute takes none.");

        public bool IsSystemType(string type) => type == "System.Type";
    }
}
