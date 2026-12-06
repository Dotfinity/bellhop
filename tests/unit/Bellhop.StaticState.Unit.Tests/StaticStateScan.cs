using System.CodeDom.Compiler;
using System.Collections;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Bellhop.StaticState.Tests;

/// <summary>
/// Finds static fields that can change, or that hold something that can: every instance in a process shares them, so
/// two Bellhop instances would see each other through them.
/// </summary>
public static class StaticStateScan
{
    private const BindingFlags _staticFields = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const BindingFlags _instanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary>Each offending static field of the assembly's types, nested ones included, as "Assembly: Type.Field — reason".</summary>
    public static IReadOnlyList<string> Scan(Assembly assembly) => Scan(assembly.GetTypes());

    /// <summary>Each offending static field of <paramref name="type"/> and the types nested in it.</summary>
    public static IReadOnlyList<string> Scan(Type type) => Scan(WithNested(type));

    /// <summary>Why a static field is shared state, or null when it is not, or is exempt.</summary>
    public static string? Judge(FieldInfo field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (!field.IsStatic)
        {
            throw new ArgumentException($"{field.Name} is not static.", nameof(field));
        }

        if (IsExempt(field))
        {
            return null;
        }

        if (field.IsDefined(typeof(ThreadStaticAttribute), inherit: false))
        {
            return "ThreadStatic";
        }

        if (!field.IsInitOnly)
        {
            return "not readonly";
        }

        // Whatever it points at can change, and reading through it could recurse without end.
        if (IsPointer(field.FieldType))
        {
            return "pointer";
        }

        if (field.DeclaringType!.ContainsGenericParameters)
        {
            return IsImmutableType(field.FieldType)
                ? null
                : $"{field.FieldType.Name} on an open generic type, whose value cannot be read";
        }

        object? value;
        try
        {
            value = field.GetValue(null);
        }
        catch (Exception e) when (e is TargetInvocationException or TypeInitializationException)
        {
            return $"could not be read: {e.InnerException?.Message ?? e.Message}";
        }

        return JudgeValue(value, new HashSet<object>(ReferenceEqualityComparer.Instance));
    }

    /// <summary>
    /// Constants; the C# compiler's own types (lambda and method-group caches, array data); and what the logging and
    /// configuration-binder generators emit, which they build once from constants and only read.
    /// </summary>
    public static bool IsExempt(FieldInfo field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (field.IsLiteral || IsFromTrustedGenerator(field))
        {
            return true;
        }

        for (var type = field.DeclaringType; type is not null; type = type.DeclaringType)
        {
            if (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) || IsFromTrustedGenerator(type))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> Scan(IEnumerable<Type> types) =>
    [
        .. from type in types
           from field in type.GetFields(_staticFields)
           let reason = Judge(field)
           where reason is not null
           select $"{type.Assembly.GetName().Name}: {type.FullName?.Replace('+', '.')}.{field.Name} — {reason}",
    ];

    private static IEnumerable<Type> WithNested(Type type) =>
        type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(WithNested).Prepend(type);

    private static bool IsFromTrustedGenerator(MemberInfo member) =>
        member.GetCustomAttribute<GeneratedCodeAttribute>()?.Tool
            is "Microsoft.Extensions.Logging.Generators" or "Microsoft.Extensions.Configuration.Binder.SourceGeneration";

    private static bool IsImmutableType(Type type) =>
        type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) || type == typeof(DateTime)
        || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) || type == typeof(Guid) || type == typeof(DateOnly)
        || type == typeof(TimeOnly);

    private static string? JudgeValue(object? value, HashSet<object> visited)
    {
        if (value is null)
        {
            return null;
        }

        var type = value.GetType();

        // SearchValues is an immutable, thread-safe lookup table by contract, though its fields are not readonly.
        if (IsImmutableType(type) || value is MemberInfo or Module or Assembly || IsSearchValues(type))
        {
            return null;
        }

        if (value is Pointer)
        {
            return "pointer";
        }

        if (value is Task || type == typeof(ValueTask) || IsGeneric(type, typeof(ValueTask<>)))
        {
            return "Task";
        }

        if (IsGeneric(type, typeof(AsyncLocal<>)))
        {
            return "AsyncLocal";
        }

        if (IsGeneric(type, typeof(ThreadLocal<>)))
        {
            return "ThreadLocal";
        }

        // Each call moves it on; Random.Shared keeps that state in thread statics, out of reach of the field rule below.
        if (value is Random)
        {
            return "Random";
        }

        // Seen already means it is being judged further up; a value type is copied on each read, so cannot cycle.
        if (!type.IsValueType && !visited.Add(value))
        {
            return null;
        }

        if (value is Delegate method)
        {
            return method.GetInvocationList()
                .Select(entry => JudgeValue(entry.Target, visited) is { } reason ? $"target of the delegate: {reason}" : null)
                .FirstOrDefault(reason => reason is not null);
        }

        if (value is Array array)
        {
            return array.Length == 0 ? null : "array with elements";
        }

        if (IsReadOnlyCollection(type) && value is IEnumerable elements)
        {
            if (IsGeneric(type, typeof(System.Collections.Immutable.ImmutableArray<>))
                && type.GetProperty("IsDefault")!.GetValue(value) is true)
            {
                return null;
            }

            var index = 0;
            foreach (var element in elements)
            {
                if (JudgeValue(element, visited) is { } reason)
                {
                    return $"element {index} of the {type.Name}: {reason}";
                }

                index++;
            }

            return null;
        }

        for (var declaring = type; declaring is not null; declaring = declaring.BaseType)
        {
            foreach (var field in declaring.GetFields(_instanceFields))
            {
                // A struct reached through readonly fields is a copy nobody can write back.
                if (!type.IsValueType && !field.IsInitOnly)
                {
                    return $"field {declaring.Name}.{field.Name} of the value is not readonly";
                }

                if (IsPointer(field.FieldType))
                {
                    return $"field {declaring.Name}.{field.Name} of the value: pointer";
                }

                if (JudgeValue(field.GetValue(value), visited) is { } reason)
                {
                    return $"field {declaring.Name}.{field.Name} of the value: {reason}";
                }
            }
        }

        return null;
    }

    /// <summary>Read-only wrappers and immutable collections: as immutable as their elements.</summary>
    private static bool IsReadOnlyCollection(Type type) =>
        IsGeneric(type, typeof(ReadOnlyCollection<>))
        || IsGeneric(type, typeof(ReadOnlyDictionary<,>))
        || IsGeneric(type, typeof(ReadOnlySet<>))
        || (type.Namespace is "System.Collections.Immutable" or "System.Collections.Frozen" && type.Name != "Builder")
        || (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false) && type.Name.StartsWith("<>z__ReadOnly", StringComparison.Ordinal));

    private static bool IsSearchValues(Type type)
    {
        for (var at = type; at is not null; at = at.BaseType)
        {
            if (IsGeneric(at, typeof(System.Buffers.SearchValues<>)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPointer(Type type) => type.IsPointer || type.IsFunctionPointer || type.IsUnmanagedFunctionPointer;

    private static bool IsGeneric(Type type, Type definition) => type.IsGenericType && type.GetGenericTypeDefinition() == definition;
}
