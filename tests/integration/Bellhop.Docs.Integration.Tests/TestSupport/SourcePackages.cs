using System.Reflection;

namespace Bellhop.Docs.Tests.TestSupport;

/// <summary>The first-party packages under src/, which the docs read the code of.</summary>
internal static class SourcePackages
{
    // Every project under src/ is a package, named after its project file, but one that ships inside another package
    // (the analyzers, which log nothing) and opts out with IsPackable=false.
    public static IReadOnlyList<string> Names { get; } =
        [.. Directory.GetFiles(Path.Combine(Repository.Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(Repository.Root, path).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or "node_modules"))
            .Where(path => !File.ReadAllText(path).Contains("<IsPackable>false</IsPackable>", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Order(StringComparer.Ordinal)];

    /// <summary>The package's assembly.</summary>
    /// <param name="package">The package's name, one of <see cref="Names"/>.</param>
    /// <param name="what">What is read from it, for the message when it is not referenced: "events", "options types".</param>
    /// <exception cref="InvalidOperationException">Bellhop.Docs.Unit.Tests does not reference the package.</exception>
    public static Assembly Load(string package, string what)
    {
        try
        {
            return Assembly.Load(new AssemblyName(package));
        }
        catch (FileNotFoundException exception)
        {
            throw new InvalidOperationException(
                $"The package {package} under src/ is not referenced by Bellhop.Docs.Unit.Tests, so its {what} cannot be read; reference it.", exception);
        }
    }
}
