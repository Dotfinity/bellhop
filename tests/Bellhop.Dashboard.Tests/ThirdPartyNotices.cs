using System.Text.Json;
using System.Text.RegularExpressions;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// The check of THIRD-PARTY-NOTICES.txt against the dashboard UI's npm packages: every package the built front end
/// bundles has an entry, a heading line <c>name version (licence)</c> above its licence text. The bundled packages are
/// the runtime closure of package.json's dependencies, as package-lock.json resolves it; development dependencies and
/// peer dependencies are not followed, as the build does not bundle them.
/// </summary>
internal static partial class ThirdPartyNotices
{
    public const string FileName = "THIRD-PARTY-NOTICES.txt";

    /// <summary>Every bundled package without its entry, one readable line each; empty when each has one.</summary>
    /// <param name="packageJson">The UI's package.json.</param>
    /// <param name="packageLock">The UI's package-lock.json (lockfile version 2 or 3).</param>
    /// <param name="notices">The notices file's text.</param>
    public static IReadOnlyList<string> Violations(string packageJson, string packageLock, string notices)
    {
        var headings = notices.ReplaceLineEndings("\n").Split('\n')
            .Select(line => line.TrimEnd())
            .Where(line => HeadingPattern().IsMatch(line))
            .ToHashSet(StringComparer.Ordinal);

        var violations = new List<string>();
        foreach (var package in Bundled(packageJson, packageLock, violations))
        {
            var heading = $"{package.Name} {package.Version} ({package.License})";
            if (!headings.Contains(heading))
            {
                violations.Add(
                    $"{package.Name} {package.Version}, bundled into the dashboard, has no entry \"{heading}\" in {FileName}; " +
                    "add it with the licence text its package ships.");
            }
        }

        return violations;
    }

    /// <summary>The packages the front end bundles: package.json's dependencies and theirs, resolved by the lockfile.</summary>
    public static IReadOnlyList<LockedPackage> Bundled(string packageJson, string packageLock, List<string> violations)
    {
        using var manifest = JsonDocument.Parse(packageJson);
        using var lockFile = JsonDocument.Parse(packageLock);
        var locked = lockFile.RootElement.GetProperty("packages");

        var found = new SortedDictionary<string, LockedPackage>(StringComparer.Ordinal);
        var pending = new Stack<(string Name, string From)>(DependencyNames(manifest.RootElement).Select(name => (name, string.Empty)));
        while (pending.TryPop(out var next))
        {
            if (Resolve(locked, next.Name, next.From) is not { } path)
            {
                violations.Add($"package-lock.json resolves no {next.Name}; run npm install in the dashboard UI.");
                continue;
            }

            if (found.ContainsKey(path))
            {
                continue;
            }

            var entry = locked.GetProperty(path);
            found[path] = new LockedPackage(next.Name, Text(entry, "version"), Text(entry, "license"));
            foreach (var dependency in DependencyNames(entry))
            {
                pending.Push((dependency, path));
            }
        }

        return [.. found.Values];
    }

    private static IEnumerable<string> DependencyNames(JsonElement element) =>
        element.TryGetProperty("dependencies", out var dependencies)
            ? [.. dependencies.EnumerateObject().Select(p => p.Name)]
            : [];

    // As Node resolves a require: the nearest node_modules folder up from the requiring package's own.
    private static string? Resolve(JsonElement locked, string name, string from)
    {
        var folder = from;
        while (true)
        {
            var candidate = (folder.Length == 0 ? string.Empty : folder + "/") + "node_modules/" + name;
            if (locked.TryGetProperty(candidate, out _))
            {
                return candidate;
            }

            if (folder.Length == 0)
            {
                return null;
            }

            var cut = folder.LastIndexOf("/node_modules/", StringComparison.Ordinal);
            folder = cut < 0 ? string.Empty : folder[..cut];
        }
    }

    private static string Text(JsonElement entry, string property) =>
        entry.TryGetProperty(property, out var value) ? value.GetString() ?? "(none)" : "(none)";

    [GeneratedRegex(@"^(@[^/\s]+/)?[^\s/]+ \d+\.\d+\.\d+\S* \([^)]+\)$")]
    private static partial Regex HeadingPattern();
}
