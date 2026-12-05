using Microsoft.CodeAnalysis;

namespace Bellhop.Analyzers;

/// <summary>
/// What System.Text.Json, with its default options, refuses to serialize, judged from a payload type's declaration.
/// </summary>
/// <remarks>
/// Only failures that hold for every instance whose members have values are claimed: a member of a type it never
/// serializes (Type and the rest of reflection, delegates, IntPtr, UIntPtr, SerializationInfo); a multi-dimensional
/// array; a dictionary keyed by a type of the application's, which it cannot write as a property name; and two
/// members with one JSON name. The members of BCL types are not read, and anything with [JsonConverter] is left to
/// its converter, so what is reported fails and other failures can be missed.
/// </remarks>
internal sealed class PayloadRules(Compilation compilation)
{
    // Deeper than any payload is written; a generic type that nests itself, such as W<T> with a W<W<T>> member, has no end.
    private const int _maxDepth = 32;

    private readonly INamedTypeSymbol? _memberInfo = compilation.GetTypeByMetadataName("System.Reflection.MemberInfo");
    private readonly INamedTypeSymbol? _serializationInfo = compilation.GetTypeByMetadataName("System.Runtime.Serialization.SerializationInfo");
    private readonly INamedTypeSymbol? _dictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.IDictionary`2");
    private readonly INamedTypeSymbol? _readOnlyDictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.IReadOnlyDictionary`2");
    private readonly INamedTypeSymbol? _keyValuePair = compilation.GetTypeByMetadataName("System.Collections.Generic.KeyValuePair`2");
    private readonly INamedTypeSymbol _enumerable = compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T);
    private readonly INamedTypeSymbol _untypedEnumerable = compilation.GetSpecialType(SpecialType.System_Collections_IEnumerable);
    private readonly INamedTypeSymbol? _converter = compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonConverterAttribute");
    private readonly INamedTypeSymbol? _ignore = compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonIgnoreAttribute");
    private readonly INamedTypeSymbol? _include = compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonIncludeAttribute");
    private readonly INamedTypeSymbol? _propertyName = compilation.GetTypeByMetadataName("System.Text.Json.Serialization.JsonPropertyNameAttribute");

    /// <summary>Why the payload cannot be serialized, or null when nothing certain is found.</summary>
    public string? FindProblem(INamedTypeSymbol payload) =>
        CheckValue(payload, "", new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default), 0);

    private string? CheckValue(ITypeSymbol type, string path, HashSet<ITypeSymbol> visited, int depth)
    {
        if (depth > _maxDepth)
        {
            return null;
        }

        if (type is IArrayTypeSymbol array)
        {
            return array.Rank > 1
                ? $"'{path}' is a multi-dimensional array, which it does not serialize"
                : CheckValue(array.ElementType, path + "[]", visited, depth + 1);
        }

        if (type is not INamedTypeSymbol named || named.TypeKind is TypeKind.Error)
        {
            return null;
        }

        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            return CheckValue(named.TypeArguments[0], path, visited, depth + 1);
        }

        if (IsNeverSerialized(named))
        {
            return $"'{path}' has the type '{Display(named)}', which it does not serialize";
        }

        // Each type is judged once: a type that holds or enumerates itself would otherwise be followed forever.
        if (named.SpecialType != SpecialType.None || named.TypeKind == TypeKind.Enum || HasConverter(named) || !visited.Add(named))
        {
            return null;
        }

        if (Construction(named, _keyValuePair) is { } pair)
        {
            return CheckValue(pair.TypeArguments[0], path + ".Key", visited, depth + 1) ??
                CheckValue(pair.TypeArguments[1], path + ".Value", visited, depth + 1);
        }

        if ((Construction(named, _dictionary) ?? Construction(named, _readOnlyDictionary)) is { } dictionary)
        {
            var key = dictionary.TypeArguments[0];
            return IsNeverSerialized(key) || IsApplicationObject(key)
                ? $"'{path}' is a dictionary keyed by '{Display(key)}', which it cannot write as a property name"
                : CheckValue(dictionary.TypeArguments[1], path + "[]", visited, depth + 1);
        }

        if (Construction(named, _enumerable) is { } enumerable)
        {
            return CheckValue(enumerable.TypeArguments[0], path + "[]", visited, depth + 1);
        }

        // A collection of untyped elements, or a type of the BCL: neither can be judged from its declaration.
        return Implements(named, _untypedEnumerable) || IsFramework(named) ? null : CheckObject(named, path, visited, depth);
    }

    private string? CheckObject(INamedTypeSymbol type, string path, HashSet<ITypeSymbol> visited, int depth)
    {
        var members = SerializedMembers(type);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (member, _, jsonName) in members)
        {
            if (names.TryGetValue(jsonName, out var other))
            {
                return $"'{Display(type)}' has two members, '{other}' and '{member.Name}', with the JSON name '{jsonName}'";
            }

            names.Add(jsonName, member.Name);
        }

        foreach (var (member, memberType, _) in members)
        {
            var memberPath = path.Length == 0 ? member.Name : path + "." + member.Name;
            if (!HasConverter(member) && CheckValue(memberType, memberPath, visited, depth + 1) is { } problem)
            {
                return problem;
            }
        }

        return null;
    }

    // Public properties with a public getter, and members marked [JsonInclude], less [JsonIgnore]d ones. A member
    // hidden or overridden by a derived type's member of the same name is not serialized.
    private List<(ISymbol Member, ITypeSymbol Type, string JsonName)> SerializedMembers(INamedTypeSymbol type)
    {
        var members = new List<(ISymbol, ITypeSymbol, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        IEnumerable<INamedTypeSymbol> declaring = type.TypeKind == TypeKind.Interface ? [type, .. type.AllInterfaces] : BaseTypes(type);
        foreach (var at in declaring)
        {
            foreach (var member in at.GetMembers())
            {
                var memberType = member switch
                {
                    IPropertySymbol { IsStatic: false, IsIndexer: false, GetMethod: { } getter } property
                        when HasAttribute(property, _include) ||
                            (property.DeclaredAccessibility == Accessibility.Public && getter.DeclaredAccessibility == Accessibility.Public)
                        => property.Type,
                    IFieldSymbol { IsStatic: false, IsConst: false } field when HasAttribute(field, _include) => field.Type,
                    _ => null,
                };

                if (memberType is not null && !IsIgnored(member) && seen.Add(member.Name))
                {
                    members.Add((member, memberType, JsonName(member)));
                }
            }
        }

        return members;
    }

    private static IEnumerable<INamedTypeSymbol> BaseTypes(INamedTypeSymbol type)
    {
        for (var at = type; at is not null && !IsFramework(at); at = at.BaseType)
        {
            yield return at;
        }
    }

    private bool IsNeverSerialized(ITypeSymbol type) =>
        type.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr or SpecialType.System_Delegate or SpecialType.System_MulticastDelegate ||
        type.TypeKind == TypeKind.Delegate ||
        SymbolEqualityComparer.Default.Equals(type, _serializationInfo) ||
        DerivesFrom(type, _memberInfo);

    // A class, struct or interface of the application's own, which has no conversion to a property name.
    private bool IsApplicationObject(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface, SpecialType: SpecialType.None } named &&
        named.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T &&
        !IsFramework(named) &&
        !HasConverter(named);

    // [JsonIgnore] is Always unless its Condition says otherwise; WhenWriting also keeps the member out of the payload.
    private bool IsIgnored(ISymbol member) =>
        member.GetAttributes().Any(a =>
            SymbolEqualityComparer.Default.Equals(a.AttributeClass, _ignore) &&
            (!a.NamedArguments.Any(n => n.Key == "Condition") ||
                ConditionName(a.NamedArguments.First(n => n.Key == "Condition").Value) is "Always" or "WhenWriting"));

    private static string? ConditionName(TypedConstant condition) =>
        condition.Type?.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, condition.Value))?.Name;

    private string JsonName(ISymbol member) =>
        member.GetAttributes()
            .FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, _propertyName))?
            .ConstructorArguments.FirstOrDefault().Value as string ?? member.Name;

    private bool HasConverter(ISymbol symbol) => HasAttribute(symbol, _converter);

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol? attribute) =>
        attribute is not null && symbol.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attribute));

    private static INamedTypeSymbol? Construction(INamedTypeSymbol type, INamedTypeSymbol? definition)
    {
        if (definition is null)
        {
            return null;
        }

        return SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, definition)
            ? type
            : type.AllInterfaces.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, definition));
    }

    private static bool Implements(INamedTypeSymbol type, INamedTypeSymbol definition) =>
        SymbolEqualityComparer.Default.Equals(type, definition) || type.AllInterfaces.Contains(definition, SymbolEqualityComparer.Default);

    private static bool DerivesFrom(ITypeSymbol type, INamedTypeSymbol? baseType)
    {
        for (var at = type; baseType is not null && at is not null; at = at.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(at, baseType))
            {
                return true;
            }
        }

        return false;
    }

    // The BCL's and Microsoft's types, whose members are not read: how they serialize is System.Text.Json's business.
    private static bool IsFramework(INamedTypeSymbol type)
    {
        var root = type.ContainingNamespace;
        while (root is { ContainingNamespace.IsGlobalNamespace: false })
        {
            root = root.ContainingNamespace;
        }

        return root is { IsGlobalNamespace: false, Name: "System" or "Microsoft" };
    }

    private static string Display(ITypeSymbol type) => type.ToDisplayString();
}
