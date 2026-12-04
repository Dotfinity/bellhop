using System.Collections;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Bellhop.Serialization;

namespace Bellhop.Dashboard.Launches;

/// <summary>
/// Checks a launched payload against the DataAnnotations of its type, as the launch form shows them
/// (<see cref="LaunchSchemas"/>): every <see cref="ValidationAttribute"/> on each member and on the constructor parameter
/// it is read from, in nested objects and in the items of collections and the values of dictionaries too. Errors are keyed
/// by the path of the field, as the form names it: the JSON property names joined by dots, <c>[i]</c> for an item of a
/// collection, the dictionary itself for a value of one, and "" for the payload.
/// </summary>
/// <remarks>
/// <para>
/// It walks the payload through the same System.Text.Json metadata the schema comes from, which needs no reflection of its
/// own, and calls each attribute with a <see cref="ValidationContext"/> made without reflection. Without metadata nothing
/// is checked beyond what reading the payload checks. Rules on a type rather than a member, and
/// <see cref="IValidatableObject"/>, are not run. A value the walk cannot reach, deeper than <see cref="MaxDepth"/> or
/// in a dictionary that is not an <see cref="IDictionary"/>, is an error at its path rather than skipped.
/// </para>
/// <para>
/// An error never quotes a value, whether or not its member is [Sensitive]: its message is the attribute's template
/// formatted with the field's name and the attribute's own settings, never the message the attribute made from the value,
/// and an attribute that throws, or a member that cannot be read, gives a fixed text. Safe to use from any thread.
/// </para>
/// </remarks>
internal sealed class LaunchPayloadValidator(JsonSerializerOptions? options)
{
    /// <summary>
    /// How deep the walk goes: as deep as System.Text.Json reads by default, so only a getter makes deeper values, which
    /// are refused.
    /// </summary>
    public const int MaxDepth = 64;

    public const string AttributeFailed = "This field's validation rule failed to run, so the value was not accepted.";

    public const string Unreadable = "This field could not be read to check it, so the value was not accepted.";

    public const string TooDeep = "This field is nested deeper than its validation rules are checked, so the value was not accepted.";

    /// <summary>The errors of <paramref name="payload"/>, a <paramref name="jobType"/>, by path; empty when it passes.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Validate(object payload, Type jobType)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(jobType);
        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (options is not null && TypeInfoOf(payload, jobType) is { } info)
        {
            Walk(payload, info, new Place(string.Empty, Pinned: false), 0, new HashSet<object>(ReferenceEqualityComparer.Instance), errors);
        }

