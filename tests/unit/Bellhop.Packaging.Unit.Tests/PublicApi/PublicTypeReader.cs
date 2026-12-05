using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Bellhop.Packaging.Tests.PublicApi;

/// <summary>Reads metadata only, so the assembly is never loaded.</summary>
public static class PublicTypeReader
{
    public static IReadOnlyList<PublicType> Read(Stream assembly)
    {
        using var buffer = new MemoryStream();
        assembly.CopyTo(buffer);
        buffer.Position = 0;

        using var pe = new PEReader(buffer);
        var reader = pe.GetMetadataReader();
        var types = new List<PublicType>();

        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            if (!IsVisible(reader, type))
            {
                continue;
            }

            var attributes = type.Attributes;
            var isStaticClass = attributes.HasFlag(TypeAttributes.Abstract) &&
                attributes.HasFlag(TypeAttributes.Sealed) &&
                !attributes.HasFlag(TypeAttributes.Interface);

            types.Add(new PublicType(OuterNamespace(reader, type), reader.GetString(type.Name), isStaticClass));
        }

        return types;
    }

    /// <summary>Whether code outside the assembly can name the type: a public type, or one nested public or protected in such a type.</summary>
    internal static bool IsVisible(MetadataReader reader, TypeDefinition type)
    {
        while (true)
        {
            var visibility = type.Attributes & TypeAttributes.VisibilityMask;
            if (type.GetDeclaringType().IsNil)
            {
                return visibility == TypeAttributes.Public;
            }

            if (visibility is not (TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem))
            {
                return false;
            }

            type = reader.GetTypeDefinition(type.GetDeclaringType());
        }
    }

    // Nested types have an empty namespace in metadata; use the outermost type's.
    private static string OuterNamespace(MetadataReader reader, TypeDefinition type)
    {
        while (!type.GetDeclaringType().IsNil)
        {
            type = reader.GetTypeDefinition(type.GetDeclaringType());
        }

        return reader.GetString(type.Namespace);
    }
}
