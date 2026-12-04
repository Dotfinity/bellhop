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

    /// <summary>
    /// Any Microsoft.Extensions.* package is allowed, not only *.Abstractions: the core needs Http,
    /// options validation and health checks. System.* and Microsoft.Bcl.* count only when Microsoft
    /// publishes them, because anyone can publish a System.* id.
    /// </summary>
    public static IEnumerable<string> CoreViolations(RuntimeDependencies dependencies)
    {
        foreach (var reference in dependencies.FrameworkReferences.Where(r => !r.Equals("Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase)))
        {
            yield return reference.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase)
                ? $"TECH-9: the core package has a framework reference to {reference}."
                : $"TECH-8: the core package has a framework reference to {reference}; only Microsoft.NETCore.App is allowed.";
        }

        foreach (var package in dependencies.Packages.DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase))
        {
            if (Starts(package.Id, "Microsoft.AspNetCore.") || Starts(package.Id, "Microsoft.EntityFrameworkCore"))
            {
                yield return $"TECH-9: the core package depends on {package.Id} {package.Version} ({package.TargetFramework}).";
            }
            else if (!IsBclOrExtensions(package))
            {
                yield return $"TECH-8: the core package depends on {package.Id} {package.Version} ({package.TargetFramework}), which is neither the BCL nor Microsoft.Extensions.*.";
            }
        }
    }

    public static IEnumerable<string> LockLibraryViolations(string packageId, RuntimeDependencies dependencies) =>
        dependencies.Packages
            .Where(p => p.Id.Equals("DistributedLock", StringComparison.OrdinalIgnoreCase) || Starts(p.Id, "DistributedLock.") || Starts(p.Id, "Medallion."))
            .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .Select(p => $"TECH-51: {packageId} depends on the distributed-lock library {p.Id} {p.Version}.");

    /// <summary>
    /// The SQL stores use plain ADO.NET, and no store needs a DbContext: only Bellhop.EntityFrameworkCore may bring in
    /// Entity Framework Core, and only EF Core itself, so the application picks its provider. No package may bring in an
    /// EF Core provider (Npgsql.EntityFrameworkCore.PostgreSQL and the like) or Dapper.
    /// </summary>
    public static IEnumerable<string> DataAccessViolations(string packageId, RuntimeDependencies dependencies) =>
        dependencies.Packages
            .Where(p => p.Id.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase) || p.Id.Equals("Dapper", StringComparison.OrdinalIgnoreCase) || Starts(p.Id, "Dapper."))
            .Where(p => !(packageId.Equals(EntityFrameworkCorePackage, StringComparison.OrdinalIgnoreCase) && EntityFrameworkCoreItself.Contains(p.Id)))
            .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .Select(p => packageId.Equals(EntityFrameworkCorePackage, StringComparison.OrdinalIgnoreCase)
                ? $"TECH-36 TECH-48: {packageId} depends on {p.Id} {p.Version}; it references Entity Framework Core itself, without a provider or Dapper."
                : $"TECH-36 TECH-48: {packageId} depends on {p.Id} {p.Version}; only {EntityFrameworkCorePackage} references Entity Framework Core, and the SQL stores use plain ADO.NET, without EF Core or Dapper.");

    /// <summary>The one first-party package that may reference Entity Framework Core.</summary>
    public const string EntityFrameworkCorePackage = "Bellhop.EntityFrameworkCore";

    /// <summary>Entity Framework Core's own packages, as opposed to its providers and tools.</summary>
    public static IReadOnlySet<string> EntityFrameworkCoreItself { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.EntityFrameworkCore",
        "Microsoft.EntityFrameworkCore.Abstractions",
        "Microsoft.EntityFrameworkCore.Analyzers",
        "Microsoft.EntityFrameworkCore.Relational",
    };

    /// <summary>The dashboard's live updates are Server-Sent Events: no package may bring in SignalR, client or server.</summary>
    public static IEnumerable<string> SignalRViolations(string packageId, RuntimeDependencies dependencies) =>
        dependencies.Packages
            .Where(p => p.Id.Contains("SignalR", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .Select(p => $"TECH-89: {packageId} depends on {p.Id} {p.Version}; the dashboard's live updates use Server-Sent Events, not SignalR.");

    /// <summary>The Redis store's package, the one first-party package that may depend on a Redis client.</summary>
    public const string RedisPackage = "Bellhop.Redis";

    /// <summary>The Redis store's client library.</summary>
    public const string RedisClient = "StackExchange.Redis";

    /// <summary>The oldest StackExchange.Redis the Redis store runs on.</summary>
    public static Version RedisClientMinimum { get; } = new(3, 4, 20);

    /// <summary>
    /// The Redis store reaches the server through StackExchange.Redis 3.4.20 or later and no other client, and no other
    /// package depends on a Redis client at all. StackExchange.Redis's own dependencies (RESPite, System.IO.Hashing) are
    /// no client; any id naming Redis or Valkey is one, a caching package built on a client included.
    /// </summary>
    public static IEnumerable<string> RedisClientViolations(string packageId, RuntimeDependencies dependencies)
    {
        var isRedisStore = packageId.Equals(RedisPackage, StringComparison.OrdinalIgnoreCase);
        var clients = dependencies.Packages.Where(p => IsRedisClient(p.Id)).DistinctBy(p => (p.Id, p.Version)).ToList();
        if (isRedisStore && !clients.Any(p => p.Id.Equals(RedisClient, StringComparison.OrdinalIgnoreCase)))
        {
            yield return $"TECH-52: {packageId} does not depend on {RedisClient}, the Redis store's client.";
        }

        foreach (var client in clients)
        {
            if (!isRedisStore)
            {
                yield return $"TECH-52: {packageId} depends on the Redis client {client.Id} {client.Version}; only {RedisPackage} talks to Redis.";
            }
            else if (!client.Id.Equals(RedisClient, StringComparison.OrdinalIgnoreCase))
            {
                yield return $"TECH-52: {packageId} depends on the Redis client {client.Id} {client.Version}; it reaches the server through {RedisClient} alone.";
            }
            else if (!IsAtLeast(client.Version, RedisClientMinimum))
            {
                yield return $"TECH-52: {packageId} resolves {RedisClient} {client.Version}, below {RedisClientMinimum}.";
            }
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

    // The Redis store's own package names Redis too, and is no client.
    private static bool IsRedisClient(string id) =>
        !id.Equals(RedisPackage, StringComparison.OrdinalIgnoreCase)
        && (id.Contains("Redis", StringComparison.OrdinalIgnoreCase) || id.Contains("Valkey", StringComparison.OrdinalIgnoreCase));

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

    private static bool IsBclOrExtensions(ResolvedPackage package)
    {
        if (Starts(package.Id, "Microsoft.Extensions."))
        {
            return true;
        }

        var bclName = Starts(package.Id, "System.") || Starts(package.Id, "Microsoft.Bcl.");
        return bclName && package.Authors?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool Starts(string value, string prefix) => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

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