        return errors.ToDictionary(e => e.Key, IReadOnlyList<string> (e) => e.Value, StringComparer.Ordinal);
    }

    /// <summary>
    /// The path of the field a payload that could not be read failed at: the part of <paramref name="exception"/>'s JSON
    /// path that names members and items of <paramref name="jobType"/>. It stops before a dictionary's key, which is a value
    /// the request sent, and before a name the type does not have; "" for the payload itself.
    /// </summary>
    public string PathOf(JsonException exception, Type jobType)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(jobType);
        var path = new StringBuilder();
        var info = options is null ? null : TryGetTypeInfo(jobType);
        var text = exception.Path ?? string.Empty;
        var at = text.StartsWith('$') ? 1 : text.Length;
        while (info is not null && at < text.Length)
        {
            if (text[at] == '[' && at + 1 < text.Length && char.IsAsciiDigit(text[at + 1]))
            {
                var end = text.IndexOf(']', at);
                if (end < 0 || info.Kind != JsonTypeInfoKind.Enumerable || info.ElementType is null)
                {
                    break;
                }

                path.Append(text, at, end - at + 1);
                info = TryGetTypeInfo(info.ElementType);
                at = end + 1;
                continue;
            }

            string name;
            if (text[at] == '.')
            {
                var end = text.IndexOfAny(['.', '['], at + 1);
                end = end < 0 ? text.Length : end;
                name = text[(at + 1)..end];
                at = end;
            }
            else if (text.AsSpan(at).StartsWith("['", StringComparison.Ordinal))
            {
                var end = text.IndexOf("']", at + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    break;
                }

                name = text[(at + 2)..end];
                at = end + 2;
            }
            else
            {
                break;
            }

            if (info.Kind != JsonTypeInfoKind.Object || Find(info, name) is not { } property)
            {
                break;
            }

            path.Append(path.Length == 0 ? string.Empty : ".").Append(property.Name);
            info = TryGetTypeInfo(property.PropertyType);
        }

        return path.ToString();
    }

    private void Walk(object instance, JsonTypeInfo info, Place place, int depth, HashSet<object> visiting, Dictionary<string, List<string>> errors)
    {
        // Deserialized values end long before this, but a getter may make a new object on every call.
        if (depth > MaxDepth)
        {
            Add(errors, place.Path, TooDeep);
            return;
        }

        // An object met again on the way down is being checked already.
        if (!instance.GetType().IsValueType && !visiting.Add(instance))
        {
            return;
        }

        switch (info.Kind)
        {
            case JsonTypeInfoKind.Object:
                foreach (var property in info.Properties)
                {
                    if (property.Get is { } get && !property.IsExtensionData)
                    {
                        WalkMember(instance, property, get, place.Member(property.Name), depth, visiting, errors);
                    }
                }

                break;
            case JsonTypeInfoKind.Enumerable when instance is IEnumerable items:
                var index = 0;
                foreach (var item in items)
                {
                    if (item is not null && TypeInfoOf(item, info.ElementType) is { } itemInfo)
                    {
                        Walk(item, itemInfo, place.Item(index), depth + 1, visiting, errors);
                    }

                    index++;
                }

                break;
            case JsonTypeInfoKind.Dictionary when instance is IDictionary dictionary:
                // The key is a value the request sent, so every error within a value is the dictionary's own.
                foreach (var value in dictionary.Values)
                {
                    if (value is not null && TypeInfoOf(value, info.ElementType) is { } valueInfo)
                    {
                        Walk(value, valueInfo, place with { Pinned = true }, depth + 1, visiting, errors);
                    }
                }

                break;
            case JsonTypeInfoKind.Dictionary:
                // Without reflection only a non-generic IDictionary gives its values, so another's cannot be checked.
                Add(errors, place.Path, Unreadable);
                break;
        }

        if (!instance.GetType().IsValueType)
        {
            visiting.Remove(instance);
        }
    }

    private void WalkMember(
        object instance,
        JsonPropertyInfo property,
        Func<object, object?> get,
        Place place,
        int depth,
        HashSet<object> visiting,
        Dictionary<string, List<string>> errors)
    {
        var path = place.Path;
        object? value;
        try
        {
            value = get(instance);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Add(errors, path, Unreadable);
            return;
        }

        var display = DisplayName(property);
        foreach (var attribute in PayloadMetadata.Attributes<ValidationAttribute>(property))
        {
            Add(errors, path, Check(attribute, instance, value, display, property));
        }

        // A member read by its own converter has a shape the metadata does not give.
        if (value is not null && property.CustomConverter is null && TypeInfoOf(value, property.PropertyType) is { } valueInfo)
        {
            Walk(value, valueInfo, place, depth + 1, visiting, errors);
        }
    }

    private static string? Check(ValidationAttribute attribute, object instance, object? value, string display, JsonPropertyInfo property)
    {
        try
        {
            // This constructor reads nothing from the type by reflection, unlike the one without a display name.
            var context = new ValidationContext(instance, display, null, null)
            {
                MemberName = (property.AttributeProvider as System.Reflection.MemberInfo)?.Name ?? property.Name,
            };
            var result = attribute.GetValidationResult(value, context);
            if (result == ValidationResult.Success)
            {
                return null;
            }

            // The template is formatted with the field's name and the attribute's settings only. The result's own message
            // could quote the value, so a custom rule's message made in IsValid gives way to its template.
            return attribute.FormatErrorMessage(display);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return AttributeFailed;
        }
    }

    private static string DisplayName(JsonPropertyInfo property)
    {
        foreach (var display in PayloadMetadata.Attributes<DisplayAttribute>(property))
        {
            try
            {
                if (display.GetName() is { Length: > 0 } name)
                {
                    return name;
                }
            }
            catch (InvalidOperationException)
            {
                // A [Display] whose resource cannot be found: the field keeps its own name.
            }
        }

        return property.Name;
    }

    private static JsonPropertyInfo? Find(JsonTypeInfo info, string name) =>
        info.Properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal))
        ?? (info.Options.PropertyNameCaseInsensitive
            ? info.Properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            : null);

    private static void Add(Dictionary<string, List<string>> errors, string path, string? message)
    {
        if (message is null)
        {
            return;
        }

        if (!errors.TryGetValue(path, out var messages))
        {
            errors[path] = messages = [];
        }

        if (!messages.Contains(message, StringComparer.Ordinal))
        {
            messages.Add(message);
        }
    }

    // The value's own type first, so a derived type's members are checked too; a context may only have the declared one.
    private JsonTypeInfo? TypeInfoOf(object value, Type? declared) =>
        TryGetTypeInfo(value.GetType()) ?? (declared is null ? null : TryGetTypeInfo(Nullable.GetUnderlyingType(declared) ?? declared));

    private JsonTypeInfo? TryGetTypeInfo(Type type)
    {
        try
        {
            return options!.GetTypeInfo(Nullable.GetUnderlyingType(type) ?? type);
        }
        catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Where the walk is: the path errors there are keyed by, which stays put inside a dictionary's value.</summary>
    private readonly record struct Place(string Path, bool Pinned)
    {
        public Place Member(string name) => Pinned ? this : this with { Path = Path.Length == 0 ? name : $"{Path}.{name}" };

        public Place Item(int index) => Pinned ? this : this with { Path = string.Create(CultureInfo.InvariantCulture, $"{Path}[{index}]") };
    }
}
