using System.Reflection;
using Bellhop.Docs.Tests.TestSupport;

namespace Bellhop.Docs.Tests.ReleaseChecks;

/// <summary>
/// Option names as configuration keys, compared between the release baseline and the build: within a major version
/// every key of the baseline must still be there, as an application's configuration files and environment variables
/// name them. A type the option reference says is read from a configuration section gives each option the key
/// <c>section:Option</c>, such as Bellhop:Worker:Queues, compared as configuration compares keys, ignoring case; a type
/// set only in code gives <c>Type.Option</c>, such as EnqueueOptions.Queue. The page's sections are held to the code by
/// <see cref="SectionViolations"/>, and the sections whose entries the application names come from
/// <see cref="KeyedSections"/>.
/// </summary>
internal static class OptionKeys
{
    /// <summary>The public const an options type declares the configuration section with, which its registration binds.</summary>
    public const string SectionNameField = "SectionName";

    /// <summary>The keys of every option the page lists, each with the type and option it comes from.</summary>
    public static IReadOnlyList<(string Key, string Option)> Of(string markdown) =>
        [.. OptionReference.Listed(markdown).SelectMany(type => type.Options.Select(option => (
            type.ConfigurationSection is { } section ? $"{section}:{option}" : $"{type.Name}.{option}",
            $"{type.Name}.{option}")))];

    /// <summary>
    /// Every key of the baseline's page that the build's page no longer has, one readable line each; empty when the build
    /// keeps every key, adding any number.
    /// </summary>
    public static IReadOnlyList<string> Violations(string baselineMarkdown, string buildMarkdown) =>
        Violations(Of(baselineMarkdown), Of(buildMarkdown));

    /// <summary>Every key of the baseline that the build no longer has, one readable line each.</summary>
    public static IReadOnlyList<string> Violations(IReadOnlyList<(string Key, string Option)> baseline, IReadOnlyList<(string Key, string Option)> build)
    {
        var configurationKeys = build.Select(key => key.Key).Where(IsConfigurationKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var codeKeys = build.Select(key => key.Key).Where(key => !IsConfigurationKey(key)).ToHashSet(StringComparer.Ordinal);
        return [.. baseline
            .Where(key => !(IsConfigurationKey(key.Key) ? configurationKeys : codeKeys).Contains(key.Key))
            .Select(key => $"renamed or removed option: {key.Key} ({key.Option} in the baseline) is not in the build.")];
    }

    /// <summary>The configuration section the type's code binds, its public const <see cref="SectionNameField"/>; null for a type set in code only.</summary>
    public static string? SectionName(Type type) =>
        type.GetField(SectionNameField, BindingFlags.Public | BindingFlags.Static) is { IsLiteral: true } field && field.FieldType == typeof(string)
            ? (string?)field.GetRawConstantValue()
            : null;

    /// <summary>
    /// Every options type whose section on the page names another configuration section than the one its code binds,
    /// or names one where the code binds none, or none where the code binds one; empty when the page is the code's. A
    /// type with no section on the page is left to the option reference's own check.
    /// </summary>
    public static IReadOnlyList<string> SectionViolations(string page, string markdown, IReadOnlyList<Type> types)
    {
        var listed = OptionReference.Listed(markdown).GroupBy(type => type.Name, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var violations = new List<string>();
        foreach (var type in types)
        {
            if (!listed.TryGetValue(type.Name, out var section))
            {
                continue;
            }

            var code = SectionName(type);
            var documented = section.ConfigurationSection;
            if (string.Equals(code, documented, StringComparison.Ordinal))
            {
                continue;
            }

            violations.Add((code, documented) switch
            {
                (null, _) => $"{page}:{section.Line}: the section of {type.Name} says it is read from the `{documented}` configuration section, but its code binds none ({type.Name} has no {SectionNameField}); say how it is set instead.",
                (_, null) => $"{page}:{section.Line}: the code binds {type.Name} from the {code} configuration section ({type.Name}.{SectionNameField}), but its section names none; write \"read from the `{code}` configuration section\" in it.",
                _ => $"{page}:{section.Line}: the section of {type.Name} says it is read from the `{documented}` configuration section, but its code binds {code} ({type.Name}.{SectionNameField}).",
            });
        }

        return violations;
    }

    // Configuration paths are separated by colons; a type's name and an option's never hold one.
    private static bool IsConfigurationKey(string key) => key.Contains(':', StringComparison.Ordinal);
}
