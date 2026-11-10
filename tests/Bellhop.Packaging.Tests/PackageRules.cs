using System.Text.RegularExpressions;

namespace Bellhop.Packaging.Tests;

public sealed record PublicType(string Namespace, string Name, bool IsStaticClass)
{
    public override string ToString() => string.IsNullOrEmpty(Namespace) ? Name : $"{Namespace}.{Name}";
}

/// <summary>Each rule returns one sentence per violation; empty means it holds.</summary>
public static partial class PackageRules
{
    // Supported .NET versions only. Add a version here when it ships; remove one when it leaves support.
    public static readonly IReadOnlyList<string> RequiredFrameworks = ["net10.0"];

    /// <summary>Registration extension classes may live in the namespace they extend, so AddBellhop needs no using.</summary>
    public static readonly IReadOnlyList<string> RegistrationNamespaces =
    [
        "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.Hosting",
        "Microsoft.AspNetCore.Builder",
    ];

    public static bool IsFirstParty(string packageId) =>
        packageId == "Bellhop" || packageId.StartsWith("Bellhop.", StringComparison.Ordinal);

    public static IEnumerable<string> MissingFrameworks(PackageInfo package)
    {
        var declared = package.AllFrameworks.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var framework in RequiredFrameworks.Where(f => !declared.Contains(f)))
        {
            yield return $"{package.Id} does not target {framework}; it declares [{string.Join(", ", declared)}].";
        }
    }

    public static IEnumerable<string> UnsupportedFrameworks(PackageInfo package) =>
        package.AllFrameworks
            .Where(f => !IsNetFramework(f) && !RequiredFrameworks.Contains(f, StringComparer.OrdinalIgnoreCase))
            .Select(f => $"{package.Id} targets {f}, which is not a supported framework ({string.Join(", ", RequiredFrameworks)}).");

    public static IEnumerable<string> NetFrameworkTargets(PackageInfo package) =>
        package.AllFrameworks
            .Where(IsNetFramework)
            .Select(f => $"{package.Id} targets .NET Framework ({f}).");

    // .NET Framework short monikers have no dot (net48); net5.0 and later do.
    public static bool IsNetFramework(string framework) => NetFrameworkMoniker().IsMatch(framework);

    public static IEnumerable<string> VersionViolations(IReadOnlyCollection<PackageInfo> packages)
    {
        var versions = packages.Select(p => p.Version).Distinct(StringComparer.Ordinal).ToList();
        if (versions.Count > 1)
        {
            yield return "First-party packages have different versions: " +
                string.Join(", ", packages.Select(p => $"{p.Id} {p.Version}")) + ".";
        }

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

    public static IEnumerable<string> PackageIdViolations(PackageInfo package)
    {
        if (!PackageIdPattern().IsMatch(package.Id))
        {
            yield return $"Package id \"{package.Id}\" is not Bellhop or Bellhop.<Area>.";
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

    public static IEnumerable<string> LicenseViolations(PackageInfo package)
    {
        if (package.LicenseExpression != "MIT")
        {
            yield return $"{package.Id} declares licence \"{package.LicenseExpression ?? "(none)"}\"; it must declare the MIT expression.";
        }
    }

    private static bool IsBellhopNamespace(string ns) =>
        ns == "Bellhop" || ns.StartsWith("Bellhop.", StringComparison.Ordinal);

    private static bool IsRegistrationExtension(PublicType type) =>
        type.IsStaticClass &&
        type.Name.EndsWith("Extensions", StringComparison.Ordinal) &&
        RegistrationNamespaces.Contains(type.Namespace, StringComparer.Ordinal);

    [GeneratedRegex(@"^net\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex NetFrameworkMoniker();

    [GeneratedRegex(@"^Bellhop(\.[A-Z][A-Za-z0-9]*)*$")]
    private static partial Regex PackageIdPattern();
}
