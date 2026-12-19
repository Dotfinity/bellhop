using System.Text.Json;
using System.Xml.Linq;

namespace Bellhop.Packaging.Tests.Dependencies;

/// <summary>Reads project.assets.json rather than the nuspec, which lists only direct dependencies.</summary>
public static class DependencyAudit
{
    /// <summary>PrivateAssets="all" dependencies don't flow to consumers, so they are skipped.</summary>
    /// <param name="authorsOf">Returns a package's nuspec authors, or null when the nuspec can't be found.</param>
    public static RuntimeDependencies ReadRuntimeDependencies(string assetsJson, Func<string, string, string?> authorsOf)
    {
        using var document = JsonDocument.Parse(assetsJson);
        var root = document.RootElement;
        var targets = root.GetProperty("targets");
        var frameworks = root.GetProperty("project").GetProperty("frameworks");

        var packages = new List<ResolvedPackage>();
        var frameworkReferences = new List<string>();

        foreach (var framework in frameworks.EnumerateObject())
        {
            if (framework.Value.TryGetProperty("frameworkReferences", out var references))
            {
                frameworkReferences.AddRange(references.EnumerateObject()
                    .Where(r => !IsPrivate(r.Value, "privateAssets"))
                    .Select(r => r.Name));
            }

            var target = FindTarget(targets, framework.Name);
            var byName = target.EnumerateObject().ToDictionary(e => e.Name.Split('/')[0], e => e, StringComparer.OrdinalIgnoreCase);

            var pending = new Stack<string>();
            if (framework.Value.TryGetProperty("dependencies", out var direct))
            {
                foreach (var dependency in direct.EnumerateObject().Where(d => !IsPrivate(d.Value, "suppressParent")))
                {
                    pending.Push(dependency.Name);
                }
            }

            foreach (var entry in byName.Values.Where(e => e.Value.GetProperty("type").GetString() == "project"))
            {
                pending.Push(entry.Name.Split('/')[0]);
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (pending.TryPop(out var name))
            {
                if (!seen.Add(name) || !byName.TryGetValue(name, out var entry))
                {
                    continue;
                }

                var parts = entry.Name.Split('/');
                if (entry.Value.GetProperty("type").GetString() == "package")
                {
                    packages.Add(new ResolvedPackage(framework.Name, parts[0], parts[1], authorsOf(parts[0], parts[1])));
                }

                // Framework references also arrive through dependencies, not only the project's own.
                if (entry.Value.TryGetProperty("frameworkReferences", out var inherited))
                {
                    frameworkReferences.AddRange(inherited.EnumerateArray().Select(r => r.GetString()).OfType<string>());
                }

                if (entry.Value.TryGetProperty("dependencies", out var children))
                {
                    foreach (var child in children.EnumerateObject())
                    {
                        pending.Push(child.Name);
                    }
                }
            }
        }

        return new RuntimeDependencies(packages, frameworkReferences.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    public const string EntityFrameworkCorePackage = "Bellhop.EntityFrameworkCore";

    public const string RedisPackage = "Bellhop.Redis";

    /// <summary>The Redis store's client library.</summary>
    public const string RedisClient = "StackExchange.Redis";

    /// <summary>The oldest StackExchange.Redis the Redis store runs on.</summary>
    public static Version RedisClientMinimum { get; } = new(3, 4, 20);

    /// <summary>The Redis store depends on StackExchange.Redis, 3.4.20 or later.</summary>
    public static IEnumerable<string> RedisClientViolations(RuntimeDependencies dependencies)
    {
        var resolved = dependencies.Packages
            .Where(p => p.Id.Equals(RedisClient, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(p => p.Version)
            .ToList();
        if (resolved.Count == 0)
        {
            yield return $"TECH-52: {RedisPackage} does not depend on {RedisClient}, the Redis store's client.";
        }

        foreach (var client in resolved.Where(p => !IsAtLeast(p.Version, RedisClientMinimum)))
        {
            yield return $"TECH-52: {RedisPackage} resolves {RedisClient} {client.Version}, below {RedisClientMinimum}.";
        }
    }

    /// <summary>The lower bound of a NuGet version range: "3.4.35" and "[3.4.35, )" both give 3.4.35; null when it has none.</summary>
    public static string? LowerBound(string range)
    {
        var text = range.Trim();
        if (text.StartsWith('(') || (text.StartsWith('[') && text.Contains(',', StringComparison.Ordinal)))
        {
            text = text[1..text.IndexOf(',', StringComparison.Ordinal)].Trim();
            return text.Length == 0 ? null : text;
        }

        return text.Trim('[', ']');
    }

    /// <summary>Whether a NuGet version is at least <paramref name="minimum"/>; a prerelease of the minimum itself is not.</summary>
    public static bool IsAtLeast(string? version, Version minimum)
    {
        if (version is null)
        {
            return false;
        }

        var release = version.Split('-', '+')[0];
        return Version.TryParse(release, out var parsed)
            && (parsed > minimum || (parsed == minimum && !version.Contains('-', StringComparison.Ordinal)));
    }

    public static Func<string, string, string?> AuthorsFromPackageFolders(string assetsJson)
    {
        using var document = JsonDocument.Parse(assetsJson);
        var folders = document.RootElement.GetProperty("packageFolders").EnumerateObject().Select(f => f.Name).ToList();

        return (id, version) =>
        {
            foreach (var folder in folders)
            {
                var nuspec = Path.Combine(folder, id.ToLowerInvariant(), version.ToLowerInvariant(), id.ToLowerInvariant() + ".nuspec");
                if (File.Exists(nuspec))
                {
                    return XDocument.Load(nuspec).Descendants().FirstOrDefault(e => e.Name.LocalName == "authors")?.Value;
                }
            }

            return null;
        };
    }

    private static bool IsPrivate(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        string.Equals(value.GetString(), "All", StringComparison.OrdinalIgnoreCase);

    // Current SDKs key targets by alias (net10.0), older ones by the long name.
    private static JsonElement FindTarget(JsonElement targets, string alias)
    {
        if (targets.TryGetProperty(alias, out var target))
        {
            return target;
        }

        var longName = ".NETCoreApp,Version=v" + alias["net".Length..];
        return targets.TryGetProperty(longName, out target)
            ? target
            : throw new InvalidDataException($"project.assets.json has no target for {alias}.");
    }
}
