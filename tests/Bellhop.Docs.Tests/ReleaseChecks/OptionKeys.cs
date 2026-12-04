using Bellhop.Docs.Tests.TestSupport;

namespace Bellhop.Docs.Tests.ReleaseChecks;

/// <summary>
/// Option names as configuration keys, compared between the release baseline's option reference and the build's: within
/// a major version every key of the baseline must still be there, as an application's configuration files and
/// environment variables name them. A type the page says is read from a configuration section gives each option the key
/// <c>section:Option</c>, such as Bellhop:Worker:Queues, compared as configuration compares keys, ignoring case; a type
/// set only in code gives <c>Type.Option</c>, such as EnqueueOptions.Queue.
/// </summary>
internal static class OptionKeys
{
    /// <summary>The keys of every option the page lists, each with the type and option it comes from.</summary>
    public static IReadOnlyList<(string Key, string Option)> Of(string markdown) =>
        [.. OptionReference.Listed(markdown).SelectMany(type => type.Options.Select(option => (
            type.ConfigurationSection is { } section ? $"{section}:{option}" : $"{type.Name}.{option}",
            $"{type.Name}.{option}")))];

    /// <summary>
    /// Every key of the baseline's page that the build's page no longer has, one readable line each; empty when the build
    /// keeps every key, adding any number.
    /// </summary>
    public static IReadOnlyList<string> Violations(string baselineMarkdown, string buildMarkdown)
    {
        var build = Of(buildMarkdown);
        var configurationKeys = build.Select(key => key.Key).Where(IsConfigurationKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var codeKeys = build.Select(key => key.Key).Where(key => !IsConfigurationKey(key)).ToHashSet(StringComparer.Ordinal);
        return [.. Of(baselineMarkdown)
            .Where(key => !(IsConfigurationKey(key.Key) ? configurationKeys : codeKeys).Contains(key.Key))
            .Select(key => $"renamed or removed option: {key.Key} ({key.Option} in the baseline) is not on the build's option reference.")];
    }

    // Configuration paths are separated by colons; a type's name and an option's never hold one.
    private static bool IsConfigurationKey(string key) => key.Contains(':', StringComparison.Ordinal);
}
