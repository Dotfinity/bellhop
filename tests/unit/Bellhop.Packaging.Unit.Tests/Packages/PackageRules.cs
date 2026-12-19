using Bellhop.Packaging.Tests.PublicApi;

namespace Bellhop.Packaging.Tests.Packages;

/// <summary>Each rule returns one sentence per violation; empty means it holds.</summary>
public static class PackageRules
{
    /// <summary>Registration extension classes may live in the namespace they extend, so AddBellhop needs no using.</summary>
    public static readonly IReadOnlyList<string> RegistrationNamespaces =
    [
        "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Hosting",
        "Microsoft.AspNetCore.Builder",
    ];

    public static bool IsFirstParty(string packageId) =>
        packageId == "Bellhop" || packageId.StartsWith("Bellhop.", StringComparison.Ordinal);

    public static IEnumerable<string> VersionViolations(IEnumerable<PackageInfo> packages)
    {
        foreach (var package in packages)
        {
            foreach (var dependency in package.Dependencies.Where(d => IsFirstParty(d.Id)))
            {
                var expected = $"[{package.Version}]";
                if (dependency.VersionRange != expected)
                {
                    yield return $"{package.Id} ({dependency.TargetFramework}) depends on {dependency.Id} as \"{dependency.VersionRange}\"; it must be exactly \"{expected}\".";
                }
            }
        }
    }

    public static IEnumerable<string> NamespaceViolations(string packageId, IEnumerable<PublicType> publicTypes) =>
        publicTypes
            .Where(t => !IsBellhopNamespace(t.Namespace) && !IsRegistrationExtension(t))
            .Select(t => $"{packageId} exposes public type {t} outside the Bellhop namespace.");

    public static bool IsFirstPartyAssembly(string entryPath)
    {
        var name = Path.GetFileNameWithoutExtension(entryPath.Split('/')[^1]);
        return name == "Bellhop" || name.StartsWith("Bellhop.", StringComparison.Ordinal);
    }

    /// <summary>
    /// A third-party DLL copied into a package would slip past the dependency audit. tools/ is exempt
    /// because a dotnet tool must carry its dependencies.
    /// </summary>
    public static IEnumerable<string> BundledAssemblyViolations(PackageInfo package) =>
        package.AssemblyEntries
            .Where(e => !e.StartsWith("tools/", StringComparison.Ordinal) && !IsFirstPartyAssembly(e))
            .Select(e => $"{package.Id} bundles the third-party assembly {e}; declare it as a package dependency instead.");

    private static bool IsBellhopNamespace(string ns) =>
        ns == "Bellhop" || ns.StartsWith("Bellhop.", StringComparison.Ordinal);

    private static bool IsRegistrationExtension(PublicType type) =>
        type.IsStaticClass &&
        type.Name.EndsWith("Extensions", StringComparison.Ordinal) &&
        RegistrationNamespaces.Contains(type.Namespace, StringComparer.Ordinal);
}
