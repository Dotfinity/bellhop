using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Bellhop.Tests;

/// <summary>Reads what the core assembly calls, for inspections that ban an API.</summary>
public static class CoreAssembly
{
    /// <summary>Every member the core references from another assembly, as "Namespace.Type.Member".</summary>
    public static HashSet<string> ReferencedMembers()
    {
        using var stream = File.OpenRead(typeof(IJob).Assembly.Location);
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
