using System.Reflection;
using Bellhop.Packaging.Tests.TestSupport;

namespace Bellhop.StaticState.Tests;

/// <summary>The assembly of each package under src/, loaded through this project's references.</summary>
public sealed record BellhopAssemblies(IReadOnlyList<string> Packages, IReadOnlyList<Assembly> Assemblies, IReadOnlyList<string> Missing)
{
    public static BellhopAssemblies Load()
    {
        var packages = Repository.PackableProjects.Select(path => Path.GetFileNameWithoutExtension(path)).ToList();
        var assemblies = new List<Assembly>();
        var missing = new List<string>();
        foreach (var package in packages)
        {
            try
            {
                assemblies.Add(Assembly.Load(new AssemblyName(package)));
            }
            catch (FileNotFoundException)
            {
                missing.Add($"{package} is a package under src/ that Bellhop.StaticState.Unit.Tests does not reference: add a ProjectReference to it so its statics are scanned");
            }
        }

        return new BellhopAssemblies(packages, assemblies, missing);
    }
}
