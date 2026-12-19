using System.Text.Json;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// What a restore resolved, read from project.assets.json rather than the nuspec, which lists only direct dependencies.
/// </summary>
internal static class RestoredDependencies
{
    /// <summary>PrivateAssets="all" dependencies don't flow to consumers, so they are skipped.</summary>
    public static RuntimeDependencies Read(string assetsJson)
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
                    packages.Add(new ResolvedPackage(framework.Name, parts[0], parts[1]));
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
