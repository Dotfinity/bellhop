using System.Text.Json;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// The check of THIRD-PARTY-NOTICES.txt against the dashboard UI's npm packages: every package whose code is in the
/// built front end has an entry, a heading line <c>name version (licence)</c> above its licence text. Those packages are
/// the closure of package.json's dependencies, as package-lock.json resolves it, plus the build tools that generate code
/// into the output. The closure follows each package's dependencies, its peer dependencies that are not optional and
/// the optional dependencies the lockfile installs; development dependencies are not followed, as nothing imports them
/// at run time. An entry for a package no longer bundled is not refused.
/// </summary>
internal static class ThirdPartyNotices
{
    public const string FileName = "THIRD-PARTY-NOTICES.txt";

    /// <summary>
    /// The build tools whose own code the build writes into ui/dist: Tailwind CSS's base styles and utilities into the
    /// stylesheet, and rolldown's module runtime helpers into the script. Both are development dependencies.
    /// </summary>
    public static readonly IReadOnlyList<string> GeneratingTools = ["tailwindcss", "rolldown"];

    /// <summary>Every bundled package without its entry, one readable line each; empty when each has one.</summary>
    /// <param name="packageJson">The UI's package.json.</param>
    /// <param name="packageLock">The UI's package-lock.json (lockfile version 2 or 3).</param>
    /// <param name="notices">The notices file's text.</param>
    /// <param name="generatingTools">Packages outside the closure whose code the build writes into the output.</param>
    public static IReadOnlyList<string> Violations(string packageJson, string packageLock, string notices, IEnumerable<string> generatingTools)
    {
        var lines = notices.ReplaceLineEndings("\n").Split('\n').Select(line => line.TrimEnd()).ToHashSet(StringComparer.Ordinal);
        var (packages, unresolved) = Bundled(packageJson, packageLock, generatingTools);

        var violations = new List<string>(unresolved.Select(name => $"package-lock.json resolves no {name}; run npm install in the dashboard UI."));
        foreach (var package in packages)
        {
            var heading = $"{package.Name} {package.Version} ({package.License})";
            if (!lines.Contains(heading))
            {
                violations.Add(
                    $"{package.Name} {package.Version}, bundled into the dashboard, has no entry \"{heading}\" in {FileName}; " +
                    "add it with the licence text its package ships.");
            }
        }

        return violations;
    }

    /// <summary>
    /// The packages whose code the built front end holds, and the names a dependency required but the lockfile does not
    /// resolve.
    /// </summary>
    public static (IReadOnlyList<LockedPackage> Packages, IReadOnlyList<string> Unresolved) Bundled(
        string packageJson, string packageLock, IEnumerable<string> generatingTools)
    {
        using var manifest = JsonDocument.Parse(packageJson);
        using var lockFile = JsonDocument.Parse(packageLock);
        var locked = lockFile.RootElement.GetProperty("packages");

        var found = new SortedDictionary<string, LockedPackage>(StringComparer.Ordinal);
        var unresolved = new SortedSet<string>(StringComparer.Ordinal);
        // A tool's own code is generated into the output, not the packages it runs on, so its dependencies are not followed.
        var pending = new Stack<(string Name, string From, bool Required, bool Follow)>(
            Names(manifest.RootElement, "dependencies").Select(name => (name, string.Empty, true, true))
                .Concat(generatingTools.Select(name => (name, string.Empty, true, false))));
        while (pending.TryPop(out var next))
        {
            if (Resolve(locked, next.Name, next.From) is not { } path)
            {
                if (next.Required)
                {
                    unresolved.Add(next.Name);
                }

                continue;
            }

            var entry = locked.GetProperty(path);
            if (!found.TryAdd(path, new LockedPackage(next.Name, Text(entry, "version"), Text(entry, "license"))) || !next.Follow)
            {
                continue;
            }

            foreach (var name in Names(entry, "dependencies").Concat(RequiredPeers(entry)))
            {
                pending.Push((name, path, true, true));
            }

            foreach (var name in Names(entry, "optionalDependencies"))
            {
                pending.Push((name, path, false, true));
            }
        }

        return ([.. found.Values], [.. unresolved]);
    }

    private static IEnumerable<string> Names(JsonElement element, string property) =>
        element.TryGetProperty(property, out var names) ? [.. names.EnumerateObject().Select(p => p.Name)] : [];

    private static IEnumerable<string> RequiredPeers(JsonElement entry) =>
        Names(entry, "peerDependencies").Where(name =>
            !(entry.TryGetProperty("peerDependenciesMeta", out var meta)
              && meta.TryGetProperty(name, out var peer)
              && peer.TryGetProperty("optional", out var optional)
              && optional.ValueKind == JsonValueKind.True));

    // As Node resolves an import: the nearest node_modules folder up from the importing package's own.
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
}
